using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Escalated.Controllers.Api;

/// <summary>
/// The MCP endpoint (<c>docs/mcp.md</c>): Streamable HTTP, stateless, one JSON-RPC 2.0 message per
/// POST and one JSON answer (no SSE stream, no session id). GET and DELETE answer 405, as the
/// transport allows for a server that offers neither a server-to-client stream nor sessions.
///
/// <para>Notifications and client responses are accepted with 202 and no body. A body that is not
/// JSON, not a JSON-RPC 2.0 message, or a batch answers 400 with a JSON-RPC error. Method errors
/// (unknown method or tool, bad params) answer 200 with the error in the body, as JSON-RPC does.</para>
///
/// <para>The token, its owner, the origin and the rate limit are checked before this runs, by the
/// endpoint's own pipeline (<see cref="McpGuardMiddleware"/>); every call acts as the agent who owns
/// the token, inside that agent's ticket visibility.</para>
/// </summary>
[Route("support/api/v1/mcp")]
[EscalatedPrefixedRoute]
[AllowAnonymous]
[McpUser]
public class McpController : ControllerBase
{
    private readonly McpServer _server;
    private readonly TicketAccess _access;
    private readonly EscalatedOptions _options;
    private readonly ILogger<McpController> _logger;

    public McpController(McpServer server, TicketAccess access, IOptions<EscalatedOptions> options, ILogger<McpController> logger)
    {
        _server = server;
        _access = access;
        _options = options.Value;
        _logger = logger;
    }

    [HttpGet("")]
    [HttpDelete("")]
    public IActionResult NotAllowed()
    {
        if (!HttpContext.Items.ContainsKey(McpOwnerMiddleware.UserIdKey))
        {
            return NotFound();
        }

        Response.Headers.Allow = "POST";
        return StatusCode(StatusCodes.Status405MethodNotAllowed);
    }

    [HttpPost("")]
    public async Task<IActionResult> Handle(CancellationToken ct)
    {
        if (HttpContext.Items[McpOwnerMiddleware.UserKey] is not ClaimsPrincipal user
            || HttpContext.Items[McpOwnerMiddleware.UserIdKey] is not string userId)
        {
            // Reached without the endpoint's pipeline (a path it did not recognise): refuse.
            return NotFound();
        }

        string body;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync(ct);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return Error(null, new JsonRpcException(JsonRpcException.ParseError, "Parse error: the body is not valid JSON."), 400);
        }

        using (document)
        {
            var message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object || !message.EnumerateObject().Any())
            {
                var batch = message.ValueKind == JsonValueKind.Array && message.GetArrayLength() > 0;
                return Error(null, new JsonRpcException(JsonRpcException.InvalidRequest, batch
                    ? "Batch requests are not supported: send one JSON-RPC message per request."
                    : "Invalid Request: expected a JSON-RPC 2.0 message object."), 400);
            }

            var hasId = message.TryGetProperty("id", out var idElement);
            object? id = null;
            if (hasId && idElement.ValueKind == JsonValueKind.String)
            {
                id = idElement.GetString();
            }
            else if (hasId && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var number))
            {
                id = number;
            }

            var validId = id is not null;
            if (!message.TryGetProperty("jsonrpc", out var jsonrpc) || jsonrpc.ValueKind != JsonValueKind.String
                || jsonrpc.GetString() != "2.0" || (hasId && !validId))
            {
                return Error(id, new JsonRpcException(JsonRpcException.InvalidRequest,
                    "Invalid Request: expected \"jsonrpc\": \"2.0\" and a string or number id."), 400);
            }

            if (!message.TryGetProperty("method", out var methodElement) || methodElement.ValueKind == JsonValueKind.Null)
            {
                // A client's response to a server request. This server sends none, so there is
                // nothing to match it to: accept and drop it.
                if (hasId && (message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _)))
                {
                    return StatusCode(StatusCodes.Status202Accepted);
                }

                return Error(id, new JsonRpcException(JsonRpcException.InvalidRequest, "Invalid Request: no method."), 400);
            }

            if (methodElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(methodElement.GetString()))
            {
                return Error(id, new JsonRpcException(JsonRpcException.InvalidRequest, "Invalid Request: method must be a string."), 400);
            }

            var method = methodElement.GetString()!;

            // A notification (no id): notifications/initialized, cancelled, ...
            if (!hasId)
            {
                return StatusCode(StatusCodes.Status202Accepted);
            }

            var version = Request.Headers["MCP-Protocol-Version"].ToString();
            if (method != "initialize" && version.Length > 0 && !McpServer.SupportsVersion(version))
            {
                return Error(id, new JsonRpcException(JsonRpcException.InvalidRequest, $"Unsupported MCP-Protocol-Version: {version}.",
                    new Dictionary<string, object?> { ["supported"] = McpServer.ProtocolVersions }), 400);
            }

            var parameters = message.TryGetProperty("params", out var paramsElement) ? paramsElement : default;
            var emptyList = parameters.ValueKind == JsonValueKind.Array && parameters.GetArrayLength() == 0;
            if (parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object) && !emptyList)
            {
                return Error(id, new JsonRpcException(JsonRpcException.InvalidParams, "Invalid params: params must be an object."));
            }

            try
            {
                var result = await _access.ForUserAsync(user, () => _server.CallAsync(method, parameters, userId,
                    granted => new McpContext(userId, user, Request, HttpContext.RequestServices, _options, granted, ct), ct), ct);
                return Json(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
            }
            catch (JsonRpcException e)
            {
                return Error(id, e);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "The MCP method {Method} failed.", method);
                return Error(id, new JsonRpcException(JsonRpcException.InternalError, "Internal error."));
            }
        }
    }

    private ContentResult Error(object? id, JsonRpcException error, int status = 200) =>
        Json(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error.ToError() }, status);

    private static ContentResult Json(object payload, int status = 200) => new()
    {
        Content = JsonSerializer.Serialize(payload, McpServer.Json),
        ContentType = "application/json",
        StatusCode = status,
    };
}

/// <summary>
/// Puts the token's owner back as the request's user before Escalated's filters run: the host's
/// authentication, which runs after the endpoint's pipeline, may have signed in someone else (a
/// browser cookie) or no one.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class McpUserAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (context.HttpContext.Items[McpOwnerMiddleware.UserKey] is ClaimsPrincipal user)
        {
            context.HttpContext.User = user;
        }
    }
}
