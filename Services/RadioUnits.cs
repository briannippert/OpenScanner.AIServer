using System.Text.RegularExpressions;
using OpenScanner.AIServer.Api;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// The field-unit radios heard in each call of a /v2/transmission request. On a trunked or
/// repeated channel <c>sourceId</c> is usually the dispatch console that keyed last; the unit
/// itself is in <c>speakerChain</c> ("864262 → 1") or the client's <c>speakers</c> list. A radio
/// both calls share is strong evidence that one continues the other.
/// </summary>
public sealed class RadioUnits
{
    private static readonly Regex ConsoleAlias = new(
        @"\b(dispatch(er)?|console|fire\s*alarm|communications|comm\s*center|ecc|repeater)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The current call is index -1; history calls use their own index.
    private readonly Dictionary<int, HashSet<long>> units = [];
    private readonly Dictionary<int, HashSet<long>> confirmed = [];
    private readonly Dictionary<long, string> aliases = [];

    public IReadOnlySet<long> Current => units[-1];
    public IReadOnlySet<long> Of(int historyIndex) => units[historyIndex];

    public RadioUnits(TransmissionCall current, IReadOnlyList<HistoryCall> history)
    {
        var heard = new Dictionary<int, List<long>>();
        var flagged = new Dictionary<long, bool>();
        void Read(int index, string? chain, long? sourceId, string? sourceAlias, IReadOnlyList<Speaker>? speakers)
        {
            var ids = new List<long>();
            foreach (var s in speakers ?? [])
            {
                if (s?.Id is not { } id) continue;
                ids.Add(id);
                if (LocationDefaults.Normalize(s.Alias) is { } alias) aliases.TryAdd(id, alias);
                if (s.Console is { } console) flagged[id] = console;
            }
            if (speakers is not { Count: > 0 }) ids.AddRange(ParseChain(chain));
            if (sourceId is { } source)
            {
                ids.Add(source);
                if (LocationDefaults.Normalize(sourceAlias) is { } alias) aliases.TryAdd(source, alias);
            }
            heard[index] = ids;
        }
        Read(-1, current.SpeakerChain, current.SourceId, current.SourceAlias, current.Speakers);
        for (var i = 0; i < history.Count; i++)
            Read(i, history[i].SpeakerChain, history[i].SourceId, history[i].SourceAlias, history[i].Speakers);

        Ids = heard.Values.SelectMany(ids => ids).ToHashSet();

        // A console answers everyone: it is heard alongside several different radios, or in most
        // calls alongside more than one.
        var calls = heard.Count;
        var partners = new Dictionary<long, HashSet<long>>();
        var count = new Dictionary<long, int>();
        foreach (var ids in heard.Values)
        foreach (var id in ids.Distinct())
        {
            count[id] = count.GetValueOrDefault(id) + 1;
            if (!partners.TryGetValue(id, out var set)) partners[id] = set = [];
            set.UnionWith(ids.Where(other => other != id));
        }
        bool IsConsole(long id) => flagged.TryGetValue(id, out var console)
            ? console
            : aliases.TryGetValue(id, out var alias) && ConsoleAlias.IsMatch(alias) ||
              partners[id].Count >= 3 || calls >= 3 && count[id] * 2 > calls && partners[id].Count >= 2;
        // A few calls cannot always tell a quiet console from a unit, so linking on a radio alone
        // needs it confirmed: flagged or named as a unit by the client, or heard in at most a
        // third of a busy enough history.
        bool IsConfirmed(long id) => flagged.TryGetValue(id, out var console) ? !console
            : aliases.TryGetValue(id, out var alias) ? !ConsoleAlias.IsMatch(alias)
            : calls >= 4 && count[id] * 3 <= calls && !IsConsole(id);
        foreach (var (index, ids) in heard)
        {
            units[index] = ids.Where(id => !IsConsole(id)).ToHashSet();
            confirmed[index] = ids.Where(IsConfirmed).ToHashSet();
        }
    }

    /// <summary>Radio IDs in a speaker chain such as "864256 → 2 → 864256", in order.</summary>
    public static IEnumerable<long> ParseChain(string? chain) => string.IsNullOrWhiteSpace(chain) ? [] :
        Regex.Split(chain, @"\s*(?:→|->|>|,)\s*")
            .Select(p => long.TryParse(p.Trim(), out var id) ? (long?)id : null)
            .OfType<long>();

    /// <summary>Every radio ID in the request, consoles included.</summary>
    public IReadOnlySet<long> Ids { get; }

    /// <summary>The radio's name, or null when the client sent none.</summary>
    public string? Alias(long id) => aliases.GetValueOrDefault(id);

    /// <summary>Whether a confirmed field radio of the current call was heard in that history call.</summary>
    public bool Shared(int historyIndex) => confirmed[-1].Overlaps(confirmed[historyIndex]);

    /// <summary>Both calls have field radios and none of them is the same.</summary>
    public bool Disjoint(int historyIndex) =>
        Current.Count > 0 && units[historyIndex].Count > 0 && !Current.Overlaps(units[historyIndex]);
}
