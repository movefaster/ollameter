namespace Ollameter.Core;

/// <summary>
/// The servers a computer can run models with. Frames carry these as plain strings, so a viewer that doesn't know
/// a newer server still reads the rest of the frame.
/// </summary>
public static class ModelServer
{
    public const string Ollama = "ollama";
    /// <summary>Macs only. This app shows it for a Mac being watched.</summary>
    public const string Omlx = "omlx";
    public const string Magnitude = "magnitude";

    /// <summary>The name for a server in a frame. Null is Ollama, since frames from before other servers don't say.</summary>
    public static string DisplayName(string? id) => id switch
    {
        null or Ollama => "Ollama",
        Omlx => "oMLX",
        Magnitude => "Magnitude",
        _ => id,
    };

    /// <summary>"Ollama isn't running", or "Ollama and Magnitude aren't running", to start a sentence.</summary>
    public static string NotRunning(IReadOnlyList<string>? ids)
    {
        var names = (ids is { Count: > 0 } ? ids : [Ollama]).Select(DisplayName).ToList();
        if (names.Count == 1) return $"{names[0]} isn't running";
        return $"{string.Join(", ", names.SkipLast(1))} and {names[^1]} aren't running";
    }
}

/// <summary>Picks the server whose numbers a computer shows when it runs more than one: the one doing the most, staying put on a tie.</summary>
public static class ServerFocus
{
    public readonly record struct Candidate(string Server, Phase Phase, bool HasModels)
    {
        internal int Weight => Phase switch
        {
            Phase.Generating => 5,
            Phase.Prefill => 4,
            Phase.Loading => 3,
            Phase.Idle => HasModels ? 2 : 1,
            _ => 0,
        };
    }

    public static string Choose(string current, IReadOnlyList<Candidate> candidates)
    {
        var best = current;
        var weight = -1;
        foreach (var candidate in candidates)
            if (candidate.Server == current) weight = candidate.Weight;
        foreach (var candidate in candidates)
        {
            if (candidate.Weight <= weight) continue;
            best = candidate.Server;
            weight = candidate.Weight;
        }
        return best;
    }
}
