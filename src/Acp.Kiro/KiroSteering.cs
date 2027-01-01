namespace Acp.Kiro;

// One reader per connection. Queueing may precede turn_start and clearing may follow turn_end.
// Keep only recent IDs and phases, never content or a transcript.
internal sealed class KiroSteering
{
    enum Phase { Queued, Injected }
    const int Window = 1024;
    readonly OrderedDictionary<(string Session, string Id), Phase> recent = [];

    Phase? Record(string session, string id, Phase phase)
    {
        var key = (session, id);
        Phase? previous = recent.Remove(key, out var value) ? value : null;
        recent.Add(key, phase);
        if (recent.Count > Window) recent.RemoveAt(0);
        return previous;
    }

    public void Queued(string session, string id) => Record(session, id, Phase.Queued);

    public bool Injected(string session, string? id) =>
        id != null && Record(session, id, Phase.Injected) == Phase.Queued;

    public KiroSteeringCleared Cleared(string session, IReadOnlyList<string> ids)
    {
        var queued = new List<string>();
        var injected = new List<string>();
        foreach (var id in ids)
            if (recent.Remove((session, id), out var phase))
                (phase == Phase.Queued ? queued : injected).Add(id);
        return new(session, ids)
        {
            MatchedQueuedMessageIds = queued.AsReadOnly(),
            MatchedInjectedMessageIds = injected.AsReadOnly()
        };
    }

    public void Forget(string? session)
    {
        if (session == null) recent.Clear();
        else
            for (int i = recent.Count - 1; i >= 0; i--)
                if (recent.GetAt(i).Key.Session == session) recent.RemoveAt(i);
    }
}
