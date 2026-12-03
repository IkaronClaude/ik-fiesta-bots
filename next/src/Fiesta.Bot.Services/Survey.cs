using System.Collections.Concurrent;
using System.Text.Json;

namespace Fiesta.Bot.Services;

/// <summary>What bots have seen on each map (a host-wide survey, persisted per map): mobs (id, level, where, when), NPCs,
/// gates and drops, the coverage cells a sweep has seen, and the sight radius measured from where entities leave view.
/// Observed spawn areas come from it and outrank the client's MobCoordinate where they disagree.</summary>
public sealed class SurveyStore
{
    /// <summary>One sighting.</summary>
    public sealed record Sight(int Id, int Level, double X, double Y, long UnixMs);

    /// <summary>One map's catalogue.</summary>
    public sealed class MapSurvey
    {
        /// <summary>Mobs by id: their sightings (capped per id).</summary>
        public Dictionary<int, List<Sight>> Mobs { get; set; } = new();
        /// <summary>NPCs by id: where they stand.</summary>
        public Dictionary<int, Sight> Npcs { get; set; } = new();
        /// <summary>Gates by "x,y": the destination map named.</summary>
        public Dictionary<string, string> Gates { get; set; } = new();
        /// <summary>Drops by item id: how many seen.</summary>
        public Dictionary<int, int> Drops { get; set; } = new();
        /// <summary>Drops by the mob that dropped them: mob id -> item id -> how many (the drop frame names its dropper).</summary>
        public Dictionary<int, Dictionary<int, int>> DropsBy { get; set; } = new();
        /// <summary>Deaths seen per mob id (the denominator of a drop rate).</summary>
        public Dictionary<int, int> Deaths { get; set; } = new();
        /// <summary>Spawns seen by mob id: where and when one appeared through its spawn in our view (capped per id).</summary>
        public Dictionary<int, List<Sight>> Spawns { get; set; } = new();
        /// <summary>Respawn gaps by mob id (ms): from a death of the type to the next spawn of the type near it.</summary>
        public Dictionary<int, List<long>> Respawns { get; set; } = new();
        /// <summary>Coverage cells seen ("cx,cy" in the plan's cell grid) and the cell size they were planned with.</summary>
        public HashSet<string> Seen { get; set; } = new();
        /// <summary>The cell size the coverage was planned with (world units).</summary>
        public double CellSize { get; set; }
        /// <summary>When the sweep completed (unix ms), 0 never.</summary>
        public long CompletedUnixMs { get; set; }
        /// <summary>When a bot last had each look cell ("cx,cy", <see cref="LookCell"/> grid) wholly in view (unix ms).</summary>
        public Dictionary<string, long> Looked { get; set; } = new();
        /// <summary>When a mob type was last in a look cell ("cx,cy:mob"), in view or appearing (unix ms).</summary>
        public Dictionary<string, long> Present { get; set; } = new();
        /// <summary>How long bots have watched each look cell in all (ms): looks closer together than <see cref="LookGapMs"/>
        /// add their gap, the time between visits does not. With only the last look kept, a cell watched empty for minutes
        /// could not be told from one glanced at once; with only the current watch counted, an area ruled out became
        /// 'not watched' again on the next visit and was picked again (L1Archer, EldGbl02 (4552,10475), 05:38 and 06:40).</summary>
        public Dictionary<string, long> WatchedMs { get; set; } = new();
        /// <summary>A look cell's <see cref="WatchedMs"/> when a mob type was last there ("cx,cy:mob").</summary>
        public Dictionary<string, long> WatchedAtPresent { get; set; } = new();
        // the same four keyed by numbers (built from the saved ones on first use, written alongside): the stale check runs
        // per sighting inside atlas.mobSpot, and string keys there took it to 15-38 ms a call (brains suspended, 00:17-00:21)
        internal Dictionary<long, long>? LookedN;
        internal Dictionary<(long, int), long>? PresentN;
        internal Dictionary<long, long>? WatchedMsN;
        internal Dictionary<(long, int), long>? WatchedAtPresentN;
    }

