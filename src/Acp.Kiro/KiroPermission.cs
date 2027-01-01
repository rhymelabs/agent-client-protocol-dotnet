using System.Text.Json;
using Acp.Protocol;
using static Acp.Kiro.KiroInteractionFields;

namespace Acp.Kiro;

/// <summary>Kiro's reported consent scope. The host must validate paths and policy independently.</summary>
public sealed record KiroConsent(string? Capability, string? Resource, string? AskType,
    string? TriggeringResource, string? WorkspaceRoot)
{
    /// <summary>Reported scope names in wire order. Null for an absent or malformed list, not a default grant.</summary>
    public IReadOnlyList<string>? Scopes { get; init; }
    public string? Scope { get; init; }
    public string? Source { get; init; }
    public bool? PersistableConsent { get; init; }
    public string? PersistableConsentReason { get; init; }
}

/// <summary>Requester attribution on a permission request, not evidence of workflow progress or authority.</summary>
public sealed record KiroPermissionWorkflow(string? WorkflowId, string? WorkflowName, string? Type,
    string? NodeId, IReadOnlyList<string>? NodePath, string? BranchId, int? Iteration);

/// <summary>Reported single-recipient send, not a delivery receipt or authorization.</summary>
public sealed record KiroMessageRequest(string RecipientSessionId, string? Location, string Message);

/// <summary>V3 request metadata. Command is a reported description, not the invocation's raw input.</summary>
public sealed record KiroPermission(string? ToolId, string? RequesterSessionId, string? Command, KiroConsent? Consent)
{
    /// <summary>Kiro ask identity, distinct from the reverse request's JSON-RPC ID and tool call ID.</summary>
    public string? AskId { get; init; }
    public string? AskKind { get; init; }
    public int? ConsentRound { get; init; }
    public bool? AgentManagesTrust { get; init; }
    public string? RequesterRootSessionId { get; init; }
    public string? RequesterLaunchingSessionId { get; init; }
    public KiroPermissionWorkflow? RequesterWorkflow { get; init; }
    public KiroMessageRequest? SendMessage { get; init; }
}

public static class KiroPermissionExtensions
{
    public static KiroPermission? GetKiroPermission(this RequestPermissionRequest request)
    {
        var kiro = KiroMetadata.From(request);
        if (kiro.ValueKind != JsonValueKind.Object) return null;
        var consent = kiro.Field("consent");
        var requester = kiro.Field("requester");
        var workflow = requester.Field("workflow");
        var send = kiro.Field("sendMessage");
        var recipient = send.Field("recipient");
        return new(kiro.Text("toolId"), requester.Text("sessionId"), kiro.Text("command"),
            consent.ValueKind == JsonValueKind.Object
                ? new KiroConsent(consent.Text("capability"), consent.Text("resource"), consent.Text("askType"),
                    consent.Text("triggeringResource"), consent.Text("workspaceRoot"))
                {
                    Scopes = Identifiers(consent.Field("scopes")),
                    Scope = consent.Text("scope"),
                    Source = consent.Text("source"),
                    PersistableConsent = consent.Flag("persistableConsent"),
                    PersistableConsentReason = consent.Text("persistableConsentReason")
                }
                : null)
        {
            AskId = Identifier(kiro, "askId"),
            AskKind = Identifier(kiro, "askKind"),
            ConsentRound = Count(kiro.Field("consentRound")),
            AgentManagesTrust = kiro.Flag("agentManagesTrust"),
            RequesterRootSessionId = Identifier(requester, "rootSessionId"),
            RequesterLaunchingSessionId = Identifier(requester, "launchingSessionId"),
            RequesterWorkflow = workflow.ValueKind == JsonValueKind.Object
                ? new(Identifier(workflow, "workflowId"), workflow.Text("workflowName"), workflow.Text("type"),
                    Identifier(workflow, "nodeId"), Identifiers(workflow.Field("nodePath")), Identifier(workflow, "branchId"),
                    Count(workflow.Field("iteration"))) : null,
            SendMessage = kiro.Text("toolId") == "send_message" && send.Field("recipients").ValueKind == JsonValueKind.Undefined &&
                recipient.Text("sessionId") is { } id &&
                !string.IsNullOrWhiteSpace(id) && send.Text("message") is { } text
                ? new(id, recipient.Text("location"), text) : null
        };
    }
}

internal static class KiroInteractionFields
{
    public static string? Identifier(JsonElement data, string field) =>
        data.Text(field) is { } id && !string.IsNullOrWhiteSpace(id) ? id : null;

    public static int? Count(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var n) && n >= 0 ? n : null;

    // A partial list could change the meaning of a consent scope or a steering clear.
    public static IReadOnlyList<string>? Identifiers(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Array) return null;
        var items = new List<string>();
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) return null;
            items.Add(value.GetString()!);
        }
        return items.AsReadOnly();
    }
}
