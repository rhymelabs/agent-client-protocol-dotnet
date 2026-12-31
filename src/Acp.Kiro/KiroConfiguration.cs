using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

/// <summary>One reported selection and its advertised choices, including unfamiliar values.</summary>
public sealed record KiroConfigurationSelector(string CurrentValue, IReadOnlyList<SessionConfigSelectOption> Choices);

/// <summary>One replacement catalog. Missing or inconsistent selectors are null, not defaults.</summary>
public sealed record KiroConfiguration(string SessionId, KiroConfigurationSelector? Mode,
    KiroConfigurationSelector? Thinking, KiroConfigurationSelector? MemoryReflection,
    KiroConfigurationSelector? Autopilot, KiroConfigurationSelector? ContentCollection,
    KiroConfigurationSelector? OutputStyle, KiroConfigurationSelector? WorkflowLaunch);

public static class KiroConfigurationExtensions
{
    /// <summary>Inspect the latest session snapshot without waiting for a picker or sending a request.</summary>
    public static KiroConfiguration GetKiroConfiguration(this AcpSession session)
    {
        var options = session.ConfigOptions;
        return new(session.Id, Read(options, "mode"), Read(options, "thinking"), Read(options, "memoryReflection"),
            Read(options, "autopilot"), Read(options, "contentCollection"), Read(options, "outputStyle"),
            Read(options, "workflowLaunch"));
    }

    internal static KiroConfigurationSelector? Read(IReadOnlyList<SessionConfigOption> options, string id)
    {
        try
        {
            var select = KiroSelectors.Select(options, id);
            if (select == null) return null;
            var choices = KiroSelectors.Choices(select).ToArray();
            var values = new HashSet<string>(StringComparer.Ordinal);
            foreach (var choice in choices)
                if (string.IsNullOrWhiteSpace(choice.Value) || !values.Add(choice.Value)) return null;
            return values.Contains(select.CurrentValue) ? new(select.CurrentValue, Array.AsReadOnly(choices)) : null;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException) { return null; }
    }
}
