namespace Fiesta.Bot.Services;

/// <summary>One bot's request to the others on the host (e.g. money for soul stones): what, how much, where it waits,
/// and which bot took it on ("" nobody yet).</summary>
public sealed record TeamAsk(string Name, string Kind, long Amount, string Map, double X, double Y, long At, string Claimer);

/// <summary>Where one bot is at work (a grind or hunt zone: map, centre, radius, mob type) and when it said so last.</summary>
public sealed record TeamWork(string Name, string Map, double X, double Y, double R, int Mob, long At);

/// <summary>A host-wide board where bots ask each other for help (the teamwork behind trades). One ask per character;
/// any tick thread reads and writes it (lock-free reads of immutable records, compare-and-swap claims). Asks expire.</summary>
public sealed class TeamBoard
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TeamAsk> _asks = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TeamWork> _work = new(StringComparer.Ordinal);

    /// <summary>How long a work spot stands without being said again (ms; bot behaviour: past a work round).</summary>
    public long WorkTtlMs { get; init; } = 5 * 60_000;

    /// <summary>Say (or refresh) where a character works. Two bots on one spawn split its mobs: L1Joker and L1Mage ground
    /// the same EldCem01 CemWolf spot, both logged one kill in the same millisecond, and the slower killer gained ~0.1 %
    /// in 5 min (13:22).</summary>
    public void WorkAt(string name, string map, double x, double y, double r, int mob, long now) =>
        _work[name] = new TeamWork(name, map, x, y, r, mob, now);

    // what each character measured against a mob type at its level (kills, deaths), per type: the team's evidence on it
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentDictionary<string, (int Level, int Kills, int Deaths, long LastDeathAt, double ExpRate)>> _fights = new();

    // the mob types that have stunned, rooted or feared one of us (a property of the type: its skill), with who saw it
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _disablers = new();
    /// <summary>Say that a mob type has disabled this character (stunned, rooted, feared).</summary>
    public void Disables(string name, int mob) { if (mob >= 0) _disablers[mob] = name; }
    /// <summary>Has a mob type disabled any of us? One bot's lesson is every bot's: L1Cleric rode past a Nox in EldPriDn01 -
    /// rooted 6 s among 14 chasers, dead (22:38:31-34) - a type that had rooted L1Archer twice that day (06:04, 20:45).</summary>
    public bool IsDisabler(int mob) => mob >= 0 && _disablers.ContainsKey(mob);
    /// <summary>Say (or refresh) what a character measured against a mob type at a level: its kills and deaths there, when
    /// the last death to the type was (unix ms, 0 unknown), and the exp a second of fighting it paid (0 unknown).</summary>
    public void Fought(string name, int mob, int level, int kills, int deaths, long lastDeathAt = 0, double expRate = 0) =>
        _fights.GetOrAdd(mob, _ => new(StringComparer.Ordinal))[name] = (level, kills, deaths, lastDeathAt, expRate);

    /// <summary>The other characters' kills and deaths against a mob type, each counted where its level lies within
    /// <paramref name="span"/> of <paramref name="level"/>; each one's deaths fade with <paramref name="halfLifeMs"/> since
    /// its last death to the type (0: whole), as our own do. Counted whole, L1Sentinel's ElfDn01 deaths priced the type at
    /// -280k exp a kill for NextA, which had never fought it, all afternoon (16:00-17:56).</summary>
    public (int Kills, double Deaths) TeamFights(string me, int mob, int level, int span, long unixNow = 0, double halfLifeMs = 0)
    {
        int k = 0; double d = 0;
        if (!_fights.TryGetValue(mob, out var by)) return (0, 0);
        foreach (var kv in by)
        {
            if (kv.Key == me || Math.Abs(kv.Value.Level - level) > span) continue;
            var at = kv.Value.LastDeathAt;
            var fade = at <= 0 || halfLifeMs <= 0 || unixNow <= at ? 1 : Math.Pow(0.5, (unixNow - at) / halfLifeMs);
            k += kv.Value.Kills; d += kv.Value.Deaths * fade;
        }
        return (k, d);
    }

    /// <summary>The mob types other characters have kills on at a level within <paramref name="span"/> of ours, the best
    /// paying first (the best exp a second of fighting a teammate measured; then the most killed), into
    /// <paramref name="into"/>; returns how many. What the team works is worth pricing for us: NextA (lv 64) never priced the
    /// Lips L1Archer (lv 65) ground at ~84 exp/s on EldFor01 - too far off for its band's four densest spots - and ground
    /// lv-60 mobs at ~41 exp/s (17:20-18:07). Ranked by kills, the four the plan prices were the types most farmed, not the
    /// best paid (18:21).</summary>
    public int TeamTypes(string me, int level, int span, Span<int> into)
    {
        var found = new List<(int Mob, double Rate, int Kills)>();
        foreach (var (mob, by) in _fights)
        {
            var k = 0; double rate = 0;
            foreach (var kv in by)
                if (kv.Key != me && kv.Value.Kills > 0 && Math.Abs(kv.Value.Level - level) <= span)
                { k += kv.Value.Kills; rate = Math.Max(rate, kv.Value.ExpRate); }
            if (k > 0) found.Add((mob, rate, k));
        }
        found.Sort((a, b) => a.Rate != b.Rate ? b.Rate.CompareTo(a.Rate) : b.Kills.CompareTo(a.Kills));
        var n = 0;
        foreach (var (mob, _, _) in found) { if (n >= into.Length) break; into[n++] = mob; }
        return n;
    }

    /// <summary>A character's work is over.</summary>
    public void WorkDone(string name) => _work.TryRemove(name, out _);

    /// <summary>Other characters at work on <paramref name="map"/> whose zone reaches the circle (x, y, r).</summary>
    public int WorkersNear(string me, string map, double x, double y, double r, long now)
    {
        var n = 0;
        foreach (var w in _work.Values)
        {
            if (w.Name == me || w.Map != map || now - w.At > WorkTtlMs) continue;
            var dx = w.X - x; var dy = w.Y - y; var reach = w.R + Math.Max(0, r);
            if (dx * dx + dy * dy <= reach * reach) n++;
        }
        return n;
    }

    /// <summary>How long an ask lives without being posted again (ms).</summary>
    public long TtlMs { get; init; } = 15 * 60_000;

    /// <summary>Post (or refresh) the ask of a character; a refresh keeps its claimer.</summary>
    public void Ask(string name, string kind, long amount, string map, double x, double y, long now) =>
        _asks.AddOrUpdate(name, _ => new TeamAsk(name, kind, amount, map, x, y, now, ""),
            (_, old) => new TeamAsk(name, kind, amount, map, x, y, now, old.Kind == kind ? old.Claimer : ""));

    /// <summary>Withdraw a character's ask.</summary>
    public void Withdraw(string name) => _asks.TryRemove(name, out _);

    /// <summary>The live ask of a character, null none.</summary>
    public TeamAsk? Get(string name, long now) => _asks.TryGetValue(name, out var a) && now - a.At <= TtlMs ? a : null;

    /// <summary>The oldest live, unclaimed ask of a kind by another character whose amount is at most
    /// <paramref name="maxAmount"/>, or the one <paramref name="me"/> already claimed; null none.</summary>
    public TeamAsk? Next(string me, string kind, long maxAmount, long now)
    {
        TeamAsk? best = null;
        foreach (var a in _asks.Values)
        {
            if (a.Name == me || a.Kind != kind || now - a.At > TtlMs) continue;
            if (a.Claimer == me) return a;
            if (a.Claimer.Length == 0 && a.Amount <= maxAmount && (best is null || a.At < best.At)) best = a;
        }
        return best;
    }

    /// <summary>Take on an ask (true when it was unclaimed or already ours).</summary>
    public bool Claim(string asker, string me)
    {
        while (_asks.TryGetValue(asker, out var a))
        {
            if (a.Claimer == me) return true;
            if (a.Claimer.Length > 0) return false;
            if (_asks.TryUpdate(asker, a with { Claimer = me }, a)) return true;
        }
        return false;
    }

    /// <summary>Give an ask back (only its claimer can).</summary>
    public void Release(string asker, string me)
    {
        while (_asks.TryGetValue(asker, out var a) && a.Claimer == me)
            if (_asks.TryUpdate(asker, a with { Claimer = "" }, a)) return;
    }

    /// <summary>Every ask (for the host API).</summary>
    public IReadOnlyCollection<TeamAsk> All => _asks.Values.ToList();
}
