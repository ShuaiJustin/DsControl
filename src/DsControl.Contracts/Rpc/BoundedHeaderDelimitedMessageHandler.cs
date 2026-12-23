using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using StreamJsonRpc.Reflection;

namespace DsControl.Contracts.Rpc;

internal sealed class BoundedHeaderDelimitedMessageHandler
    : MessageHandlerBase, IJsonRpcMessageBufferManager
{
    internal const int MaximumHeaderLength = 8 * 1024;
    internal const int MaximumPayloadLength = 1024 * 1024;
    internal const string PayloadLimitMessage =
        "JSON-RPC payload exceeds the configured limit.";

    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();
    private readonly ConcurrentDictionary<JsonRpcMessage, byte[]> _inboundPayloads =
        new(ReferenceEqualityComparer.Instance);
    private readonly Stream _stream;

    internal BoundedHeaderDelimitedMessageHandler(
        Stream stream,
        IJsonRpcMessageFormatter formatter)
        : base(formatter)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public override bool CanRead => _stream.CanRead;

    public override bool CanWrite => _stream.CanWrite;

    protected override async ValueTask<JsonRpcMessage?> ReadCoreAsync(
        CancellationToken cancellationToken)
    {
        var header = new byte[MaximumHeaderLength];
        var headerLength = 0;
        while (headerLength < header.Length)
        {
            var bytesRead = await _stream.ReadAsync(
                header.AsMemory(headerLength, 1),
                cancellationToken);
            if (bytesRead == 0)
            {
                if (headerLength == 0)
                {
                    return null;
                }

                throw new EndOfStreamException("JSON-RPC header ended unexpectedly.");
            }

            headerLength += bytesRead;
            if (headerLength >= HeaderTerminator.Length
                && header.AsSpan(
                        headerLength - HeaderTerminator.Length,
                        HeaderTerminator.Length)
                    .SequenceEqual(HeaderTerminator))
            {
                var contentLength = ParseContentLength(
                    header.AsSpan(0, headerLength - HeaderTerminator.Length));
                var payload = new byte[contentLength];
                var clearPayload = true;
                try
                {
                    await ReadExactlyAsync(payload, cancellationToken);
                    var message = Formatter.Deserialize(new ReadOnlySequence<byte>(payload));
                    if (!_inboundPayloads.TryAdd(message, payload))
                    {
                        throw new InvalidDataException(
                            "JSON-RPC formatter returned a duplicate message instance.");
                    }

                    clearPayload = false;
                    return message;
                }
                finally
                {
                    if (clearPayload)
                    {
                        CryptographicOperations.ZeroMemory(payload);
                    }
                }
            }
        }

        throw new InvalidDataException("JSON-RPC header exceeds the configured limit.");
    }

    protected override async ValueTask WriteCoreAsync(
        JsonRpcMessage content,
        CancellationToken cancellationToken)
    {
        using var payload = new BoundedBufferWriter(MaximumPayloadLength);
        try
        {
            Formatter.Serialize(payload, content);
        }
        catch (Exception exception) when (payload.LimitExceeded)
        {
            throw new InvalidDataException(PayloadLimitMessage, exception);
        }

        var header = Encoding.ASCII.GetBytes(
            $"Content-Length: {payload.WrittenCount.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
        await _stream.WriteAsync(header, cancellationToken);
        await _stream.WriteAsync(payload.WrittenMemory, cancellationToken);
    }

    protected override async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        await _stream.FlushAsync(cancellationToken);
    }

    public void DeserializationComplete(JsonRpcMessage message)
    {
        _inboundPayloads.TryRemove(message, out var payload);
        try
        {
            if (Formatter is IJsonRpcMessageBufferManager formatterBufferManager)
            {
                formatterBufferManager.DeserializationComplete(message);
            }
        }
        finally
        {
            if (payload is not null)
            {
                CryptographicOperations.ZeroMemory(payload);
            }
        }
    }

    protected override void DisposeReader()
    {
        try
        {
            base.DisposeReader();
        }
        finally
        {
            foreach (var message in _inboundPayloads.Keys)
            {
                if (_inboundPayloads.TryRemove(message, out var payload))
                {
                    CryptographicOperations.ZeroMemory(payload);
                }
            }
        }
    }

    private static int ParseContentLength(ReadOnlySpan<byte> header)
    {
        int? contentLength = null;
        var remaining = header;
        while (!remaining.IsEmpty)
        {
            var lineEnd = remaining.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> line;
            if (lineEnd < 0)
            {
                line = remaining;
                remaining = [];
            }
            else
            {
                line = remaining[..lineEnd];
                remaining = remaining[(lineEnd + 2)..];
            }

            var colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                throw new InvalidDataException("JSON-RPC header is malformed.");
            }

            var name = line[..colon];
            var value = TrimAsciiWhitespace(line[(colon + 1)..]);
            if (!AsciiEqualsIgnoreCase(name, "Content-Length"u8))
            {
                continue;
            }

            if (contentLength.HasValue)
            {
                throw new InvalidDataException(
                    "JSON-RPC header contains duplicate Content-Length fields.");
            }

            if (!TryParseContentLength(value, out var parsed))
            {
                throw new InvalidDataException("JSON-RPC Content-Length is invalid.");
            }

            if (parsed > MaximumPayloadLength)
            {
                throw new InvalidDataException(PayloadLimitMessage);
            }

            contentLength = parsed;
        }

        return contentLength
            ?? throw new InvalidDataException("JSON-RPC Content-Length is required.");
    }

    private static bool TryParseContentLength(ReadOnlySpan<byte> value, out int result)
    {
        result = 0;
        if (value.IsEmpty)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is < (byte)'0' or > (byte)'9')
            {
                return false;
            }

            var digit = character - (byte)'0';
            if (result > (int.MaxValue - digit) / 10)
            {
                return false;
            }

            result = (result * 10) + digit;
        }

        return true;
    }

    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> value)
    {
        while (!value.IsEmpty && value[0] is (byte)' ' or (byte)'\t')
        {
            value = value[1..];
        }

        while (!value.IsEmpty && value[^1] is (byte)' ' or (byte)'\t')
        {
            value = value[..^1];
        }

        return value;
    }

    private static bool AsciiEqualsIgnoreCase(
        ReadOnlySpan<byte> left,
        ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var index = 0; index < left.Length; index++)
        {
            var leftCharacter = left[index];
            var rightCharacter = right[index];
            if (leftCharacter is >= (byte)'A' and <= (byte)'Z')
            {
                leftCharacter += (byte)('a' - 'A');
            }

            if (rightCharacter is >= (byte)'A' and <= (byte)'Z')
            {
                rightCharacter += (byte)('a' - 'A');
            }

            if (leftCharacter != rightCharacter)
            {
                return false;
            }
        }

        return true;
    }

    private async Task ReadExactlyAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        while (!destination.IsEmpty)
        {
            var bytesRead = await _stream.ReadAsync(destination, cancellationToken);
            if (bytesRead == 0)
            {
                throw new EndOfStreamException("JSON-RPC payload ended unexpectedly.");
            }

            destination = destination[bytesRead..];
        }
    }

    private sealed class BoundedBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private const int InitialCapacity = 256;
        private readonly int _maximumCapacity;
        private byte[] _buffer;
        private int _writtenCount;

        internal BoundedBufferWriter(int maximumCapacity)
        {
            _maximumCapacity = maximumCapacity;
            _buffer = ArrayPool<byte>.Shared.Rent(
                Math.Min(InitialCapacity, maximumCapacity));
        }

        internal bool LimitExceeded { get; private set; }

        internal int WrittenCount => _writtenCount;

        internal ReadOnlyMemory<byte> WrittenMemory =>
            _buffer.AsMemory(0, _writtenCount);

        public void Advance(int count)
        {
            if (count < 0 || count > _maximumCapacity - _writtenCount)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            _writtenCount += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            var available = Math.Min(
                _buffer.Length - _writtenCount,
                _maximumCapacity - _writtenCount);
            return _buffer.AsMemory(
                _writtenCount,
                available);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            var available = Math.Min(
                _buffer.Length - _writtenCount,
                _maximumCapacity - _writtenCount);
            return _buffer.AsSpan(
                _writtenCount,
                available);
        }

        public void Dispose()
        {
            var buffer = _buffer;
            _buffer = [];
            if (buffer.Length != 0)
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private void EnsureCapacity(int sizeHint)
        {
            if (sizeHint < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sizeHint));
            }

            sizeHint = Math.Max(sizeHint, 1);
            if (sizeHint > _maximumCapacity - _writtenCount)
            {
                LimitExceeded = true;
                throw new InvalidDataException(PayloadLimitMessage);
            }

            if (sizeHint <= _buffer.Length - _writtenCount)
            {
                return;
            }

            var requiredCapacity = _writtenCount + sizeHint;
            var newCapacity = Math.Min(
                _maximumCapacity,
                Math.Max(requiredCapacity, _buffer.Length * 2));
            var newBuffer = ArrayPool<byte>.Shared.Rent(newCapacity);
            _buffer.AsSpan(0, _writtenCount).CopyTo(newBuffer);
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
            _buffer = newBuffer;
        }
    }
}