    /// <summary>The grid looks and presence are kept on (world units; bot behaviour: a few cells inside one sight radius).</summary>
    public const double LookCell = 500;
    /// <summary>A sighting no longer counts once its cell has been in view without the mob this many of its respawn times
    /// since the mob was last there (bot behaviour). Sightings never expired: 200 Iyzel Hungry Wolves seen on RouVal01
    /// before 20:42 drew four bots there again and again for three hours that found none (L1Mage four times 23:55-00:01).</summary>
    public const int StaleRespawns = 3;
    /// <summary>Looks at a cell further apart than this are separate watches (bot behaviour: several look periods).</summary>
    public const long LookGapMs = 30_000;
    private static string LookKey(double x, double y) => $"{(int)Math.Floor(x / LookCell)},{(int)Math.Floor(y / LookCell)}";
    private static long LookCellOf(double x, double y) => ((long)(int)Math.Floor(x / LookCell) << 32) | (uint)(int)Math.Floor(y / LookCell);
    // the numeric mirrors of a map's looks and presence (caller holds _lock)
    private static void Mirror(MapSurvey s)
    {
        if (s.LookedN is not null) return;
        s.LookedN = new(); s.PresentN = new(); s.WatchedMsN = new(); s.WatchedAtPresentN = new();
        foreach (var (k, v) in s.Looked)
            if (ParseCell(k, out var c)) s.LookedN[c] = v;
        foreach (var (k, v) in s.WatchedMs)
            if (ParseCell(k, out var c)) s.WatchedMsN[c] = v;
        foreach (var (k, v) in s.WatchedAtPresent)
        {
            var i = k.IndexOf(':');
            if (i > 0 && ParseCell(k[..i], out var c) && int.TryParse(k[(i + 1)..], out var m)) s.WatchedAtPresentN[(c, m)] = v;
        }
        foreach (var (k, v) in s.Present)
        {
            var i = k.IndexOf(':');
            if (i > 0 && ParseCell(k[..i], out var c) && int.TryParse(k[(i + 1)..], out var m)) s.PresentN[(c, m)] = v;
        }
    }
    private static bool ParseCell(string k, out long cell)
    {
        cell = 0; var i = k.IndexOf(',');
        if (i <= 0 || !int.TryParse(k[..i], out var cx) || !int.TryParse(k[(i + 1)..], out var cy)) return false;
        cell = ((long)cx << 32) | (uint)cy; return true;
    }
    // a mob's respawn time for the stale check, kept a minute (the median over every map's gaps is a sort of them all)
    private readonly ConcurrentDictionary<(string, int), (long At, long Ms)> _respawnCache = new();
    private const long RespawnCacheMs = 60_000;
    private long CachedRespawnMs(string map, int mobId)
    {
        var now = Environment.TickCount64;
        if (_respawnCache.TryGetValue((map, mobId), out var c) && now - c.At < RespawnCacheMs) return c.Ms;
        var ms = RespawnMs(map, mobId);
        _respawnCache[(map, mobId)] = (now, ms);
        return ms;
    }

    /// <summary>Sightings kept per mob id per map (bot behaviour: enough for a spawn area and its spread).</summary>
    public const int SightsPerMob = 200;

    private readonly string? _dir;
    private readonly ConcurrentDictionary<string, MapSurvey> _maps = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly double[] _leave = new double[512]; private int _leaveN;
    private double _appearMax;
    // deaths waiting for their respawn: (map, mob id, x, y) -> unix ms
    private readonly ConcurrentDictionary<(string, int, int, int), long> _deathAt = new();

    /// <summary>Create over a folder (null: in memory only).</summary>
    public SurveyStore(string? dir) { _dir = dir; if (dir is not null) Directory.CreateDirectory(dir); }

    /// <summary>A map's catalogue (loaded on first use).</summary>
    public MapSurvey Of(string map) => _maps.GetOrAdd(map, m =>
    {
        try
        {
            var f = _dir is null ? null : Path.Combine(_dir, m + ".json");
            if (f is not null && File.Exists(f)) return JsonSerializer.Deserialize<MapSurvey>(File.ReadAllText(f)) ?? new();
        }
        catch (JsonException) { }
        catch (IOException) { }
        return new();
    });

