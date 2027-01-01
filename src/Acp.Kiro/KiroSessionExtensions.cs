using Acp.Protocol;

namespace Acp.Kiro;

public static class KiroSessionExtensions
{
    /// <summary>Set a model, then optionally an effort from that model's refreshed metadata.</summary>
    /// <remarks>Never retries or rolls back. If the effort change fails, the model may already have changed.</remarks>
    public static async Task<KiroSelection> SelectKiroModelAsync(this AcpSession session, string modelId,
        string? effort = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (effort != null) ArgumentException.ThrowIfNullOrWhiteSpace(effort);
        var initial = await session.GetKiroModelsAsync(cancellationToken).ConfigureAwait(false);
        initial.RequireOffered(modelId);

        var selected = await session.SetConfigOptionAsync("model", modelId, cancellationToken).ConfigureAwait(false);
        var confirmed = KiroModelCatalog.Parse(selected.ConfigOptions);
        confirmed.RequireModel(modelId, effort);
        if (effort != null)
        {
            // Both the model reply and any newer notification must still offer this level.
            KiroModelCatalog.Parse(session.ConfigOptions).RequireModel(modelId, effort);
            var updated = await session.SetConfigOptionAsync("effortLevel", effort, cancellationToken).ConfigureAwait(false);
            confirmed = KiroModelCatalog.Parse(updated.ConfigOptions);
            confirmed.RequireCurrent(modelId, effort);
        }
        KiroModelCatalog.Parse(session.ConfigOptions).RequireCurrent(modelId, effort);
        return new KiroSelection(session, modelId, effort, confirmed);
    }

    /// <summary>Verify an existing selection without changing the session, for example after session/load.</summary>
    /// <remarks>Use the returned selection to recheck the pin when starting a prompt.</remarks>
    public static async Task<KiroSelection> ConfirmKiroModelAsync(this AcpSession session, string modelId,
        string? effort = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (effort != null) ArgumentException.ThrowIfNullOrWhiteSpace(effort);
        var catalog = await session.GetKiroModelsAsync(cancellationToken).ConfigureAwait(false);
        catalog.RequireCurrent(modelId, effort);
        return new KiroSelection(session, modelId, effort, catalog);
    }

    /// <summary>Discover advertised models. On a cold load the saved values may precede the picker.</summary>
    public static async Task<KiroModelCatalog> GetKiroModelsAsync(this AcpSession session,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            bool restored = session.Initial is LoadSessionResponse or ResumeSessionResponse;
            var snapshot = await session.WaitForConfigOptionsAsync(
                options => KiroModelCatalog.IsReady(options, restored), deadline.Token).ConfigureAwait(false);
            return KiroModelCatalog.Parse(snapshot);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Kiro did not report a model catalog within 15 seconds.");
        }
    }
}
