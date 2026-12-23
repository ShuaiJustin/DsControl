using System.IO.Pipes;
using System.Text;
using DsControl.Contracts;
using DsControl.Contracts.Rpc;
using FluentAssertions;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace DsControl.Service.Tests.Rpc;

public sealed class BoundedRpcFramingTests
{
    private const int MaximumHeaderLength = 8 * 1024;
    private const int MaximumPayloadLength = 1024 * 1024;

    public static TheoryData<string, byte[]> InvalidFrames
    {
        get
        {
            var request = Encoding.UTF8.GetBytes(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"GetBootstrapStatusAsync\"}");
            var duplicateHeader = Encoding.ASCII.GetBytes(
                $"Content-Length: {request.Length}\r\nContent-Length: {request.Length}\r\n\r\n");

            return new TheoryData<string, byte[]>
            {
                { "unterminated header at limit", Encoding.ASCII.GetBytes(new string('A', MaximumHeaderLength)) },
                { "terminated header over limit", Encoding.ASCII.GetBytes($"X-Test: {new string('A', MaximumHeaderLength)}\r\n\r\n") },
                { "duplicate content length", [.. duplicateHeader, .. request] },
                { "missing content length", [.. Encoding.ASCII.GetBytes("X-Test: value\r\n\r\n"), .. request] },
                { "malformed content length", Encoding.ASCII.GetBytes("Content-Length: nope\r\n\r\n") },
                { "negative content length", Encoding.ASCII.GetBytes("Content-Length: -1\r\n\r\n") },
                { "overlong content length", Encoding.ASCII.GetBytes("Content-Length: 999999999999999999999999999999\r\n\r\n") },
                { "payload over limit", Encoding.ASCII.GetBytes($"Content-Length: {MaximumPayloadLength + 1}\r\n\r\n") },
            };
        }
    }

    [Theory]
    [MemberData(nameof(InvalidFrames))]
    public async Task Invalid_frame_closes_only_the_offending_connection(
        string _,
        byte[] frame)
    {
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;
        await using var host = await RpcTestHost.StartAsync(cancellationToken);
        await using var malicious = new NamedPipeClientStream(
            ".",
            host.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        await malicious.ConnectAsync(cancellationToken);

        var closedDuringWrite = false;
        try
        {
            await malicious.WriteAsync(frame, cancellationToken);
            await malicious.FlushAsync(cancellationToken);
        }
        catch (IOException)
        {
            closedDuringWrite = true;
        }

        if (!closedDuringWrite)
        {
            await AssertConnectionClosedAsync(malicious, cancellationToken);
        }

        await using var normal = await DsControlRpcClient.ConnectAsync(
            host.PipeName,
            cancellationToken);
        var status = await normal.Proxy.GetBootstrapStatusAsync(cancellationToken);

        status.ApiVersion.Should().Be(ApiVersion.Current);
    }

    [Fact]
    public async Task Outgoing_payload_over_limit_is_rejected_before_writing()
    {
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;
        using var stream = new MemoryStream();
        var message = new JsonRpcRequest
        {
            Method = "oversized",
            Arguments = new object[] { new string('x', MaximumPayloadLength) },
        };
        var handler = DsControlRpcProtocol.CreateMessageHandler(stream);
        Func<Task> write = async () =>
            await handler.WriteAsync(message, cancellationToken);

        try
        {
            var error = await write.Should().ThrowAsync<InvalidDataException>();

            error.Which.Message.Should().Be("JSON-RPC payload exceeds the configured limit.");
            stream.Length.Should().Be(0);
        }
        finally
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
    }

    private static async Task AssertConnectionClosedAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        try
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken);
            bytesRead.Should().Be(0);
        }
        catch (IOException)
        {
            // A broken named pipe is the expected rejection signal on Windows.
        }
    }

    private static CancellationTokenSource CreateDeadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }
}
