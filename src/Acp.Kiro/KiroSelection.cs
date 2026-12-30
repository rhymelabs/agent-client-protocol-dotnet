using System.Runtime.CompilerServices;

namespace Acp.Kiro;

public sealed class KiroSelectionException(string message) : InvalidOperationException(message);

/// <summary>Point-in-time session configuration, not evidence of which backend served a prompt.</summary>
public sealed class KiroSelection
{
    readonly AcpSession session;
    public string RequestedModelId { get; }
    public string? RequestedEffort { get; }
    public KiroModelCatalog Confirmed { get; }

    internal KiroSelection(AcpSession session, string modelId, string? effort, KiroModelCatalog confirmed)
    {
        this.session = session;
        RequestedModelId = modelId;
        RequestedEffort = effort;
        Confirmed = confirmed;
    }

    /// <summary>Prompt the selected model to attempt a single peer send. This is not a direct send RPC.</summary>
    /// <remarks>Enumerating may consume credits and wake the recipient. No permission is granted automatically.
    /// The returned prompt response is not evidence of delivery.</remarks>
    public async IAsyncEnumerable<PromptEvent> PromptPeerMessageAsync(KiroPeerRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (session.Id != request.SenderSessionId) throw new ArgumentException("The sender must match the selected session.", nameof(request));
        if (session.GetKiroSessionTools().Messaging != true)
            throw new KiroSelectionException("Kiro has not confirmed messaging on this session.");
        await foreach (var item in PromptAsync(request.Prompt(), cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    /// <summary>Check the latest known configuration at enumeration time, without silently reselecting.</summary>
    public async IAsyncEnumerable<PromptEvent> PromptAsync(string text,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KiroModelCatalog.Parse(session.ConfigOptions).RequireCurrent(RequestedModelId, RequestedEffort);
        await foreach (var item in session.PromptAsync(text, cancellationToken).ConfigureAwait(false))
            yield return item;
    }
}
