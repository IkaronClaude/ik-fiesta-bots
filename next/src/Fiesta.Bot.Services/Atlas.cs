namespace Fiesta.Bot.Services;

/// <summary>A place on a map.</summary>
public readonly record struct MapSpot(int MapId, double X, double Y);

/// <summary>A mob spawn region (MobCoordinate): centre and half extents.</summary>
public readonly record struct SpawnArea(int MobId, int MapId, double X, double Y, double HalfW, double HalfH)
{
    /// <summary>How far from the centre its mobs spawn: the longer half-side (a circle's radius). A work zone sized by the
    /// shorter one covered a strip's middle only - GoldCave's Wd_Pinky area is 212 x 1027 u, its zone was r 150, and NextA
    /// read every fight 300-500 u up the strip as 'far from the zone' and rode back to its empty centre (10:11-10:12).</summary>
    public double Extent => Math.Max(HalfW, HalfH);
}

/// <summary>One map change of a route: leave <see cref="From"/> through the gate at (X, Y) into <see cref="To"/>, or - when
/// <see cref="Portal"/> is not -1 - through the town portal standing at (X, Y), asking it for that portal index.</summary>
public readonly record struct RouteHop(int From, double X, double Y, int To, int Portal = -1);

/// <summary>A town portal destination (client TownPortal): its index, the level it needs, and where it lands (the
/// portal there stands beside that spot).</summary>
public readonly record struct TownPortalSpot(int Index, int MinLevel, int MapId, double X, double Y);

/// <summary>A spot where a bot died or a fight took most of its HP: the strongest attacker's level, how many were on it,
/// the HP lost as a share of its max (a death counts as at least 1), and the bot's level and max HP then - so the spot's
/// danger can be judged again for a stronger bot (<see cref="WorldAtlas.MarkHazard"/>). Shared by every bot.</summary>
/// <summary>A spot that took most of our HP or killed us. <see cref="Mobs"/>: the mob types that were on us (null in marks
/// kept before they were recorded) - the spot's price asks whether any of them beats us one on one.</summary>
public readonly record struct DangerMark(int MapId, double X, double Y, int MobLevel, int Attackers, double HpLost, bool Died, int OurLevel, double OurMaxHp, long AtUnixMs, double OurSpeed = 0, int[]? Mobs = null);

/// <summary>A route between maps: the hops in order and the walking cost (world units, straight segments).
/// <see cref="Deaths"/>: what the danger marks its walks pass (within <see cref="WorldAtlas.MarkRadius"/>) weigh, each
/// once, as the caller weighs them (0 when not asked).</summary>
public sealed record WorldRoute(IReadOnlyList<RouteHop> Hops, double Cost, double Deaths = 0)
{
    /// <summary>Of <see cref="Deaths"/>: the danger marks' part, and the spawn areas' part per mob type (the route's
    /// explanation: which marks or which types price it).</summary>
    public double MarkDeaths { get; init; }
    public IReadOnlyDictionary<int, double>? AreaDeathsByMob { get; init; }
}

/// <summary>What the client itself knows about the world's layout, from its own tables: where NPCs stand and mobs
/// spawn (MobCoordinate), the gate exits of each map (MapWayPoint rows marked as gates) and the waypoint graph its
/// auto-path uses (MapLinkPoint; an edge between two maps is a gate). The client graph does not cover every map the
/// server runs (it links the new Roumen, not the old one), so gates seen in the world are learned into the same graph
/// (<see cref="LearnGate"/>). Thread-safe; shared by all bots.</summary>
public sealed class WorldAtlas
{
    /// <summary>An atlas with nothing in it (no client tables).</summary>
    public static readonly WorldAtlas Empty = new();

    private readonly Dictionary<int, List<MapSpot>> _npc = new();
    private readonly Dictionary<int, List<SpawnArea>> _spawn = new();
    private readonly Dictionary<int, List<SpawnArea>> _spawnByMap = new();
    private readonly List<(int Map, double X, double Y)> _nodes = new();
    private readonly List<List<(int To, double Cost, bool Gate)>> _adj = new();
    private readonly Dictionary<int, List<int>> _nodesByMap = new();
    private readonly Dictionary<int, List<(double X, double Y)>> _gatePoints = new();
    private readonly Dictionary<int, (double X, double Y)> _regen = new();
    // town portal links: (from node, to node) -> the destination's portal index and level
    private readonly Dictionary<(int, int), (int Index, int MinLevel)> _portalLinks = new();
    private readonly List<TownPortalSpot> _portals = new();
    /// <summary>The town portal destinations (client TownPortal): every portal reaches every other one whose level we have.</summary>
    public IReadOnlyList<TownPortalSpot> Portals => _portals;
    /// <summary>What a portal use costs in the route search, in world units of walking (bot behaviour: the click and the
    /// map load take about as long as this walk).</summary>
    public const double PortalUseCost = 800;
    /// <summary>The level route searches without a level assume: only portals open to everyone are used.</summary>
    public const int AnyLevel = 1;
    /// <summary>How far from a portal spot its portal stands (bot behaviour: the spot is where travellers land, the portal
    /// stands beside it).</summary>
    public const double PortalNear = 200;
    /// <summary>The NPC type that is the town portal: the one standing beside the most portal spots (no table names it;
    /// -1 when no type stands beside two). Only it is clicked for a portal hop - any other NPC there is not a portal.</summary>
    public int PortalNpc { get; private set; } = -1;
    private readonly HashSet<int> _portalMissing = new();
    /// <summary>A map where the client data puts a portal and none stands (the client's tables and the server's differ):
    /// its portal links are dropped for this host's life. True when new.</summary>
    public bool PortalMissing(int mapId)
    {
        lock (_gate)
        {
            if (!_portalMissing.Add(mapId)) return false;
            var drop = new List<(int, int)>();
            foreach (var k in _portalLinks.Keys) if (_nodes[k.Item1].Map == mapId || _nodes[k.Item2].Map == mapId) drop.Add(k);
            foreach (var (u, v) in drop)
            {
                _portalLinks.Remove((u, v));
                _adj[u].RemoveAll(e => e.To == v && e.Gate);
            }
            _mapCost.Clear(); _mapCostsDone.Clear(); _walkLevel = null;
            return true;
        }
    }
    /// <summary>A map's regen point (MapInfo RegenX / RegenY), null unknown.</summary>
    public (double X, double Y)? Regen(int mapId) => _regen.TryGetValue(mapId, out var r) ? r : null;
    private readonly List<(int Map, double X, double Y, int To)> _learned = new();
    private readonly Dictionary<(int, int), double> _mapCost = new();
    private readonly HashSet<int> _mapCostsDone = new();
    private readonly object _gate = new();

