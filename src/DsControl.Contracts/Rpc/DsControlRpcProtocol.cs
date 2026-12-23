using System.Text.Json;
using StreamJsonRpc;

namespace DsControl.Contracts.Rpc;

public static class DsControlRpcProtocol
{
    public static IJsonRpcMessageHandler CreateMessageHandler(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        formatter.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
        formatter.JsonSerializerOptions.MaxDepth = 32;
        return new BoundedHeaderDelimitedMessageHandler(stream, formatter);
    }
}