    /// <summary>Write a map's catalogue.</summary>
    public void Save(string map)
    {
        if (_dir is null) return;
        lock (_lock) File.WriteAllText(Path.Combine(_dir, map + ".json"), JsonSerializer.Serialize(Of(map)));
    }

    // ---- sight radius

    /// <summary>A live entity left view at this distance (a sample of the sight radius).</summary>
    public void Left(double dist) { lock (_lock) _leave[_leaveN++ % _leave.Length] = dist; }
    /// <summary>An entity came into view at this distance.</summary>
    public void Appeared(double dist) { lock (_lock) if (dist > _appearMax) _appearMax = dist; }

    /// <summary>The samples the sight radius needs before its percentile replaces the farthest appearance (bot behaviour:
    /// below this a percentile is noise).</summary>
    public const int MinSightSamples = 20;

    /// <summary>The sight radius: the 90th percentile of the distances live entities left view at; before enough of those,
    /// the farthest an entity has appeared at; -1 nothing seen yet.</summary>
    public double SightRadius()
    {
        lock (_lock)
        {
            var n = Math.Min(_leaveN, _leave.Length);
            if (n >= MinSightSamples) { var a = _leave[..n]; Array.Sort(a); return a[(int)(0.9 * (n - 1))]; }
            return _appearMax > 0 ? _appearMax : -1;
        }
    }

    // ---- the catalogue

    /// <summary>A look from (x, y): every look cell wholly within the sight radius was in view now, and each mob of
    /// <paramref name="present"/> (type, position) was there.</summary>
    public void Look(string map, double x, double y, long unixMs, ReadOnlySpan<(int Mob, double X, double Y)> present)
    {
        var r = SightRadius();
        if (r <= 0) return;
        var s = Of(map);
        var half = LookCell * Math.Sqrt(2) / 2;
        lock (_lock)
        {
            int x0 = (int)Math.Floor((x - r) / LookCell), x1 = (int)Math.Floor((x + r) / LookCell);
            int y0 = (int)Math.Floor((y - r) / LookCell), y1 = (int)Math.Floor((y + r) / LookCell);
            Mirror(s);
            for (var cx = x0; cx <= x1; cx++)
                for (var cy = y0; cy <= y1; cy++)
                {
                    double mx = (cx + 0.5) * LookCell, my = (cy + 0.5) * LookCell;
                    if (Math.Sqrt((mx - x) * (mx - x) + (my - y) * (my - y)) + half > r) continue;
                    var cell = ((long)cx << 32) | (uint)cy;
                    // looks close together add their gap to the cell's watched time; the time between visits does not
                    if (s.LookedN!.TryGetValue(cell, out var prev) && unixMs - prev <= LookGapMs && unixMs > prev)
                    {
                        var w = s.WatchedMsN!.GetValueOrDefault(cell) + (unixMs - prev);
                        s.WatchedMs[$"{cx},{cy}"] = w; s.WatchedMsN[cell] = w;
                    }
                    s.Looked[$"{cx},{cy}"] = unixMs;
                    s.LookedN![cell] = unixMs;
                }
            foreach (var (m, px, py) in present) SetPresent(s, m, px, py, unixMs);
        }
    }

