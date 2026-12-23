using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Conduit;

/// <summary>Explains rejected HTTP requests in the JSON-RPC shape that MCP clients display.</summary>
static class HttpJsonRpcError
{
    const int ParseError = -32700;
    const int ServerError = -32000;

    internal static Task RejectAsync(HttpContext context, int statusCode, string message)
        => WriteAsync(context, statusCode, ServerError, message);

    /// <summary>The MCP endpoint leaves malformed JSON unhandled, which clients see as a server crash.</summary>
    internal static async Task HandleParseErrorsAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (JsonException exception) when (!context.Response.HasStarted)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, ParseError, "Parse error: " + exception.Message);
        }
    }

    static Task WriteAsync(HttpContext context, int statusCode, int code, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id = (object?)null, error = new { code, message } });
    }
}
