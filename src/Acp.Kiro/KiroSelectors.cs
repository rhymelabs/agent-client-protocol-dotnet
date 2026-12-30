using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

internal static class KiroSelectors
{
    public static SessionConfigSelect? Select(IReadOnlyList<SessionConfigOption> options, string id)
    {
        SessionConfigSelect? match = null;
        foreach (var option in options)
        {
            if (option is SessionConfigBoolean toggle && toggle.Id == id)
                throw new InvalidDataException($"Kiro reported {id} as a toggle instead of a selector.");
            if (option is UnknownSessionConfigOption unknown && unknown.Extra?.GetValueOrDefault("id") is
                { ValueKind: JsonValueKind.String } name && name.GetString() == id)
                throw new InvalidDataException($"Kiro reported an unknown type for {id}.");
            if (option is not SessionConfigSelect select || select.Id != id) continue;
            if (match != null) throw new InvalidDataException($"Kiro supplied duplicate {id} selectors.");
            match = select;
        }
        return match;
    }

    public static IEnumerable<SessionConfigSelectOption> Choices(SessionConfigSelect select)
    {
        foreach (var item in select.Options)
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a select option.");
            if (item.TryGetProperty("group", out _))
            {
                var group = item.Deserialize(AcpJson.Default.SessionConfigSelectGroup)!;
                foreach (var choice in group.Options)
                    yield return choice ?? throw new InvalidDataException("Null select option.");
            }
            else yield return item.Deserialize(AcpJson.Default.SessionConfigSelectOption)!;
        }
    }
}