    /// <summary>Raised when a gate seen in the world showed that table links from its spot to other maps were wrong (they
    /// are dropped): map, x, y, the gate's real destination, links dropped.</summary>
    public event Action<int, double, double, int, int>? GateCorrected;
    /// <summary>Raised (outside the lock) when a gate was learned, to persist it.</summary>
    public event Action<int, double, double, int>? GateLearned;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _pvp = new();
    /// <summary>Raised when a map is learned to be a player-fight area (map id).</summary>
    public event Action<int>? PvpLearned;
    /// <summary>Is the map a player-fight area (told by its zone on entry; shared by every bot)?</summary>
    public bool IsPvp(int mapId) => _pvp.ContainsKey(mapId);
    /// <summary>Learn a player-fight map; true when new.</summary>
    public bool LearnPvp(int mapId)
    {
        if (ReferenceEquals(this, Empty)) return false;   // the shared placeholder never learns
        if (!_pvp.TryAdd(mapId, 0)) return false;
        PvpLearned?.Invoke(mapId);
        return true;
    }
    /// <summary>Waypoints read.</summary>
    public int Waypoints { get; }
    /// <summary>Map-to-map gate links from the client graph.</summary>
    public int Links { get; }

    private WorldAtlas() { }
    /// <summary>An atlas with no client tables (tests, a bot without data): learns gates and player-fight maps only.</summary>
    public static WorldAtlas CreateEmpty() => new();

    /// <summary>Load from a ressystem directory (missing tables leave that part empty). Regen points are the first
    /// guess of where a learned gate lands.</summary>
    public WorldAtlas(string ressystemDir, Func<string, int> mapIdByName, IEnumerable<(int Id, double X, double Y)>? regenPoints = null)
    {
        if (regenPoints is not null) foreach (var (id, x, y) in regenPoints) _regen[id] = (x, y);
        ShnTable? T(string n) => ClientFiles.LoadTable(ressystemDir, n);
        if (T("MobCoordinate") is { } mc)
            for (var r = 0; r < mc.RowCount; r++)
            {
                var map = mapIdByName(mc.Str(r, "MapName") ?? "");
                if (map < 0) continue;
                var mob = (int)mc.Num(r, "Mob_ID");
                double x = mc.Num(r, "CenterX"), y = mc.Num(r, "CenterY"), w = mc.Num(r, "Width"), h = mc.Num(r, "Height");
                // three shapes: a rectangle (Width x Height; RangeDegree its rotation, 0xFFFFFFFF none), a circle (no
                // width or height, RangeDegree its radius: 3,848 of the 8,045 rows - read as NPC points before, which
                // lost every mob that spawns only in circles, the Angry Wolf of quest 18 among them), or a point (a
                // standing NPC)
                var range = (uint)mc.Num(r, "RangeDegree");
                if (w == 0 && h == 0 && range is > 0 and < uint.MaxValue)
                {
                    var a = new SpawnArea(mob, map, x, y, range, range);
                    Add(_spawn, mob, a); Add(_spawnByMap, map, a);
                }
                else if (w == 0 && h == 0) Add(_npc, mob, new MapSpot(map, x, y));
                else
                {
                    var a = new SpawnArea(mob, map, x, y, w / 2, h / 2);
                    Add(_spawn, mob, a); Add(_spawnByMap, map, a);
                }
            }
        var wp = T("MapWayPoint"); var links = T("MapLinkPoint");
        if (wp is null || links is null) return;
        Waypoints = wp.RowCount;
        for (var r = 0; r < wp.RowCount; r++)
            if (wp.Num(r, "MWP_Gate") == 2) Add(_gatePoints, (int)wp.Num(r, "MapID"), (wp.Num(r, 1), wp.Num(r, 2)));
        var nodeOf = new Dictionary<int, int>();
        int Node(int row)
        {
            if (nodeOf.TryGetValue(row, out var n)) return n;
            n = _nodes.Count;
            var map = (int)wp.Num(row, "MapID");
            _nodes.Add((map, wp.Num(row, 1), wp.Num(row, 2)));
            Add(_nodesByMap, map, n);
            nodeOf[row] = n;
            return n;
        }
        var cross = new List<(int A, int B)>();
        for (var r = 0; r < links.RowCount; r++)
        {
            int a = (int)links.Num(r, "MLP_FromID"), b = (int)links.Num(r, "MLP_ToID");
            if ((uint)a >= (uint)wp.RowCount || (uint)b >= (uint)wp.RowCount) continue;
            if (wp.Num(a, "MapID") == wp.Num(b, "MapID")) continue;
            cross.Add((Node(a), Node(b)));
        }
        Links = cross.Count;
        for (var i = 0; i < _nodes.Count; i++) _adj.Add(new());
        foreach (var (a, b) in cross) _adj[a].Add((b, 0, true));
        // inside a map every gate end reaches every other one (the walk itself is planned on the walkable grid)
        foreach (var list in _nodesByMap.Values)
            foreach (var i in list)
                foreach (var j in list)
                    if (i != j) _adj[i].Add((j, Dist(_nodes[i].X, _nodes[i].Y, _nodes[j].X, _nodes[j].Y), false));
        LoadPortals(T("TownPortal"), mapIdByName);
    }

    // TownPortal: each row is a destination, and a portal stands beside each one; from any portal the client offers
    // every destination (a real client on Eld's portal went to another group's map). Its X / Y columns carry no names
    // in the client file (positions 4 and 5).
    private void LoadPortals(ShnTable? t, Func<string, int> mapIdByName)
    {
        if (t is null) return;
        var nodes = new List<int>();
        for (var r = 0; r < t.RowCount; r++)
        {
            var map = mapIdByName(t.Str(r, "MapName") ?? "");
            if (map < 0) continue;
            var p = new TownPortalSpot((int)t.Num(r, "Index"), (int)t.Num(r, "MinLevel"), map, t.Num(r, 4), t.Num(r, 5));
            _portals.Add(p);
            nodes.Add(AddNode(map, p.X, p.Y));
        }
        // the portal NPC type: the one standing beside the most portal spots (the client's own NPC spots)
        var bestCount = 1;
        foreach (var (npc, spots) in _npc)
        {
            var n = 0;
            foreach (var p in _portals)
                foreach (var s in spots)
                    if (s.MapId == p.MapId && Dist(s.X, s.Y, p.X, p.Y) <= PortalNear) { n++; break; }
            if (n > bestCount) { bestCount = n; PortalNpc = npc; }
        }
        for (var i = 0; i < nodes.Count; i++)
            for (var j = 0; j < nodes.Count; j++)
            {
                if (_portals[i].MapId == _portals[j].MapId) continue;
                _adj[nodes[i]].Add((nodes[j], PortalUseCost, true));
                _portalLinks[(nodes[i], nodes[j])] = (_portals[j].Index, _portals[j].MinLevel);
            }
    }