    /// <summary>Has this sighting's cell been in view without its mob for <see cref="StaleRespawns"/> respawn times since
    /// the mob was last there? (never when the respawn time is unknown)</summary>
    private static bool Stale(MapSurvey s, Sight p, long respawnMs)
    {
        if (respawnMs <= 0) return false;
        Mirror(s);
        var c = LookCellOf(p.X, p.Y);
        if (!s.LookedN!.TryGetValue(c, out var looked)) return false;
        var there = s.PresentN!.TryGetValue((c, p.Id), out var pr) ? Math.Max(pr, p.UnixMs) : p.UnixMs;
        return looked - there > StaleRespawns * respawnMs;
    }
    /// <summary>Has an area (a client spawn area, a hunt zone) been watched without the mob long enough to say it holds none
    /// now? Every look cell of the area that bots watched has been watched <see cref="StaleRespawns"/> of the mob's respawn
    /// times in all (over any number of visits) since the mob was last there, and the area's centre cell was among them;
    /// false while the respawn time is unknown.
    /// The client's spawn data names areas a type never fields: L1Archer stood 13 min at EldGbl02 (4552,10475) for a
    /// MarloneArcher no bot ever saw on that map, NextA at WindyCave (13240,5853) 864 u from where the Procks stood
    /// (05:01-05:32) - picked again and again, nothing there to fight.</summary>
    public bool WatchedEmpty(string map, int mobId, double x, double y, double r)
    {
        var respawn = CachedRespawnMs(map, mobId);
        if (respawn <= 0) return false;
        var s = Of(map);
        var half = LookCell * Math.Sqrt(2) / 2;
        lock (_lock)
        {
            Mirror(s);
            if (!s.LookedN!.ContainsKey(LookCellOf(x, y))) return false;
            int x0 = (int)Math.Floor((x - r) / LookCell), x1 = (int)Math.Floor((x + r) / LookCell);
            int y0 = (int)Math.Floor((y - r) / LookCell), y1 = (int)Math.Floor((y + r) / LookCell);
            for (var cx = x0; cx <= x1; cx++)
                for (var cy = y0; cy <= y1; cy++)
                {
                    double mx = (cx + 0.5) * LookCell, my = (cy + 0.5) * LookCell;
                    if (Math.Sqrt((mx - x) * (mx - x) + (my - y) * (my - y)) > r + half) continue;
                    var c = ((long)cx << 32) | (uint)cy;
                    if (!s.LookedN.ContainsKey(c)) continue;   // never watched: no word on it
                    var watched = s.WatchedMsN!.GetValueOrDefault(c);
                    var atPresent = s.WatchedAtPresentN!.TryGetValue((c, mobId), out var a) ? a : 0;
                    if (watched - atPresent < StaleRespawns * respawn) return false;
                }
            return true;
        }
    }

    /// <summary>Has any bot ever seen this mob type on the map (a sighting or a spawn kept)?</summary>
    public bool EverSeen(string map, int mobId)
    {
        var s = Of(map);
        lock (_lock)
            return (s.Mobs.TryGetValue(mobId, out var a) && a.Count > 0) || (s.Spawns.TryGetValue(mobId, out var b) && b.Count > 0);
    }

    /// <summary>Has the map been swept end to end?</summary>
    public bool Swept(string map) => Of(map).CompletedUnixMs > 0;

    private static void SetPresent(MapSurvey s, int mobId, double x, double y, long unixMs)
    {
        Mirror(s);
        var c = LookCellOf(x, y);
        var w = s.WatchedMsN!.GetValueOrDefault(c);   // the empty watch since it was here starts from now
        s.WatchedAtPresent[LookKey(x, y) + ":" + mobId] = w; s.WatchedAtPresentN![(c, mobId)] = w;
        s.Present[LookKey(x, y) + ":" + mobId] = unixMs;   // (written off the tick: a look every 5 s, a sighting)
        s.PresentN![(c, mobId)] = unixMs;
    }

    /// <summary>A mob seen; <paramref name="spawned"/>: it appeared through its spawn (not coming into view).</summary>
    /// <summary>The mob types any bot has sighted within <paramref name="r"/> of (x, y) on the map (the sightings kept),
    /// added to <paramref name="into"/> once each.</summary>
    public void TypesSeenNear(string map, double x, double y, double r, List<int> into)
    {
        var s = Of(map); var r2 = r * r;
        lock (_lock)
            foreach (var (id, list) in s.Mobs)
                foreach (var o in list)
                    if ((o.X - x) * (o.X - x) + (o.Y - y) * (o.Y - y) <= r2) { into.Add(id); break; }
    }

