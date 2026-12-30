using System.Text.Json;
using System.Text.Json.Nodes;

namespace Acp.Kiro;

public enum KiroRelationshipAction { Enable, Disable }

/// <summary>Never treat an unconfirmed write as a refusal: it may have taken effect.</summary>
public union KiroRelationshipResult(KiroRelationshipRecorded, KiroRelationshipRefused, KiroRelationshipUnconfirmed);
public sealed record KiroRelationshipRecorded(string ParentSessionId, string ChildSessionId,
    KiroRelationshipAction Action, KiroSessionRelationships Parent, KiroSessionRelationships Child);
public sealed record KiroRelationshipRefused(string Reason, AcpException Error);
public sealed record KiroRelationshipUnconfirmed(string Reason, AcpException? Error = null);

public static class KiroRelationships
{
    const string Method = "_kiro/session/recordRelationship";

    /// <summary>Request one link change. Both enable and disable can wake the parent and consume credits.</summary>
    /// <remarks>Never retries, reparents, prompts or loads a session. Re-read the child row after an
    /// unconfirmed outcome, cancellation after dispatch, or transport loss before deciding what to do.</remarks>
    public static async Task<KiroRelationshipResult> RecordKiroRelationshipAsync(this AcpClient client,
        string parentSessionId, string childSessionId, KiroRelationshipAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childSessionId);
        if (parentSessionId == childSessionId) throw new ArgumentException("A session cannot be its own parent.", nameof(childSessionId));
        if (!client.Agent.GetKiroCapabilities().ExtensionMethods.Contains(Method))
            throw new NotSupportedException($"Kiro did not advertise {Method}.");
        var request = new JsonObject
        {
            ["parentSessionId"] = parentSessionId,
            ["childSessionId"] = childSessionId,
            ["action"] = action switch
            {
                KiroRelationshipAction.Enable => "enable",
                KiroRelationshipAction.Disable => "disable",
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            }
        };
        JsonElement reply;
        try
        {
            reply = await client.CallExtensionAsync(Method, JsonElement.Parse(request.ToJsonString()), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AcpException error) when (error.ErrorData.Text("errorType") == "SessionRelationshipError")
        {
            var reason = error.ErrorData.Text("reason");
            if (reason is "link_ineligible" or "parent_conflict") return new KiroRelationshipRefused(reason, error);
            return new KiroRelationshipUnconfirmed(reason ?? "missing_reason", error);
        }

        if (reply.Text("parentSessionId") != parentSessionId || reply.Text("childSessionId") != childSessionId)
            return new KiroRelationshipUnconfirmed("endpoint_mismatch");
        var kiro = reply.Field("_meta").Field("kiro");
        var parent = KiroReporting.Relationships(kiro, "parentSessionRelationships");
        var child = KiroReporting.Relationships(kiro, "childSessionRelationships");
        // The parent need not enumerate local children. An explicitly empty child projection
        // confirms removal; an omitted or malformed one confirms nothing.
        if (parent == null || child == null || parent.ParentSessionId == parentSessionId ||
            (action == KiroRelationshipAction.Enable && parent.ParentSessionId == childSessionId) ||
            child.ParentSessionId != (action == KiroRelationshipAction.Enable ? parentSessionId : null))
            return new KiroRelationshipUnconfirmed("projection_mismatch");
        return new KiroRelationshipRecorded(parentSessionId, childSessionId, action, parent, child);
    }
}