    private bool PortalClosed(int u, int v, int level) => _portalLinks.TryGetValue((u, v), out var p) && p.MinLevel > level;

    private static void Add<TK, TV>(Dictionary<TK, List<TV>> d, TK k, TV v) where TK : notnull
    {
        if (!d.TryGetValue(k, out var l)) d[k] = l = new();
        l.Add(v);
    }

    private static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    /// <summary>Where an NPC (MobInfo id) stands; several entries when it stands in more than one map.</summary>
    public IReadOnlyList<MapSpot> NpcSpots(int npcId) { lock (_npc) return _npc.TryGetValue(npcId, out var l) ? l.ToArray() : []; }

    /// <summary>Every NPC with a spot and each of its spots (a snapshot).</summary>
    public List<(int NpcId, MapSpot Spot)> AllNpcSpots()
    {
        lock (_npc) { var r = new List<(int, MapSpot)>(); foreach (var (id, l) in _npc) foreach (var s in l) r.Add((id, s)); return r; }
    }

    /// <summary>An NPC seen standing in the world (or remembered from a survey): a spot for it unless one within
    /// <see cref="NpcSpotMerge"/> on that map is known. The client's MobCoordinate lacks many NPCs (the fighter's job
    /// change master, GrandMasterShone, was seen on RouVal01 and still had no spot, so its quest was never planned).
    /// True when new.</summary>
    public bool LearnNpc(int npcId, int mapId, double x, double y)
    {
        if (npcId < 0 || mapId < 0) return false;
        lock (_npc)
        {
            if (_npc.TryGetValue(npcId, out var l))
                foreach (var s in l) if (s.MapId == mapId && Dist(s.X, s.Y, x, y) < NpcSpotMerge) return false;
            Add(_npc, npcId, new MapSpot(mapId, x, y));
            return true;
        }
    }

    /// <summary>Two sightings of one NPC this close on one map are the same spot (bot behaviour: NPCs stand still).</summary>
    public const double NpcSpotMerge = 200;

    /// <summary>Where a mob spawns.</summary>
    public IReadOnlyList<SpawnArea> SpawnAreas(int mobId) => _spawn.TryGetValue(mobId, out var l) ? l : [];

    /// <summary>Spawn areas of a map.</summary>
    public IReadOnlyList<SpawnArea> SpawnsOn(int mapId) => _spawnByMap.TryGetValue(mapId, out var l) ? l : [];

    /// <summary>Maps that have spawn areas.</summary>
    public IEnumerable<int> SpawnMaps => _spawnByMap.Keys;

    /// <summary>Gate exits of a map as the client's waypoint table marks them (destinations not given there).</summary>
    public IReadOnlyList<(double X, double Y)> GatePoints(int mapId) => _gatePoints.TryGetValue(mapId, out var l) ? l : [];

    /// <summary>Is a gate exit of this map near (x, y) linked (from the client graph or learned)?</summary>
    public bool GateKnown(int mapId, double x, double y, double within = 300)
    {
        lock (_gate)
        {
            if (!_nodesByMap.TryGetValue(mapId, out var list)) return false;
            foreach (var n in list)
                if (Dist(_nodes[n].X, _nodes[n].Y, x, y) < within && _adj[n].Exists(e => e.Gate)) return true;
            return false;
        }
    }

    private int AddNode(int map, double x, double y)
    {
        var n = _nodes.Count;
        _nodes.Add((map, x, y)); _adj.Add(new());
        if (_nodesByMap.TryGetValue(map, out var list))
            foreach (var j in list)
            {
                var d = Dist(x, y, _nodes[j].X, _nodes[j].Y);
                _adj[n].Add((j, d, false)); _adj[j].Add((n, d, false));
            }
        Add(_nodesByMap, map, n);
        return n;
    }

    /// <summary>The way out of a map nearest by walking from (fx, fy): the gate (not a town portal: that takes an NPC's
    /// menu) at the end of the shortest walk to any other map the graph knows - its spot on this map, the map it leads to,
    /// and the walk; null when no way out is known. <paramref name="avoid"/>: maps not to leave for.</summary>
    public (double X, double Y, int To, double Walk)? ExitHop(int fromMap, double fx, double fy, Func<int, bool>? avoid = null)
    {
        lock (_gate)
        {
            if (!_nodesByMap.TryGetValue(fromMap, out var starts)) return null;
            var n = _nodes.Count;
            var dist = new double[n];
            Array.Fill(dist, double.PositiveInfinity);
            var pq = new PriorityQueue<int, double>();
            foreach (var s in starts) { dist[s] = Dist(fx, fy, _nodes[s].X, _nodes[s].Y); pq.Enqueue(s, dist[s]); }
            while (pq.TryDequeue(out var u, out var du))
            {
                if (du > dist[u]) continue;
                // (in walk order: the first node with a gate out is the nearest way out)
                foreach (var (v, _, gate) in _adj[u])
                {
                    var vm = _nodes[v].Map;
                    if (vm == fromMap || !gate || _portalLinks.ContainsKey((u, v)) || (avoid is not null && avoid(vm))) continue;
                    return (_nodes[u].X, _nodes[u].Y, vm, du);
                }
                foreach (var (v, c, gate) in _adj[u])
                {
                    if (gate || _nodes[v].Map != fromMap) continue;
                    var nd = du + c;
                    if (nd < dist[v]) { dist[v] = nd; pq.Enqueue(v, nd); }
                }
            }
            return null;
        }
    }

    /// <summary>Learn a gate seen in the world (its destination is on the gate itself). It lands on the destination
    /// map's regen point until a hop teaches the real arrival (<see cref="LearnArrival"/>). True when new.</summary>
    public bool LearnGate(int mapId, double x, double y, int toMap)
    {
        if (mapId < 0 || toMap < 0 || mapId == toMap) return false;
        lock (_gate)
        {
            // the gate itself names where it leads: a table link from this spot to another map is wrong and goes
            // (RouCos03's gate at (7494,15671) leads to Rou; the client's link table sends it to RouN, and routes kept
            // walking there for a map it never reaches, 23:45)
            var wrong = 0;
            if (_nodesByMap.TryGetValue(mapId, out var near))
                foreach (var n in near)
                    if (Dist(_nodes[n].X, _nodes[n].Y, x, y) < 300)
                        wrong += _adj[n].RemoveAll(e => e.Gate && !_portalLinks.ContainsKey((n, e.To)) && _nodes[e.To].Map != toMap && _nodes[e.To].Map != mapId);
            if (wrong > 0) { _mapCost.Clear(); _mapCostsDone.Clear(); _walkLevel = null; GateCorrected?.Invoke(mapId, x, y, toMap, wrong); }
            if (_nodesByMap.TryGetValue(mapId, out var list))
                foreach (var n in list)
                    if (Dist(_nodes[n].X, _nodes[n].Y, x, y) < 300 && _adj[n].Exists(e => e.Gate && _nodes[e.To].Map == toMap)) return false;
            var a = AddNode(mapId, x, y);
            var (ax, ay) = _regen.TryGetValue(toMap, out var rg) ? rg : (0.0, 0.0);
            var b = AddNode(toMap, ax, ay);
            _adj[a].Add((b, 0, true));
            _learned.Add((mapId, x, y, toMap));
            _mapCost.Clear(); _mapCostsDone.Clear(); _walkLevel = null;
        }
        GateLearned?.Invoke(mapId, x, y, toMap);
        return true;
    }