    public void SawMob(string map, int mobId, int level, double x, double y, long unixMs, bool spawned = false)
    {
        var s = Of(map);
        lock (_lock)
        {
            SetPresent(s, mobId, x, y, unixMs);
            if (!s.Mobs.TryGetValue(mobId, out var l)) s.Mobs[mobId] = l = new();
            l.Add(new Sight(mobId, level, x, y, unixMs));
            if (l.Count > SightsPerMob) l.RemoveAt(0);
            if (!spawned) return;
            if (!s.Spawns.TryGetValue(mobId, out var sp)) s.Spawns[mobId] = sp = new();
            sp.Add(new Sight(mobId, level, x, y, unixMs));
            if (sp.Count > SightsPerMob) sp.RemoveAt(0);
            // a respawn gap: from the latest death of the type within a sight radius of the spawn (spawns scatter over
            // their area; a death that far away is another spawn's)
            var r0 = SightRadius(); var near = r0 > 0 ? r0 : DefaultRespawnNear;
            (int, int, int, int) bestKey = default; long died = -1; var found = false;
            foreach (var kv in _deathAt)
            {
                var (m, id, dx, dy) = kv.Key;
                if (id != mobId || !string.Equals(m, map, StringComparison.OrdinalIgnoreCase)) continue;
                if (Math.Sqrt((dx - x) * (dx - x) + (dy - y) * (dy - y)) > near || kv.Value >= unixMs || kv.Value <= died) continue;
                bestKey = (0, id, dx, dy); died = kv.Value; found = true;
            }
            if (!found) return;
            _deathAt.TryRemove((map, mobId, bestKey.Item3, bestKey.Item4), out _);
            if (!s.Respawns.TryGetValue(mobId, out var r)) s.Respawns[mobId] = r = new();
            r.Add(unixMs - died); if (r.Count > 50) r.RemoveAt(0);
        }
    }

    /// <summary>How near a death a spawn must be to close its respawn gap before the sight radius is measured (bot
    /// behaviour: about a screen).</summary>
    public const double DefaultRespawnNear = 1000;

    /// <summary>A mob died here (for respawn gaps and drop rates).</summary>
    public void MobDied(string map, int mobId, double x, double y, long unixMs)
    {
        _deathAt[(map, mobId, (int)x, (int)y)] = unixMs;
        var s = Of(map);
        lock (_lock) s.Deaths[mobId] = s.Deaths.GetValueOrDefault(mobId) + 1;
    }

    private int Cell(double v) { var r = SightRadius(); return (int)Math.Floor(v / (r > 0 ? r : 1000)); }

    /// <summary>An NPC seen.</summary>
    public void SawNpc(string map, int npcId, double x, double y, long unixMs) { var s = Of(map); lock (_lock) s.Npcs[npcId] = new Sight(npcId, 0, x, y, unixMs); }
    /// <summary>A gate seen.</summary>
    public void SawGate(string map, double x, double y, string dest) { var s = Of(map); lock (_lock) s.Gates[$"{x:0},{y:0}"] = dest; }
    /// <summary>A drop seen; <paramref name="byMob"/>: the mob id that dropped it (-1 unknown).</summary>
    public void SawDrop(string map, int itemId, int byMob = -1)
    {
        var s = Of(map);
        lock (_lock)
        {
            s.Drops[itemId] = s.Drops.GetValueOrDefault(itemId) + 1;
            if (byMob < 0) return;
            if (!s.DropsBy.TryGetValue(byMob, out var d)) s.DropsBy[byMob] = d = new();
            d[itemId] = d.GetValueOrDefault(itemId) + 1;
        }
    }

    /// <summary>The mobs seen dropping an item on any surveyed map: (map, mob id, drops, deaths seen).</summary>
    public IEnumerable<(string Map, int MobId, int Drops, int Deaths)> DroppersOf(int itemId)
    {
        foreach (var (map, s) in _maps)
        {
            List<(string, int, int, int)> found;
            lock (_lock) found = s.DropsBy.Where(kv => kv.Value.ContainsKey(itemId)).Select(kv => (map, kv.Key, kv.Value[itemId], s.Deaths.GetValueOrDefault(kv.Key))).ToList();
            foreach (var f in found) yield return f;
        }
    }

