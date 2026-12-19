using Microsoft.AspNetCore.Http;
using SqlFlow.ControlPlane.Security;

namespace SqlFlow.ControlPlane.Api;

/// <summary>
/// The surfaces an AI client reaches the control plane through, as the MCP server marks its calls with
/// <see cref="HeaderName"/>. The caller's own bearer still decides what it may do; the marker only narrows, so a request
/// that omits it gets nothing more than its token already allows. The model cannot set the header, which is the property
/// that matters: the MCP server sets it on every control-plane call it makes, from how the session was opened and never
/// from a tool's argument, so the model cannot opt out of the narrowing.
/// <para>
/// <see cref="AssistantValue"/> marks the AI assistant surface: requests the GUI chat and Slack assistants make. Both
/// gateways point the MCP connector at <c>?surface=assistant</c>, and a marked call is held to the routes opened to
/// assistant runs (<c>AssistantDelegationMiddleware</c>), whatever credential it carries. What that marker narrows is
/// data, never schema. Schema (table and column names, definitions, flow YAML, executed statements) is not sensitive and
/// is served to the assistant as to anyone else. A data-operations task the assistant enqueues reads live rows, so it
/// must read nothing a query from the assistant could not: it passes the read-only and column guards first
/// (<see cref="ColumnPolicyGuard.EnsureTaskAllowedAsync"/>).
/// </para>
/// <para>
/// <see cref="McpValue"/> marks every other call an MCP server makes: a person's own assistant (an editor's agent, a
/// coding assistant) over stdio, or over HTTP in a session that is not the assistant surface. Such a call keeps
/// everything its token allows except what <see cref="DestructiveOperations"/> holds back: it starts no operation that
/// destroys or reverses what earlier runs wrote.
/// </para>
/// </summary>
public static class AssistantScope
{
    /// <summary>The request header marking the surface an MCP server's call comes from.</summary>
    public const string HeaderName = "X-SqlFlow-Surface";

    /// <summary>The <see cref="HeaderName"/> value of the assistant surface.</summary>
    public const string AssistantValue = "assistant";

    /// <summary>The <see cref="HeaderName"/> value of every other call an MCP server makes.</summary>
    public const string McpValue = "mcp";

    /// <summary>Whether <paramref name="http"/> carries the assistant surface marker.</summary>
    public static bool IsAssistant(HttpContext http) => Carries(http, AssistantValue);

    /// <summary>Whether <paramref name="http"/> carries the marker an MCP server puts on its calls outside the assistant
    /// surface.</summary>
    public static bool IsMcp(HttpContext http) => Carries(http, McpValue);

    /// <summary>
    /// Whether <paramref name="http"/> comes from an AI client: a call an MCP server marked (either surface), or one
    /// made with a token delegated to an assistant run (<see cref="AssistantDelegation.IsDelegated"/>), whichever
    /// marker it carries.
    /// </summary>
    public static bool IsAiClient(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        return AssistantDelegation.IsDelegated(http.User) || IsAssistant(http) || IsMcp(http);
    }

    private static bool Carries(HttpContext http, string value)
    {
        ArgumentNullException.ThrowIfNull(http);
        return http.Request.Headers.TryGetValue(HeaderName, out var values)
            && values.Any(v => string.Equals(v?.Trim(), value, StringComparison.OrdinalIgnoreCase));
    }
}