    /// <summary>Learn where a hop from one map landed on the next (replaces a regen-point guess near nothing better).</summary>
    public void LearnArrival(int fromMap, int toMap, double x, double y)
    {
        lock (_gate)
        {
            if (!_nodesByMap.TryGetValue(fromMap, out var list)) return;
            foreach (var n in list)
                foreach (var (to, _, gate) in _adj[n])
                    if (gate && _nodes[to].Map == toMap && _regen.TryGetValue(toMap, out var rg) && _nodes[to].X == rg.X && _nodes[to].Y == rg.Y)
                        _nodes[to] = (toMap, x, y);
            _mapCost.Clear(); _mapCostsDone.Clear(); _walkLevel = null;
        }
    }

    /// <summary>Gates learned so far (for persistence).</summary>
    public IReadOnlyList<(int Map, double X, double Y, int To)> Learned { get { lock (_gate) return _learned.ToArray(); } }

    /// <summary>Route from a spot to a map (and a spot on it when x/y are given): Dijkstra over the gate graph. Null
    /// when the maps are not connected; an empty hop list when already on the map.</summary>
    /// <param name="level">Our level: town portals to a destination above it are not used.</param>
    /// <param name="hazard">A soft danger: a walk inside a map costs, on top of its length, the stretch through each spawn
    /// area times that area's hazard (<see cref="SegmentHazard"/>) - mobs above our level make a road longer than it is, so a portal to the town and a
    /// longer clean walk beat a short walk through them (NextA took the portal to Sand Hill and walked past lv 34-39
    /// wolves and HobBs to Moonlight Tomb instead of Eld > Moonlight Tomb, 4 deaths in an hour).</param>
    public WorldRoute? Route(int fromMap, double fx, double fy, int toMap, double tx = double.NaN, double ty = double.NaN, Func<int, bool>? avoid = null,
        Func<SpawnArea, bool>? dangerous = null, int level = AnyLevel, Func<SpawnArea, double>? hazard = null, Func<DangerMark, double>? markWeight = null,
        Func<DangerMark, double>? markDeaths = null, Func<SpawnArea, double>? areaDeaths = null)
    {
        lock (_gate) return RouteLocked(fromMap, fx, fy, toMap, tx, ty, avoid, dangerous, level, hazard, markWeight, markDeaths, areaDeaths);
    }

    // the marks within MarkRadius of a straight walk, added to seen (each counts once on a route)
    private void MarksNear(int mapId, double ax, double ay, double bx, double by, HashSet<DangerMark> seen)
    {
        if (!_marks.TryGetValue(mapId, out var l) || l.Count == 0) return;
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        foreach (var m in l)
        {
            var t = l2 <= 0 ? 0 : Math.Clamp(((m.X - ax) * dx + (m.Y - ay) * dy) / l2, 0, 1);
            if (Dist(m.X, m.Y, ax + t * dx, ay + t * dy) <= MarkRadius) seen.Add(m);
        }
    }
    private static double Deaths(HashSet<DangerMark> seen, Func<DangerMark, double> markDeaths)
    {
        double d = 0;
        foreach (var m in seen) d += Math.Max(0, markDeaths(m));
        return d;
    }

    private readonly Dictionary<int, List<DangerMark>> _marks = new();
    /// <summary>Marks kept per map (the oldest go first).</summary>
    public const int MarksPerMap = 64;
    /// <summary>How far round a mark a walk counts as passing it (world units).</summary>
    public const double MarkRadius = 600;
    /// <summary>Raised (outside the lock) when a mark was added, to persist it.</summary>
    public event Action<DangerMark>? MarkAdded;
    /// <summary>Record a danger mark (persisted through <see cref="MarkAdded"/> unless <paramref name="quiet"/>).</summary>
    public void AddMark(DangerMark m, bool quiet = false)
    {
        if (ReferenceEquals(this, Empty)) return;
        lock (_gate)
        {
            if (!_marks.TryGetValue(m.MapId, out var l)) _marks[m.MapId] = l = new();
            l.Add(m);
            if (l.Count > MarksPerMap) l.RemoveAt(0);
        }
        if (!quiet) MarkAdded?.Invoke(m);
    }
    /// <summary>The marks on a map (a copy).</summary>
    public DangerMark[] MarksOn(int mapId) { lock (_gate) return _marks.TryGetValue(mapId, out var l) ? l.ToArray() : []; }