    /// <summary>A mob's observed spawn area on a map: the densest cluster of its sightings (cells of the sight radius),
    /// its centroid and the spread around it; null when never seen. <paramref name="keep"/>: only sightings at points it
    /// accepts (the walkable ground we can reach: a tower's floors are seen from outside but not walked to).</summary>
    public (double X, double Y, double R, int N)? ObservedArea(string map, int mobId, Func<double, double, bool>? keep = null)
    {
        var s = Of(map);
        List<Sight>? sp = null, seen = null;
        lock (_lock)
        {
            if (s.Spawns.TryGetValue(mobId, out var a) && a.Count > 0) sp = a.ToList();
            if (s.Mobs.TryGetValue(mobId, out var x) && x.Count > 0) seen = x.ToList();
        }
        // nothing seen of it on this map: no area, and no respawn time to look up (atlas.mobSpot asks every swept map for
        // each mob, ~30 mobs a plan pass: the lookup's miss sorted every map's respawn gaps, per map and mob - up to 39 ms a
        // call, NextA's quest layer over budget three times in a row and halted, 20:00)
        if (sp is null && seen is null) return null;
        // only sightings on ground we can walk to, and not where bots have since looked and found the mob gone
        var respawn = CachedRespawnMs(map, mobId);
        bool Keep(Sight p) => (keep is null || keep(p.X, p.Y)) && !Stale(s, p, respawn);
        lock (_lock)
        {
            sp = sp?.Where(Keep).ToList(); if (sp is { Count: 0 }) sp = null;
            seen = seen?.Where(Keep).ToList(); if (seen is { Count: 0 }) seen = null;
        }
        // its spawn points (where it appears, not where it wandered or chased us to) when they cluster - two or more in one
        // cell; one respawn seen is a point, not an area: EchoCave's Ec_PhinoFlie had 2 respawns in 2 cells and 200
        // sightings, and the hunt went to the single respawn 'r 1' and found nothing, 8 times (L1Archer 11:11-11:24,
        // L1Mage 12:09-12:21) - else the sightings
        // a lone respawn stands only when the sightings agree (their densest cell is its cell)
        var best = Densest(sp);
        if ((best is null || best.Count < 2) && Densest(seen) is { } d
            && (best is null || (Cell(d[0].X), Cell(d[0].Y)) != (Cell(best[0].X), Cell(best[0].Y)))) best = d;
        if (best is null) return null;
        double cx = best.Average(p => p.X), cy = best.Average(p => p.Y);
        var r = best.Max(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)));
        // never below half a cell: the clustering resolution (one sight radius), what a hunt there can see and walk
        var sr = SightRadius();
        return (cx, cy, Math.Max(r, (sr > 0 ? sr : 1000) / 2), best.Count);
    }

    /// <summary>Every spot a mob has been seen on a map: its spawns and sightings grouped by cell (one sight radius), each
    /// cell's centroid and how many were seen there, the most seen first; empty when never seen. A hunt walks these, not
    /// random points (operator: from spot to spot, closest first).</summary>
    public List<(double X, double Y, int N)> Spots(string map, int mobId, Func<double, double, bool>? keep = null)
    {
        var s = Of(map);
        var all = new List<Sight>();
        lock (_lock)
        {
            if (s.Spawns.TryGetValue(mobId, out var a)) all.AddRange(a);
            if (s.Mobs.TryGetValue(mobId, out var x)) all.AddRange(x);
        }
        var respawn = CachedRespawnMs(map, mobId);
        lock (_lock) all = all.Where(p => (keep is null || keep(p.X, p.Y)) && !Stale(s, p, respawn)).ToList();
        return all.GroupBy(p => (Cell(p.X), Cell(p.Y)))
            .Select(g => (g.Average(p => p.X), g.Average(p => p.Y), g.Count()))
            .OrderByDescending(t => t.Item3).ToList();
    }

    /// <summary>How long a mob takes to respawn (ms), measured (a death of the type to its next spawn nearby): the median
    /// over its gaps on this map, else on any map, else over every mob's gaps (types respawn alike more often than not);
    /// -1 when nothing was measured. A hunt spot just visited is not worth a visit again before this.</summary>
    public long RespawnMs(string map, int mobId)
    {
        static long Median(List<long> l) { l.Sort(); return l[l.Count / 2]; }
        lock (_lock)
        {
            if (Of(map).Respawns.TryGetValue(mobId, out var own) && own.Count > 0) return Median(own.ToList());
        }
        // the type's gaps on every map, else every type's: the same for each map, so kept once per type (and once for all)
        // for the cache window rather than gathered and sorted again for each map that asks
        var now = Environment.TickCount64;
        if (_typeRespawn.TryGetValue(mobId, out var t) && now - t.At < RespawnCacheMs) return t.Ms;
        long ms;
        lock (_lock)
        {
            var any = _maps.Values.SelectMany(m => m.Respawns.TryGetValue(mobId, out var g) ? g : (IEnumerable<long>)[]).ToList();
            if (any.Count > 0) ms = Median(any);
            else if (now - _allRespawn.At < RespawnCacheMs) ms = _allRespawn.Ms;
            else
            {
                var all = _maps.Values.SelectMany(m => m.Respawns.Values.SelectMany(g => g)).ToList();
                ms = all.Count > 0 ? Median(all) : -1;
                _allRespawn = (now, ms);
            }
        }
        _typeRespawn[mobId] = (now, ms);
        return ms;
    }
    private readonly ConcurrentDictionary<int, (long At, long Ms)> _typeRespawn = new();
    private (long At, long Ms) _allRespawn = (long.MinValue / 2, -1);

    private List<Sight>? Densest(List<Sight>? l) =>
        l is null || l.Count == 0 ? null : l.GroupBy(p => (Cell(p.X), Cell(p.Y))).OrderByDescending(g => g.Count()).First().ToList();

    /// <summary>Write every map's catalogue (what bots saw passing through counts as much as a sweep).</summary>
    public void SaveAll() { foreach (var m in _maps.Keys) { try { Save(m); } catch (IOException) { } } }

    /// <summary>Maps with a catalogue.</summary>
    public IEnumerable<string> Maps => _maps.Keys;

    /// <summary>Load every saved map catalogue and build its look mirrors (call off the tick at host start): loaded on first
    /// use inside a brain tick, they took atlas.mobSpot to 15-33 ms a call for the first plan after each restart (NextA,
    /// eight budget overruns in 3 s, 02:34:38-41).</summary>
    public void Preload()
    {
        if (_dir is null || !Directory.Exists(_dir)) return;
        foreach (var f in Directory.EnumerateFiles(_dir, "*.json"))
        {
            var map = Path.GetFileNameWithoutExtension(f);
            var s = Of(map);
            int[] mobs;
            lock (_lock) { Mirror(s); mobs = s.Mobs.Keys.ToArray(); }
            foreach (var m in mobs) CachedRespawnMs(map, m);
        }
    }
}

