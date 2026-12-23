using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Conduit;

/// <summary>
/// Sessions let a client cancel a call with a second request.
/// This class makes sure that they do not take anything away: clients survive a server restart, and a lost connection still cancels its call.
/// </summary>
sealed class HttpSessions : ISessionMigrationHandler
{
    // tools do not depend on what a client said about itself, so an unknown session can continue as if nothing happened
    ValueTask<InitializeRequestParams?> ISessionMigrationHandler.AllowSessionMigrationAsync(
        HttpContext context, string sessionId, CancellationToken cancellationToken)
        => new(new InitializeRequestParams
        {
            ProtocolVersion = context.Request.Headers["MCP-Protocol-Version"] is [{ Length: > 0 } version, ..] ? version : "2025-03-26",
            Capabilities = new(),
            ClientInfo = new() { Name = "unknown", Version = "" },
        });

    ValueTask ISessionMigrationHandler.OnSessionInitializedAsync(
        HttpContext context, string sessionId, InitializeRequestParams initializeParams, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    /// <summary>Ends the request of a cancelled call. The MCP library never answers it and would leave the connection open.</summary>
    internal static async Task EndCancelledRequestsAsync(HttpContext context, RequestDelegate next)
    {
        // not disposed, because a call can outlive its connection
        var end = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        context.RequestAborted = end.Token;
        context.Items[typeof(HttpSessions)] = end;
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (end.IsCancellationRequested) { }
    }

    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> HandleCancellation(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
        => async (request, ct) =>
        {
            var context = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
            var end = (CancellationTokenSource)context.Items[typeof(HttpSessions)]!;
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, end.Token);
            try
            {
                return await next(request, either.Token);
            }
            finally
            {
                // with the older SSE transport, all calls of a client share one GET request
                if (ct.IsCancellationRequested && HttpMethods.IsPost(context.Request.Method))
                    end.Cancel();
            }
        };
}