    // ---- passes: how often bots went by a spot, the denominator a mark's danger is read against. A mark records a bad
    // pass and nothing recorded the good ones, so a road every bot rides with one old death read like a death trap and the
    // route charge saturated (every route out of Eld 'a whole death', 2026-12-01 18:04). Kept as a count per cell that
    // halves every DangerHalfLifeMs, as the marks do, shared by every bot.
    // ... kept per passer level, as the visits are: a pass is evidence that a road is safe only for a bot its mobs were as
    // dangerous to - one at the passer's level or above. Counted level-blind, the lv-64-65 bots riding the PriDn01 gate
    // corridor of EldPri01 (its lv-51-53 KingCall pack ignores them) read as 103 safe passes for L1Joker (lv 52): its route
    // there priced 0.03 deaths after its eighth death on the map, the last at (6061,1088) 00:53:47
    private readonly Dictionary<int, Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)>> _passes = new();
    /// <summary>The side of a pass cell (world units; bot behaviour).</summary>
    public const double PassCell = 300;
    /// <summary>The half-life of a danger mark's weight and of a pass count (bot behaviour: the spot's mobs stay, but the
    /// fight that left the mark was an earlier build of the bot or another bot - what still kills us leaves fresh marks).</summary>
    public const long DangerHalfLifeMs = 2 * 3600_000;
    private static double Faded(double v, long atMs, long nowMs)
        => nowMs <= atMs ? v : v * Math.Pow(0.5, (nowMs - atMs) / (double)DangerHalfLifeMs);
    /// <summary>A bot came into the cell holding (x, y) on a map (counted once per entry by the caller), the bot at that level.</summary>
    public void AddPass(int mapId, double x, double y, long nowUnixMs, int level = LegacyVisitLevel)
    {
        if (ReferenceEquals(this, Empty)) return;
        var k = (mapId, (int)Math.Floor(x / PassCell), (int)Math.Floor(y / PassCell));
        lock (_gate)
        {
            if (!_passes.TryGetValue(level, out var cells)) _passes[level] = cells = new();
            cells[k] = cells.TryGetValue(k, out var p) ? (Faded(p.V, p.AtMs, nowUnixMs) + 1, nowUnixMs) : (1, nowUnixMs);
        }
    }
    /// <summary>The passes (faded to now) of the cells whose centres lie within r of (x, y), by bots at or below
    /// <paramref name="maxLevel"/> (the reader's level).</summary>
    public double PassesNear(int mapId, double x, double y, double r, long nowUnixMs, int maxLevel = UnknownVisitLevel)
        => SumNear(_passes, mapId, x, y, r, nowUnixMs, maxLevel);
    /// <summary>The pass cells as text (map, cell x, cell y, count, unix ms; one a line; those faded below a hundredth left
    /// out), each level's block under a '#lv N' line.</summary>
    public string ExportPasses(long nowUnixMs) => ExportLevels(_passes, nowUnixMs);
    /// <summary>Load pass cells written by <see cref="ExportPasses"/>; returns how many. Lines before any '#lv' line (a file
    /// from before the levels were kept) load at <see cref="UnknownVisitLevel"/>: a pass whose passer's level is unknown is
    /// evidence for no reader with a level (it may have been a bot the road's mobs ignore), and fades out. Loaded at level 0
    /// - for every reader - the PriDn01 / EldPri02 gates of EldPri01 still read 155 passes for L1Joker (lv 52), mostly from
    /// before, and it died at the EldPri02 gate to a LightingViVi's stun and the KingCall pack (01:31:07).</summary>
    public int ImportPasses(string text) => ImportLevels(_passes, text, UnknownVisitLevel);

    // ---- visits: how often a bot's work (a hunt or grind pick) reached a spot - the denominator a SPOT's marks are read
    // against. Read against nothing, every spot bots had ever died or nearly died at read 'a death per visit' (the planner's
    // cap): NextA's, L1Mage's and L1Joker's picks all said 'spot 1.00' and the charge ranked nothing (2026-12-02 02:28).
    // ... kept per visitor level: a visit is evidence that the spot is safe only for a bot it was as dangerous to - one at
    // the visitor's level or above. Counted level-blind, NextA (57) and L1Archer (50) working GblDn01 read as safe visits for
    // L1Cleric (41): its quests there priced 'spot 0.19-0.33' and it died three times in 12 min (14:29-14:41)
    private readonly Dictionary<int, Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)>> _visits = new();
    /// <summary>The level a reader asks with when it has none (every visit counts for it).</summary>
    public const int UnknownVisitLevel = int.MaxValue;
    /// <summary>The level visits from before the visitor's level was kept load at: 0, so they count for every reader as they
    /// did - dropped, every spot with a mark read the per-pick cap until new visits came in (the 02:28 'spot 1.00' state) -
    /// and fade out with the rest (<see cref="DangerHalfLifeMs"/>).</summary>
    public const int LegacyVisitLevel = 0;
    /// <summary>A bot's work reached the spot (x, y) on a map (counted once per pick by the caller), the bot at that level.</summary>
    public void AddVisit(int mapId, double x, double y, long nowUnixMs, int level = 0)
    {
        if (ReferenceEquals(this, Empty)) return;
        var k = (mapId, (int)Math.Floor(x / PassCell), (int)Math.Floor(y / PassCell));
        lock (_gate)
        {
            if (!_visits.TryGetValue(level, out var cells)) _visits[level] = cells = new();
            cells[k] = cells.TryGetValue(k, out var p) ? (Faded(p.V, p.AtMs, nowUnixMs) + 1, nowUnixMs) : (1, nowUnixMs);
        }
    }
    /// <summary>The visits (faded to now) of the cells whose centres lie within r of (x, y), by bots at or below
    /// <paramref name="maxLevel"/> (the reader's level).</summary>
    public double VisitsNear(int mapId, double x, double y, double r, long nowUnixMs, int maxLevel = UnknownVisitLevel)
        => SumNear(_visits, mapId, x, y, r, nowUnixMs, maxLevel);
    /// <summary>The visit cells as text (as <see cref="ExportPasses"/>), each level's block under a '#lv N' line.</summary>
    public string ExportVisits(long nowUnixMs) => ExportLevels(_visits, nowUnixMs);
    /// <summary>Load visit cells written by <see cref="ExportVisits"/>; returns how many. Lines before any '#lv' line (a file
    /// from before the levels were kept) load at <see cref="LegacyVisitLevel"/>.</summary>
    public int ImportVisits(string text) => ImportLevels(_visits, text, LegacyVisitLevel);

    // the per-level cell sets (passes, visits): the sum near a spot over the levels at or below maxLevel, and their text form
    private double SumNear(Dictionary<int, Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)>> byLevel, int mapId, double x,
        double y, double r, long nowUnixMs, int maxLevel)
    {
        double sum = 0;
        List<Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)>> sets;
        lock (_gate) sets = byLevel.Where(kv => kv.Key <= maxLevel).Select(kv => kv.Value).ToList();
        foreach (var cells in sets) sum += Near(cells, mapId, x, y, r, nowUnixMs);
        return sum;
    }
    private string ExportLevels(Dictionary<int, Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)>> byLevel, long nowUnixMs)
    {
        var sb = new System.Text.StringBuilder();
        List<(int Lv, Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)> Cells)> sets;
        lock (_gate) sets = byLevel.Select(kv => (kv.Key, kv.Value)).ToList();
        foreach (var (lv, cells) in sets) sb.Append("#lv ").Append(lv).Append('\n').Append(ExportCells(cells, nowUnixMs));
        return sb.ToString();
    }
    private int ImportLevels(Dictionary<int, Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)>> byLevel, string text, int legacyLevel)
    {
        var n = 0; var lv = legacyLevel; var block = new System.Text.StringBuilder();
        void Flush()
        {
            if (block.Length == 0) return;
            Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)> cells;
            lock (_gate) { if (!byLevel.TryGetValue(lv, out cells!)) byLevel[lv] = cells = new(); }
            n += ImportCells(cells, block.ToString());
            block.Clear();
        }
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("#lv ", StringComparison.Ordinal))
            {
                Flush();
                lv = int.TryParse(line.AsSpan(4).Trim(), out var v) ? v : legacyLevel;
                // (level 0 is no bot's: it is the block a host wrote for cells it had loaded from a file without levels)
                if (lv == LegacyVisitLevel) lv = legacyLevel;
            }
            else if (line.Length > 0) block.Append(line).Append('\n');
        }
        Flush();
        return n;
    }

    private double Near(Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)> cells, int mapId, double x, double y, double r, long nowUnixMs)
    {
        if (double.IsNaN(r) || r <= 0 || double.IsNaN(x) || double.IsNaN(y)) return 0;
        double sum = 0;
        // a wide circle - a map-wide zone's radius - reads the stored cells, not the square of cells round it: the square of a
        // huge radius never ended and froze a tick worker with every bot on it (host b113, 04:14 and again at 04:20)
        var nd = Math.Ceiling(r / PassCell);
        if (nd > 64 || (2 * nd + 1) * (2 * nd + 1) > cells.Count)
        {
            lock (_gate)
                foreach (var (k, p) in cells)
                    if (k.Map == mapId && Dist((k.Cx + 0.5) * PassCell, (k.Cy + 0.5) * PassCell, x, y) <= r) sum += Faded(p.V, p.AtMs, nowUnixMs);
            return sum;
        }
        var n = (int)nd;
        int cx = (int)Math.Floor(x / PassCell), cy = (int)Math.Floor(y / PassCell);
        lock (_gate)
            for (var i = cx - n; i <= cx + n; i++)
                for (var j = cy - n; j <= cy + n; j++)
                {
                    if (!cells.TryGetValue((mapId, i, j), out var p)) continue;
                    if (Dist((i + 0.5) * PassCell, (j + 0.5) * PassCell, x, y) > r) continue;
                    sum += Faded(p.V, p.AtMs, nowUnixMs);
                }
        return sum;
    }
    private string ExportCells(Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)> cells, long nowUnixMs)
    {
        var sb = new System.Text.StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        lock (_gate)
            foreach (var (k, p) in cells)
                if (Faded(p.V, p.AtMs, nowUnixMs) >= 0.01)
                    sb.Append(k.Map).Append('\t').Append(k.Cx).Append('\t').Append(k.Cy).Append('\t')
                      .Append(p.V.ToString("0.###", inv)).Append('\t').Append(p.AtMs).Append('\n');
        return sb.ToString();
    }
    private int ImportCells(Dictionary<(int Map, int Cx, int Cy), (double V, long AtMs)> cells, string text)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture; var n = 0;
        lock (_gate)
            foreach (var line in text.Split('\n'))
                if (line.Split('\t') is [var a, var b, var c, var d, var e] && int.TryParse(a, out var m) && int.TryParse(b, out var cx)
                    && int.TryParse(c, out var cy) && double.TryParse(d, System.Globalization.NumberStyles.Float, inv, out var v) && long.TryParse(e, out var at))
                { cells[(m, cx, cy)] = (v, at); n++; }
        return n;
    }

    /// <summary>The extra cost of a straight walk past danger marks: for each mark within <see cref="MarkRadius"/> of the
    /// walk, the stretch inside that radius times the mark's weight now (the caller judges it for the bot asking).</summary>
    public double MarkHazard(int mapId, double ax, double ay, double bx, double by, Func<DangerMark, double> weight)
    {
        if (!_marks.TryGetValue(mapId, out var l) || l.Count == 0) return 0;
        double dx = bx - ax, dy = by - ay, len = Math.Sqrt(dx * dx + dy * dy), sum = 0;
        if (len <= 0) return 0;
        foreach (var m in l)
        {
            var w = weight(m);
            if (w <= 0) continue;
            double fx = ax - m.X, fy = ay - m.Y;
            double b = (fx * dx + fy * dy) / len, c = fx * fx + fy * fy - MarkRadius * MarkRadius, disc = b * b - c;
            if (disc <= 0) continue;
            var sq = Math.Sqrt(disc);
            double t0 = Math.Clamp(-b - sq, 0, len), t1 = Math.Clamp(-b + sq, 0, len);
            if (t1 > t0) sum += (t1 - t0) * w;
        }
        return sum;
    }

    /// <summary>The extra cost of a straight walk: for each spawn area it passes, the stretch inside the area (its radius plus
    /// margin) times the area's hazard - only the part of the road through the mobs, not the whole leg, so a long leg that
    /// grazes one stronger spawn is not priced as if all of it ran through them. Areas sharing a centre and size (several
    /// mob types of one spawn) count once, at the highest hazard.</summary>
    public double SegmentHazard(int mapId, double ax, double ay, double bx, double by, Func<SpawnArea, double> hazard, double margin = 300,
        Dictionary<int, double>? byMob = null)
    {
        double dx = bx - ax, dy = by - ay, len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= 0) return 0;
        Dictionary<(int, int, int), double>? seen = null;
        Dictionary<(int, int, int), int>? seenMob = null;
        foreach (var a in SpawnsOn(mapId))
        {
            var h = hazard(a);
            if (h <= 0) continue;
            var r = Math.Max(a.HalfW, a.HalfH) + margin;
            // the chord of the circle on the segment
            double fx = ax - a.X, fy = ay - a.Y;
            double b = (fx * dx + fy * dy) / len, c = fx * fx + fy * fy - r * r, disc = b * b - c;
            if (disc <= 0) continue;
            var sq = Math.Sqrt(disc);
            double t0 = Math.Clamp(-b - sq, 0, len), t1 = Math.Clamp(-b + sq, 0, len);
            if (t1 <= t0) continue;
            var key = ((int)a.X, (int)a.Y, (int)r);
            seen ??= new();
            var cost = (t1 - t0) * h;
            if (!seen.TryGetValue(key, out var old) || cost > old)
            {
                seen[key] = cost;
                if (byMob is not null) (seenMob ??= new())[key] = a.MobId;
            }
        }
        if (seen is null) return 0;
        double sum = 0;
        foreach (var (k, v) in seen)
        {
            sum += v;
            if (byMob is not null && seenMob is not null && seenMob.TryGetValue(k, out var m)) byMob[m] = byMob.GetValueOrDefault(m) + v;
        }
        return sum;
    }

    /// <summary>Does the straight walk between two points of a map pass through (within margin of) a spawn area the
    /// predicate calls dangerous?</summary>
    public bool SegmentHitsDanger(int mapId, double ax, double ay, double bx, double by, Func<SpawnArea, bool> dangerous, double margin = 300)
    {
        foreach (var a in SpawnsOn(mapId))
        {
            if (!dangerous(a)) continue;
            double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
            var t = l2 <= 0 ? 0 : Math.Clamp(((a.X - ax) * dx + (a.Y - ay) * dy) / l2, 0, 1);
            if (Dist(ax + t * dx, ay + t * dy, a.X, a.Y) < Math.Max(a.HalfW, a.HalfH) + margin) return true;
        }
        return false;
    }

    /// <summary>The level of the easiest hostile mob that spawns on a map (-1 none), given MobInfo levels (cached).</summary>
    public int EasiestMobLevel(int mapId, Func<int, int> hostileLevel)
    {
        lock (_gate)
        {
            if (_easiest.TryGetValue(mapId, out var v)) return v;
            var min = int.MaxValue;
            foreach (var a in SpawnsOn(mapId)) { var l = hostileLevel(a.MobId); if (l >= 0 && l < min) min = l; }
            return _easiest[mapId] = min == int.MaxValue ? -1 : min;
        }
    }
    private readonly Dictionary<int, int> _easiest = new();

    private WorldRoute? RouteLocked(int fromMap, double fx, double fy, int toMap, double tx, double ty, Func<int, bool>? avoid = null,
        Func<SpawnArea, bool>? dangerous = null, int level = AnyLevel, Func<SpawnArea, double>? hazard = null, Func<DangerMark, double>? markWeight = null,
        Func<DangerMark, double>? markDeaths = null, Func<SpawnArea, double>? areaDeaths = null)
    {
        if (fromMap == toMap)
        {
            var here = new HashSet<DangerMark>();
            if (markDeaths is not null && !double.IsNaN(tx)) MarksNear(fromMap, fx, fy, tx, ty, here);
            var byMob0 = areaDeaths is null ? null : new Dictionary<int, double>();
            var md0 = markDeaths is null ? 0 : Deaths(here, markDeaths);
            var d0 = md0 + (areaDeaths is null || double.IsNaN(tx) ? 0 : SegmentHazard(fromMap, fx, fy, tx, ty, areaDeaths, byMob: byMob0));
            return new WorldRoute([], double.IsNaN(tx) ? 0 : Dist(fx, fy, tx, ty), d0) { MarkDeaths = md0, AreaDeathsByMob = byMob0 };
        }
        if (!_nodesByMap.TryGetValue(fromMap, out var starts) || !_nodesByMap.ContainsKey(toMap)) return null;
        var n = _nodes.Count;
        var dist = new double[n]; var prev = new int[n];
        Array.Fill(dist, double.PositiveInfinity); Array.Fill(prev, -1);
        var pq = new PriorityQueue<int, double>();
        foreach (var s in starts) { dist[s] = Dist(fx, fy, _nodes[s].X, _nodes[s].Y); pq.Enqueue(s, dist[s]); }
        var best = -1; var bestCost = double.PositiveInfinity;
        while (pq.TryDequeue(out var u, out var du))
        {
            if (du > dist[u]) continue;
            if (_nodes[u].Map == toMap)
            {
                var end = du + (double.IsNaN(tx) ? 0 : Dist(_nodes[u].X, _nodes[u].Y, tx, ty));
                if (end < bestCost) { bestCost = end; best = u; }
                continue;   // arrived; do not walk on through the target map's other gates
            }
            if (du >= bestCost) break;
            foreach (var (v, c, _) in _adj[u])
            {
                var vm = _nodes[v].Map;
                if (avoid is not null && vm != toMap && vm != fromMap && avoid(vm)) continue;
                if (PortalClosed(u, v, level)) continue;
                // a walk inside a map that passes a dangerous spawn area is not taken (danger on the path, not on the map)
                // (not on the map we stand on: the way out has to be walked whatever spawns there)
                if (dangerous is not null && vm == _nodes[u].Map && vm != fromMap
                    && SegmentHitsDanger(vm, _nodes[u].X, _nodes[u].Y, _nodes[v].X, _nodes[v].Y, dangerous)) continue;
                var nd = du + c;
                if (hazard is not null && vm == _nodes[u].Map)
                    nd = du + c + SegmentHazard(vm, _nodes[u].X, _nodes[u].Y, _nodes[v].X, _nodes[v].Y, hazard);
                if (markWeight is not null && vm == _nodes[u].Map)
                    nd += MarkHazard(vm, _nodes[u].X, _nodes[u].Y, _nodes[v].X, _nodes[v].Y, markWeight);
                if (nd < dist[v]) { dist[v] = nd; prev[v] = u; pq.Enqueue(v, nd); }
            }
        }
        if (best < 0) return null;
        var hops = new List<RouteHop>();
        for (var v = best; prev[v] >= 0; v = prev[v])
        {
            var u = prev[v];
            if (_nodes[u].Map != _nodes[v].Map)
                hops.Add(new RouteHop(_nodes[u].Map, _nodes[u].X, _nodes[u].Y, _nodes[v].Map, _portalLinks.TryGetValue((u, v), out var pl) ? pl.Index : -1));
        }
        hops.Reverse();
        // the marks the walks pass: from us to the first node, each walk inside a map along the path, the last node to the spot
        // ... and the deaths the walks' spawn areas are worth (areaDeaths: deaths per unit walked inside an area, measured per
        // type on trips), along the same walks
        var passed = 0.0;
        if (markDeaths is not null || areaDeaths is not null)
        {
            var seen = new HashSet<DangerMark>();
            var areas = 0.0;
            var byMob = areaDeaths is null ? null : new Dictionary<int, double>();
            var first = best;
            for (var v = best; prev[v] >= 0; v = prev[v])
            {
                var u = prev[v];
                if (_nodes[u].Map == _nodes[v].Map)
                {
                    if (markDeaths is not null) MarksNear(_nodes[u].Map, _nodes[u].X, _nodes[u].Y, _nodes[v].X, _nodes[v].Y, seen);
                    if (areaDeaths is not null) areas += SegmentHazard(_nodes[u].Map, _nodes[u].X, _nodes[u].Y, _nodes[v].X, _nodes[v].Y, areaDeaths, byMob: byMob);
                }
                first = u;
            }
            if (markDeaths is not null) MarksNear(fromMap, fx, fy, _nodes[first].X, _nodes[first].Y, seen);
            if (areaDeaths is not null) areas += SegmentHazard(fromMap, fx, fy, _nodes[first].X, _nodes[first].Y, areaDeaths, byMob: byMob);
            if (!double.IsNaN(tx))
            {
                if (markDeaths is not null) MarksNear(toMap, _nodes[best].X, _nodes[best].Y, tx, ty, seen);
                if (areaDeaths is not null) areas += SegmentHazard(toMap, _nodes[best].X, _nodes[best].Y, tx, ty, areaDeaths, byMob: byMob);
            }
            var md = markDeaths is null ? 0 : Deaths(seen, markDeaths);
            passed = md + areas;
            return new WorldRoute(hops, bestCost, passed) { MarkDeaths = md, AreaDeathsByMob = byMob };
        }
        return new WorldRoute(hops, bestCost, passed);
    }

    /// <summary>The route cost from a spot to EVERY reachable map in one search (one Dijkstra instead of one per target;
    /// the planner asks for many maps per decision). A map's cost is the cheapest arrival at any of its nodes; avoided
    /// maps and walks past dangerous spawn areas are treated as in <see cref="Route"/> (an avoided map can be a target,
    /// never a way through). Fills <paramref name="costs"/> (cleared first).</summary>
    /// <param name="dangerKey">When the danger predicate depends only on a key (e.g. the highest mob level we accept), the
    /// per-walk danger answers are kept per key: a full search tests every walk of every map, which is the slow part.</param>
    public void RouteCosts(int fromMap, double fx, double fy, Dictionary<int, double> costs, Func<int, bool>? avoid = null,
        Func<SpawnArea, bool>? dangerous = null, int dangerKey = int.MinValue)
    {
        lock (_gate) RouteCostsLocked(fromMap, fx, fy, costs, avoid, dangerous, dangerKey);
    }

    /// <summary>Route costs from a spot to every map, avoiding walks past hostile mobs above <paramref name="maxMobLevel"/>.
    /// Each walk's danger is one number - the highest hostile level it passes - computed once per walk for any level
    /// (<see cref="PrepareWalkLevels"/> fills them all off the tick).</summary>
    public void RouteCostsBelow(int fromMap, double fx, double fy, Dictionary<int, double> costs, Func<int, bool>? avoid, int maxMobLevel,
        Func<int, int> hostileLevel)
    {
        lock (_gate)
        {
            _walkLevelFn ??= hostileLevel;
            RouteCostsLocked(fromMap, fx, fy, costs, avoid, null, maxMobLevel, true);
        }
    }

    /// <summary>Fill the map-to-map cost table from every map (one search each; run it off the tick at host start): a
    /// planner pick on a map not asked before cost a full search on the tick (NextM, 'handins took 22 ms', 00:54).</summary>
    public void PrepareMapCosts()
    {
        int[] maps;
        lock (_gate) maps = _nodesByMap.Keys.ToArray();
        foreach (var m in maps) MapDistance(m, m == 0 ? 1 : 0);
    }

    /// <summary>Compute the highest hostile level along every walk (seconds; run it off the tick at host start).</summary>
    public void PrepareWalkLevels(Func<int, int> hostileLevel)
    {
        lock (_gate)
        {
            _walkLevelFn ??= hostileLevel;
            for (var u = 0; u < _nodes.Count; u++)
                for (var k = 0; k < _adj[u].Count; k++)
                {
                    var v = _adj[u][k].To;
                    if (_nodes[v].Map == _nodes[u].Map) WalkLevel(u, k, v);
                }
        }
    }

    // per node, per adjacency index: the highest hostile mob level near that walk (-1 none, int.MinValue not computed)
    private int[][]? _walkLevel;
    private Func<int, int>? _walkLevelFn;

    private int WalkLevel(int u, int k, int v)
    {
        if (_walkLevel is null || _walkLevel.Length != _nodes.Count) _walkLevel = new int[_nodes.Count][];
        var row = _walkLevel[u];
        if (row is null || row.Length != _adj[u].Count) { _walkLevel[u] = row = new int[_adj[u].Count]; Array.Fill(row, int.MinValue); }
        if (row[k] == int.MinValue)
        {
            var max = -1;
            double ax = _nodes[u].X, ay = _nodes[u].Y, bx = _nodes[v].X, by = _nodes[v].Y;
            foreach (var a in SpawnsOn(_nodes[v].Map))
            {
                var lv = _walkLevelFn!(a.MobId);
                if (lv <= max) continue;
                double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
                var t = l2 <= 0 ? 0 : Math.Clamp(((a.X - ax) * dx + (a.Y - ay) * dy) / l2, 0, 1);
                if (Dist(ax + t * dx, ay + t * dy, a.X, a.Y) < Math.Max(a.HalfW, a.HalfH) + 300) max = lv;
            }
            row[k] = max;
        }
        return row[k];
    }

    private void RouteCostsLocked(int fromMap, double fx, double fy, Dictionary<int, double> costs, Func<int, bool>? avoid,
        Func<SpawnArea, bool>? dangerous, int dangerKey = int.MinValue, bool byLevel = false)
    {
        costs.Clear();
        costs[fromMap] = 0;
        {
            if (!_nodesByMap.TryGetValue(fromMap, out var starts)) return;
            var n = _nodes.Count;
            var dist = new double[n];
            Array.Fill(dist, double.PositiveInfinity);
            var pq = new PriorityQueue<int, double>();
            foreach (var s in starts) { dist[s] = Dist(fx, fy, _nodes[s].X, _nodes[s].Y); pq.Enqueue(s, dist[s]); }
            while (pq.TryDequeue(out var u, out var du))
            {
                if (du > dist[u]) continue;
                var um = _nodes[u].Map;
                if (um != fromMap && !costs.ContainsKey(um)) costs[um] = du;
                // arrived on an avoided map: a target, never a way through
                if (avoid is not null && um != fromMap && avoid(um)) continue;
                var adj = _adj[u];
                for (var k = 0; k < adj.Count; k++)
                {
                    var (v, c, _) = adj[k];
                    var vm = _nodes[v].Map;
                    if (PortalClosed(u, v, AnyLevel)) continue;
                    if (vm == um && vm != fromMap)
                    {
                        if (byLevel && WalkLevel(u, k, v) > dangerKey) continue;
                        if (dangerous is not null && SegmentHitsDanger(vm, _nodes[u].X, _nodes[u].Y, _nodes[v].X, _nodes[v].Y, dangerous)) continue;
                    }
                    var nd = du + c;
                    if (nd < dist[v]) { dist[v] = nd; pq.Enqueue(v, nd); }
                }
            }
        }
    }

    /// <summary>Route cost between maps (cached per map pair, from the map's first node; -1 not connected, 0 same).</summary>
    public double MapDistance(int fromMap, int toMap)
    {
        if (fromMap == toMap) return 0;
        lock (_gate)
        {
            if (!_mapCostsDone.Contains(fromMap))
            {
                // one search from the map's first node answers every map at once (a cold cache asked map by map was one
                // Dijkstra per pair: tens of ms in a planner pick)
                var start = _nodesByMap.TryGetValue(fromMap, out var l) && l.Count > 0 ? _nodes[l[0]] : default;
                var costs = new Dictionary<int, double>();
                RouteCostsLocked(fromMap, start.X, start.Y, costs, null, null);
                foreach (var (m, c) in costs) _mapCost[(fromMap, m)] = c;
                _mapCostsDone.Add(fromMap);
            }
            return _mapCost.TryGetValue((fromMap, toMap), out var cost) ? cost : -1;
        }
    }
}
