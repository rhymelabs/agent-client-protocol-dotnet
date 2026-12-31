namespace Acp.Kiro;

public static class KiroModeExtensions
{
    /// <summary>Change only Kiro's advertised mode selector. Check the reply and the latest catalog.</summary>
    public static async Task<KiroConfigurationSelector> SetKiroModeAsync(this AcpSession session, string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var mode = KiroConfigurationExtensions.Read(session.ConfigOptions, "mode");
        if (mode == null || !mode.Choices.Any(choice => choice.Value == value))
            throw new NotSupportedException("Kiro did not offer that mode in its configuration selector.");

        var reply = await session.SetConfigOptionAsync("mode", value, cancellationToken).ConfigureAwait(false);
        var confirmed = KiroConfigurationExtensions.Read(reply.ConfigOptions, "mode");
        var latest = KiroConfigurationExtensions.Read(session.ConfigOptions, "mode");
        if (confirmed?.CurrentValue != value || latest?.CurrentValue != value)
            throw new KiroSelectionException("Kiro did not confirm the requested mode.");
        return latest;
    }
}
