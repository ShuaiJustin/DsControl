using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DsControl.Contracts.Rpc;
using FluentAssertions;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using StreamJsonRpc.Reflection;

namespace DsControl.Service.Tests.Rpc;

public sealed class BoundedRpcBufferClearingTests
{
    [Fact]
    public async Task Outgoing_buffers_are_cleared_on_resize_and_dispose()
    {
        byte[]? resizedBuffer = null;
        byte[]? disposedBuffer = null;
        var formatter = new InspectingFormatter
        {
            SerializeHandler = writer =>
            {
                var initial = writer.GetMemory(1);
                resizedBuffer = GetUnderlyingArray(initial);
                initial.Span.Fill(0xA5);
                writer.Advance(1);

                var resized = writer.GetMemory(1024);
                disposedBuffer = GetUnderlyingArray(resized);
                resized.Span.Fill(0x5A);
                writer.Advance(1);
            },
        };
        using var stream = new MemoryStream();
        var handler = CreateHandler(stream, formatter);

        try
        {
            await handler.WriteAsync(
                new JsonRpcRequest { Method = "sensitive" },
                TestContext.Current.CancellationToken);

            resizedBuffer.Should().NotBeNull();
            disposedBuffer.Should().NotBeNull();
            resizedBuffer.Should().NotBeSameAs(disposedBuffer);
            resizedBuffer!.Should().OnlyContain(value => value == 0);
            disposedBuffer!.Should().OnlyContain(value => value == 0);
        }
        finally
        {
            await DisposeHandlerAsync(handler);
        }
    }

    [Fact]
    public async Task Outgoing_buffer_is_fully_cleared_when_formatter_throws_before_advance()
    {
        byte[]? capturedBuffer = null;
        var formatter = new InspectingFormatter
        {
            SerializeHandler = writer =>
            {
                var memory = writer.GetMemory(64);
                capturedBuffer = GetUnderlyingArray(memory);
                memory.Span.Fill(0xC3);
                throw new JsonException("formatter failed");
            },
        };
        using var stream = new MemoryStream();
        var handler = CreateHandler(stream, formatter);
        Func<Task> write = async () => await handler.WriteAsync(
            new JsonRpcRequest { Method = "sensitive" },
            TestContext.Current.CancellationToken);

        try
        {
            await write.Should().ThrowAsync<JsonException>();

            capturedBuffer.Should().NotBeNull();
            capturedBuffer!.Should().OnlyContain(value => value == 0);
            stream.Length.Should().Be(0);
        }
        finally
        {
            await DisposeHandlerAsync(handler);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incoming_payload_is_cleared_after_deserialize(bool throwOnDeserialize)
    {
        const string payloadJson =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"login\",\"params\":[\"secret\"]}";
        var payload = Encoding.UTF8.GetBytes(payloadJson);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        using var stream = new MemoryStream([.. header, .. payload]);
        var formatter = new InspectingFormatter
        {
            ThrowOnDeserialize = throwOnDeserialize,
        };
        var handler = CreateHandler(stream, formatter);

        try
        {
            if (throwOnDeserialize)
            {
                Func<Task> read = async () =>
                    _ = await handler.ReadAsync(TestContext.Current.CancellationToken);
                await read.Should().ThrowAsync<JsonException>();
            }
            else
            {
                var message = await handler.ReadAsync(TestContext.Current.CancellationToken);
                message.Should().NotBeNull();
                formatter.DeserializedPayload.Should().Contain(value => value != 0);
                var bufferManager = handler.Should()
                    .BeAssignableTo<IJsonRpcMessageBufferManager>()
                    .Subject;
                bufferManager.DeserializationComplete(message!);
            }

            formatter.DeserializedPayload.Should().NotBeNull();
            formatter.DeserializedPayload!.Should().OnlyContain(value => value == 0);
        }
        finally
        {
            await DisposeHandlerAsync(handler);
        }
    }

    [Fact]
    public async Task Incoming_payload_is_cleared_when_handler_is_disposed_before_completion()
    {
        const string payloadJson =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"login\",\"params\":[\"secret\"]}";
        var payload = Encoding.UTF8.GetBytes(payloadJson);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        using var stream = new MemoryStream([.. header, .. payload]);
        var formatter = new InspectingFormatter();
        var handler = CreateHandler(stream, formatter);
        var disposed = false;

        try
        {
            var message = await handler.ReadAsync(TestContext.Current.CancellationToken);
            message.Should().NotBeNull();
            formatter.DeserializedPayload.Should().Contain(value => value != 0);

            await DisposeHandlerAsync(handler);
            disposed = true;

            formatter.DeserializedPayload!.Should().OnlyContain(value => value == 0);
        }
        finally
        {
            if (!disposed)
            {
                await DisposeHandlerAsync(handler);
            }
        }
    }

    private static IJsonRpcMessageHandler CreateHandler(
        Stream stream,
        IJsonRpcMessageFormatter formatter)
    {
        var handlerType = typeof(DsControlRpcProtocol).Assembly.GetType(
            "DsControl.Contracts.Rpc.BoundedHeaderDelimitedMessageHandler",
            throwOnError: true)!;
        var constructor = handlerType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(Stream), typeof(IJsonRpcMessageFormatter)],
            modifiers: null)
            ?? throw new InvalidOperationException("Bounded handler constructor was not found.");
        return (IJsonRpcMessageHandler)constructor.Invoke([stream, formatter]);
    }

    private static byte[] GetUnderlyingArray(Memory<byte> memory)
    {
        MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)memory, out var segment)
            .Should().BeTrue();
        return segment.Array!;
    }

    private static byte[] GetUnderlyingArray(ReadOnlyMemory<byte> memory)
    {
        MemoryMarshal.TryGetArray(memory, out var segment).Should().BeTrue();
        return segment.Array!;
    }

    private static async ValueTask DisposeHandlerAsync(IJsonRpcMessageHandler handler)
    {
        if (handler is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        else if (handler is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private sealed class InspectingFormatter : IJsonRpcMessageFormatter
    {
        public Action<IBufferWriter<byte>>? SerializeHandler { get; init; }

        public bool ThrowOnDeserialize { get; init; }

        public byte[]? DeserializedPayload { get; private set; }

        public JsonRpcMessage Deserialize(ReadOnlySequence<byte> contentBuffer)
        {
            contentBuffer.IsSingleSegment.Should().BeTrue();
            DeserializedPayload = GetUnderlyingArray(contentBuffer.First);
            if (ThrowOnDeserialize)
            {
                throw new JsonException("deserialize failed");
            }

            return new JsonRpcRequest { Method = "login" };
        }

        public void Serialize(IBufferWriter<byte> bufferWriter, JsonRpcMessage message)
        {
            SerializeHandler?.Invoke(bufferWriter);
        }

        public object GetJsonText(JsonRpcMessage message) => "{}";
    }
}
