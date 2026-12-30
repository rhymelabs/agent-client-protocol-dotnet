using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

/// <summary>Kiro's reported consent scope. The host must validate paths and policy independently.</summary>
public sealed record KiroConsent(string? Capability, string? Resource, string? AskType,
    string? TriggeringResource, string? WorkspaceRoot);

/// <summary>Reported single-recipient send, not a delivery receipt or authorization.</summary>
public sealed record KiroMessageRequest(string RecipientSessionId, string? Location, string Message);

/// <summary>V3 request metadata. Command is a reported description, not the invocation's raw input.</summary>
public sealed record KiroPermission(string? ToolId, string? RequesterSessionId, string? Command, KiroConsent? Consent)
{
    public KiroMessageRequest? SendMessage { get; init; }
}

public static class KiroPermissionExtensions
{
    public static KiroPermission? GetKiroPermission(this RequestPermissionRequest request)
    {
        var kiro = KiroMetadata.From(request);
        if (kiro.ValueKind != JsonValueKind.Object) return null;
        var consent = kiro.Field("consent");
        var send = kiro.Field("sendMessage");
        var recipient = send.Field("recipient");
        return new(kiro.Text("toolId"), kiro.Field("requester").Text("sessionId"), kiro.Text("command"),
            consent.ValueKind == JsonValueKind.Object
                ? new KiroConsent(consent.Text("capability"), consent.Text("resource"), consent.Text("askType"),
                    consent.Text("triggeringResource"), consent.Text("workspaceRoot"))
                : null)
        {
            SendMessage = kiro.Text("toolId") == "send_message" && send.Field("recipients").ValueKind == JsonValueKind.Undefined &&
                recipient.Text("sessionId") is { } id &&
                !string.IsNullOrWhiteSpace(id) && send.Text("message") is { } text
                ? new(id, recipient.Text("location"), text) : null
        };
    }
}