/// <summary>A coverage sweep of a map's walkable area: cells of side sight x sqrt 2 (a cell is wholly seen from its
/// centre), only cells with a walkable tile in the region we stand in, visited nearest-first; a cell counts as seen
/// once we have been within the sight radius of its walkable point, so what a walk passes on its way is not walked again.</summary>
public static class SurveyRoute
{
    /// <summary>The walkable point of every cell of a map's grid that lies in the same connected region as (x, y).</summary>
    public static List<(int Cx, int Cy, double X, double Y)> Cells(BlockLayer layer, NavMesh mesh, double cell, double x, double y)
    {
        var list = new List<(int, int, double, double)>();
        var (sx, sy) = BlockLayer.ToTile(x, y);
        var region = mesh.RegionAt(sx, sy);
        var comp = region >= 0 ? mesh.Component[region] : -1;
        var w = layer.Width * BlockLayer.WorldPerTile; var h = layer.Height * BlockLayer.WorldPerTile;
        for (var cy = 0; cy * cell < h; cy++)
            for (var cx = 0; cx * cell < w; cx++)
            {
                // the walkable tile nearest the cell's centre, in our region
                double bx = -1, by = -1, bd = double.MaxValue;
                var step = BlockLayer.WorldPerTile * 4;
                for (var py = cy * cell; py < (cy + 1) * cell && py < h; py += step)
                    for (var px = cx * cell; px < (cx + 1) * cell && px < w; px += step)
                    {
                        var (tx, ty) = BlockLayer.ToTile(px, py);
                        if (layer.Blocked(tx, ty)) continue;
                        var rg = mesh.RegionAt(tx, ty);
                        if (rg < 0 || (comp >= 0 && mesh.Component[rg] != comp)) continue;
                        var d = Math.Abs(px - (cx + 0.5) * cell) + Math.Abs(py - (cy + 0.5) * cell);
                        if (d < bd) { bd = d; bx = px; by = py; }
                    }
                if (bx >= 0) list.Add((cx, cy, bx, by));
            }
        return list;
    }
}
