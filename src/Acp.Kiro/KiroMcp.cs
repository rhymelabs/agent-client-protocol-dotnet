using System.Text.Json;

namespace Acp.Kiro;

/// <summary>A session's MCP report, not permission to use a server or its tools.</summary>
public sealed record KiroMcpStatus(string SessionId, IReadOnlyList<KiroMcpServerStatus> Servers, JsonElement Fields);

/// <summary>Status is the original wire value, including unknown states. Missing details are Undefined.</summary>
public sealed record KiroMcpServerStatus(string Name, string Status, JsonElement Fields)
{
    public JsonElement Error => Fields.Field("error");
    public JsonElement Tools => Fields.Field("tools");
    public JsonElement Prompts => Fields.Field("prompts");
    public JsonElement Resources => Fields.Field("resources");
    public JsonElement ResourceTemplates => Fields.Field("resourceTemplates");
}

public static class KiroMcp
{
    /// <summary>Read a scoped _kiro/mcp/status push. Unrecognized or malformed reports stay raw.</summary>
    public static KiroMcpStatus? GetKiroMcpStatus(this ExtensionNotification notification)
    {
        var data = notification.Params;
        if (notification.Method != "_kiro/mcp/status" || data.Text("sessionId") is not string sessionId ||
            string.IsNullOrWhiteSpace(sessionId) || data.Field("servers") is not { ValueKind: JsonValueKind.Array } servers)
            return null;

        var rows = new List<KiroMcpServerStatus>();
        foreach (var server in servers.EnumerateArray())
        {
            var name = server.Text("name");
            var status = server.Text("status");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(status)) return null;
            rows.Add(new(name, status, server));
        }
        return new(sessionId, rows.AsReadOnly(), data);
    }
}
