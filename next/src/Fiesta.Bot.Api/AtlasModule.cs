using Fiesta.Bot.Agent;
using Fiesta.Bot.Services;
using Fiesta.Bot.Services.Logging;

namespace Fiesta.Bot.Api;

/// <summary>Lua module `atlas`: where things are in the world, from the client's own tables (NPC spots, mob spawn
/// areas, the gate graph) plus the gates bots have learned. Map arguments and results are map names.</summary>
[LuaModule("atlas")]
public sealed partial class AtlasModule(AgentContext ctx) : ApiModule(ctx)
{
    private WorldState W => Ctx.World;

    // route cost from here to a spot (same map: straight line; other map: the gate route; +inf unreachable)
    private double CostTo(int map, double x, double y)
    {
        var (px, py) = W.Self.Pos;
        if (map == W.Map.MapId) return MoveController.Dist(px, py, x, y);
        var d = Ctx.Atlas.MapDistance(W.Map.MapId, map);
        return d < 0 ? double.PositiveInfinity : d + 1;
    }

    private string MapName(int id) => Ctx.Data.Map(id)?.MapName ?? "";
    // a spot on or by its map's walkable ground (Fiesta.Bot.Agent.SurveyLearner.OnMapTiles); true while the map's walkability is not loaded
    private bool OnWalkable(int mapId, double x, double y)
    {
        if ((Ctx.Nav as NavService)?.Layer(MapName(mapId)) is not { } l) return true;
        var (tx, ty) = BlockLayer.ToTile(x, y);
        return PathSearch.Snap((a, b) => !l.Blocked(a, b), ref tx, ref ty, Fiesta.Bot.Agent.SurveyLearner.OnMapTiles);
    }

    // Sightings only count where we can walk to: the walkable ground connected to the map's arrival (its regen point), or
    // to where we stand (here) - a mob seen across a wall or water on ground no path reaches makes no hunt area. Null
    // (keep all): no walkability for the map or no reference point on it.
    private Func<double, double, bool>? Walkable(int mapId, string map, bool here = false)
    {
        var mesh = Ctx.Nav.Mesh(map);
        if (mesh is null) return null;
        var (rx, ry) = here ? W.Self.Pos : Ctx.Atlas.Regen(mapId) is { } r ? r : (-1, -1);
        if (rx < 0) return null;
        var (tx, ty) = BlockLayer.ToTile(rx, ry);
        var reg = mesh.RegionAt(tx, ty);
        if (reg < 0) return null;
        var comp = mesh.Component[reg];
        return (x, y) =>
        {
            var (px, py) = BlockLayer.ToTile(x, y);
            var g = mesh.RegionAt(px, py);
            return g >= 0 && mesh.Component[g] == comp;
        };
    }

    // CostTo for another map (the gate distance; +inf unreachable): it does not depend on the spot
    private double HopCost(int map)
    {
        if (map == W.Map.MapId) return 0;
        var d = Ctx.Atlas.MapDistance(W.Map.MapId, map);
        return d < 0 ? double.PositiveInfinity : d + 1;
    }

    /// <summary>Where an NPC (MobInfo id) stands, the reachable spot nearest by route ("" when unknown or unreachable).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y) NpcSpot(int npcId)
    {
        MapSpot? best = null; var bc = double.PositiveInfinity;
        foreach (var s in Ctx.Atlas.NpcSpots(npcId))
        {
            // (not a spot off its map's walkable ground: a sighting recorded under the wrong map at a map change - Eld's NPC
            // 112 on Linkfield01 at its Eld spot sent L1Archer's hand-in trip to ground no path reaches, 21:36-21:38)
            if (!OnWalkable(s.MapId, s.X, s.Y)) continue;
            var c = CostTo(s.MapId, s.X, s.Y); if (c < bc) { bc = c; best = s; }
        }
        return best is { } b ? (MapName(b.MapId), b.X, b.Y) : ("", -1, -1);
    }

    /// <summary>A map's regen point (MapInfo), where a traveller to the map can aim; (-1, -1) unknown.</summary>
    [LuaFn] public (double X, double Y) RegenPoint(string map) => Ctx.Data.Map(map) is { } m && Ctx.Atlas.Regen(m.Id) is { } r ? r : (-1, -1);

    /// <summary>Where a mob spawns, the reachable area nearest by route: map, centre, radius ("" when unknown).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y, double R) MobSpot(int mobId)
    {
        // answered once per mob for MobSpotCacheMs on one map: every swept map's sightings are filtered and clustered and each
        // candidate priced by route, 4-6 ms a call (up to 94 ms) - the planner asks for the same mobs many times a pass, ran
        // its quest layer over budget three ticks in a row and restarted it (NextA 11:30:46-48, all bots several times an hour)
        // (5 s still left six 4-6 ms misses in 2.5 min on NextA, 11:39-11:42: a plan pass prices ~30 mobs; the survey changes
        // over minutes and a map change asks again)
        // (kept across a map change for its time: the nearest area by route may be a minute stale after one, which the plan's
        // pricing bears - asked afresh on every map change, NextA, at level 45 with ~30 quests to price and a map change every
        // few minutes, ran its quest layer over budget 12 times in 35 min and halted it twice, 17:13-17:47)
        if (_mobSpot.TryGetValue(mobId, out var hit) && Ctx.Now - hit.At <= MobSpotCacheMs) return hit.Spot;
        var spot = MobSpotNow(mobId);
        _mobSpot[mobId] = (spot, W.Map.MapId, Ctx.Now);
        return spot;
    }
    private readonly Dictionary<int, ((string Map, double X, double Y, double R) Spot, int MapId, long At)> _mobSpot = new();
    private const long MobSpotCacheMs = 60000;

    private (string Map, double X, double Y, double R) MobSpotNow(int mobId)
    {
        // what bots have SEEN comes first once a map has been swept: an observed spawn area (the survey store) on the map
        // nearest by route, and when
        // the client's MobCoordinate disagrees (no data area on that map holds what was seen) that is said once
        (string Map, double X, double Y, double R)? seen = null; var sc = double.PositiveInfinity;
        // a gather node type whose yields nobody has seen is the search for an unknown item's source (QuestsModule.ScoutNode),
        // made on maps of our band: nearest by route, it sent L1Mage (lv 46) to the Roumen coast and EchoCave for quest 370 -
        // 30 min of no exp (20:01-20:29). A known yielder goes wherever it grows (a low flower stays a low map's)
        var scout = Ctx.Data.Mob(mobId) is { } nm && GameRules.GatherTypes.Contains(nm.Type)
            && Ctx.Knowledge is KnowledgeStore kk && !kk.DropsSeenFrom(mobId);
        if ((Ctx.Knowledge as KnowledgeStore)?.Survey is { } sv)
            foreach (var map in sv.Maps)
                if (sv.Of(map).CompletedUnixMs > 0 && Ctx.Data.Map(map) is { } mi && (!scout || QuestsModule.MapInBand(Ctx, mi.Id))
                    && sv.ObservedArea(map, mobId, Walkable(mi.Id, map)) is { } o)   // a swept map only: a passing sighting is not a spawn area
                {
                    var c = CostTo(mi.Id, o.X, o.Y);
                    if (c < sc) { sc = c; seen = (map, o.X, o.Y, Math.Max(o.R, 1)); }
                }
        if (seen is { } s)
        {
            var onMap = Ctx.Atlas.SpawnAreas(mobId).Where(a => MapName(a.MapId) == s.Map).ToList();
            if (!onMap.Any(a => Math.Abs(a.X - s.X) <= a.HalfW + s.R && Math.Abs(a.Y - s.Y) <= a.HalfH + s.R) && _saidConflict.Add((mobId, s.Map)))
                Ctx.Log.Log(Fiesta.Bot.Services.Logging.LogCategory.Nav, Fiesta.Bot.Services.Logging.LogLevel.Note, $"survey: mob {mobId} seen on {s.Map} around ({s.X:0},{s.Y:0}) r {s.R:0}, where the client's spawn data has {(onMap.Count == 0 ? "no area for it" : $"{onMap.Count} area(s) elsewhere")}: using what was seen");
            return s;
        }
        SpawnArea? best = null; var bc = double.PositiveInfinity;
        foreach (var a in Ctx.Atlas.SpawnAreas(mobId))
        {
            // (... and only where a bot has seen it, as the search took it: the type seen on one map, its client area on another
            // sent NextA and L1Sentinel3 round eight 'never seen here' ring spots on EldSleep01 for node 5314, 20:33-20:41)
            if (scout && (!QuestsModule.MapInBand(Ctx, a.MapId)
                || (Ctx.Knowledge as KnowledgeStore)?.Survey is not { } svs || !svs.EverSeen(MapName(a.MapId), mobId))) continue;
            if (EmptyArea(a, mobId)) continue;
            var c = CostTo(a.MapId, a.X, a.Y); if (c < bc) { bc = c; best = a; }
        }
        return best is { } b ? (MapName(b.MapId), b.X, b.Y, Math.Max(100, b.Extent)) : ("", -1, -1, -1);
    }
    private readonly HashSet<(int, string)> _saidConflict = new();

    // a client spawn area bots watched long enough without the mob (SurveyStore.WatchedEmpty): skipped, said once.
    // ... and every area of a type on a map where no bot ever saw it, once the map was swept end to end or one of its areas
    // there was watched empty: the client's data lists areas the type does not field. One area at a time, L1Archer walked
    // seven MarloneArcher areas of EldGbl02 in 10 min, each watched 3 respawn times, no fight (06:27-06:37)
    // (the type-wide rules only for grinds: a quest's mob may be spawned by the quest itself and never seen before it is)
    private bool EmptyArea(SpawnArea a, int mobId, bool typeWide = false)
    {
        if ((Ctx.Knowledge as KnowledgeStore)?.Survey is not { } sv) return false;
        var map = MapName(a.MapId);
        if (string.IsNullOrEmpty(map)) return false;
        string? why = null;
        if (sv.WatchedEmpty(map, mobId, a.X, a.Y, Math.Max(a.HalfW, a.HalfH)))
            why = $"was watched empty for {SurveyStore.StaleRespawns} respawn times";
        else if (typeWide && !sv.EverSeen(map, mobId))
        {
            if (sv.Swept(map)) why = "is on a map swept end to end where it was never seen";
            else
                foreach (var o in Ctx.Atlas.SpawnAreas(mobId))
                    if (o.MapId == a.MapId && (o.X != a.X || o.Y != a.Y) && sv.WatchedEmpty(map, mobId, o.X, o.Y, Math.Max(o.HalfW, o.HalfH)))
                    { why = $"is on a map where it was never seen and its area at ({o.X:0},{o.Y:0}) was watched empty"; break; }
        }
        if (why is null) return false;
        if (_saidEmpty.Add((mobId, map, (int)a.X, (int)a.Y)))
            Ctx.Log.Log(Fiesta.Bot.Services.Logging.LogCategory.Nav, Fiesta.Bot.Services.Logging.LogLevel.Note, $"survey: mob {mobId}'s spawn area on {map} at ({a.X:0},{a.Y:0}) {why}: not picked until it is seen there again");
        return true;
    }
    private readonly HashSet<(int, string, int, int)> _saidEmpty = new();

    /// <summary>The k-th spot (0-based, the most seen first) where a mob has been seen on the map we are on: centre and how
    /// many sightings; (-1, -1, 0) past the last. The hunt walks them nearest-first when its mob is not in view.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y, int N) MobPoint(int mobId, int k)
    {
        var map = W.Map.MapName;
        if (k == 0 || _spots is null || _spotsKey != (map, mobId) || Ctx.Now - _spotsAt > SpotsCacheMs)
        {
            _spots = (Ctx.Knowledge as KnowledgeStore)?.Survey is { } sv && !string.IsNullOrEmpty(map) ? sv.Spots(map, mobId, Walkable(W.Map.MapId, map, here: true)) : new();
            _spotsKey = (map, mobId); _spotsAt = Ctx.Now;
        }
        return k >= 0 && k < _spots.Count ? _spots[k] : (-1, -1, 0);
    }
    /// <summary>A mob's measured respawn time (ms) on the map we are on, else elsewhere, else any mob's; -1 unmeasured. The
    /// hunt keeps a visited spot off its walk this long.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public double RespawnMs(int mobId) =>
        (Ctx.Knowledge as KnowledgeStore)?.Survey is { } sv && !string.IsNullOrEmpty(W.Map.MapName) ? sv.RespawnMs(W.Map.MapName, mobId) : -1;
    private List<(double X, double Y, int N)>? _spots; private (string, int) _spotsKey; private long _spotsAt;
    private const long SpotsCacheMs = 5000;

    /// <summary>The danger learned at a hunt area, in deaths for this bot: the danger marks (deaths and fights that took
    /// most of our HP) left by mobs above our level within the area plus their radius, each weighed as routes weigh it for us now (a death 1, a
    /// survived fight its HP share / 2, more with more mobs on us, halving per level gained, less with more max HP or
    /// speed). The planner prices a quest's spot with it, so a spot that keeps killing us scores lower by itself and
    /// comes back as we outgrow it: NextA kept picking q454 on Sand Hill where lv-34 DesertWolves ran at it four at a
    /// time (operator: an automatic system should deprioritise such quests).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public double Danger(string map, double x, double y, double r)
    {
        if (Ctx.Data.Map(map ?? "") is not { } mi) return 0;
        var lv = W.Self.Level; var hp = W.Self.MaxHp; var sp = W.Self.RunSpeed;
        double sum = 0, reach = r + WorldAtlas.MarkRadius;
        // ... its marks out to the arrival (TravelProcedure.ArrivalRadius): a death there counts for the work whichever way we
        // come, and the route's price leaves it out (TravelProcedure.AtArrival)
        var markReach = Math.Max(reach, TravelProcedure.ArrivalRadius);
        // ... read PER VISIT: the marks over the work visits that reached the area (WorldAtlas.VisitsNear, faded alike) - a
        // spot bots worked twenty times with one death is not one worked once (every dense pick read 'spot 1.00', 02:28)
        var visits = Math.Max(1, Ctx.Atlas.VisitsNear(mi.Id, x, y, markReach, SystemClock.UnixMs(Ctx.Now), lv));
        foreach (var m in Ctx.Atlas.MarksOn(mi.Id))
            // only what mobs above us did: deaths to level-appropriate mobs are combat bugs to fix, never a reason to leave
            // the spot (operator rule) - priced, they cut NextM's in-band RouTemDn02 hunt to an 8 exp/s pick. 'Above us' is
            // a higher level OR a type on us that beats us one on one (Burst.OneOnOne; operator 2026-12-01)
            if (MoveController.Dist(m.X, m.Y, x, y) <= markReach && (m.MobLevel > lv || BeatsUs(m.Mobs)))
                sum += TravelProcedure.MarkWeight(m, lv, hp, sp, SystemClock.UnixMs(Ctx.Now)) / TravelProcedure.MarkCost / 2;
        // ... at most one death for one pick: a death sends the work back to the plan, which prices the spot again (and a
        // hunt that ends in a death or a flight counts against its quest at that level). The marks are kept per map for
        // every bot and summed, so a spot many bots used read as tens of deaths for a single visit - L1Mage's quests in
        // the Roumen fields at 15-39 'deaths priced in' each lost to a 0.31 exp/s grind (15:59; NextM alone left 90 death
        // marks on RouVal02)
        // ... and before (or beside) any mark, the spot's own mobs: the share of the hostile spawns within reach (client spawn
        // data) whose type beats us one on one (Burst.OneOnOne - what that type did to us anywhere, its level band's prior
        // when never met), worth one visit and faded by the visits made since. Priced by marks alone, L1Archer (lv 44) took
        // quest 1144 at GblDn01 'spot 0.28' among D_Goblins (126 dps, kill it in 8 s) and a D_GoblinMage (198 dps) it had
        // measured before, and died there (08:00:19-08:06:42; CLAUDE.md: estimate a certain death from what those mob types
        // did to us elsewhere, before trying)
        var (share, chance, _) = StrongShare(mi.Id, x, y, reach);
        var prior = Math.Max(share, chance) / (1 + Ctx.Atlas.VisitsNear(mi.Id, x, y, reach, SystemClock.UnixMs(Ctx.Now), lv));
        return Math.Min(MaxDangerPerPick, Math.Max(sum / visits, prior));
    }

    /// <summary>Of the hostile spawn areas within r of (x,y) whose mobs would notice us, the share whose type beats us one
    /// on one (Burst.OneOnOne), the chance a visit there dies to one of them, and the strongest such type (-1 none): the
    /// planner's danger prior for a spot (Danger) and its log line (SpawnStrength).
    /// The chance: a visit meets every such area within reach, and a meeting with a type ends in our death as often as our
    /// fights with it did (its deaths over its kills, fights left and deaths, one pseudo-count added); a type never fought
    /// takes the pooled rate of the strong types here that were. Read as the share alone, GblDn01 (D_GiantGobleKing, D_WereBear,
    /// D_GoblinMage ...) priced 'spot 0.40' for L1Archer, which died there on its first visit, as L1Cleric had three times
    /// (2026-12-02 14:29-15:30).</summary>
    private (double Share, double Chance, int Mob) StrongShare(int mapId, double x, double y, double r)
    {
        var lv = W.Self.Level; double strong = 0, all = 0; int top = -1; double topRatio = 0;
        // the strong areas' types (one entry per area, bounded by the map's spawn list) and the pooled record of those met
        _strongIds.Clear(); _areaIds.Clear(); double poolDeaths = 0, poolMeets = 0;
        void Count(int mobId)
        {
            if (Ctx.Data.Mob(mobId) is not { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } am || GameRules.GatherTypes.Contains(am.Type)) return;
            if (am.Level + GameRules.MobIgnoresLevelGap < lv) return;   // it would not notice us
            all++;
            var o = Fiesta.Bot.Api.Burst.OneOnOne(Ctx, mobId);
            if (!o.Stronger) return;
            strong++;
            _strongIds.Add(mobId);
            var ratio = o.TtdS > 0 ? o.TtkS / o.TtdS : double.PositiveInfinity;
            if (top < 0 || ratio > topRatio) { top = mobId; topRatio = ratio; }
        }
        foreach (var a in Ctx.Atlas.SpawnsOn(mapId))
        {
            if (MoveController.Dist(a.X, a.Y, x, y) - Math.Max(a.HalfW, a.HalfH) > r) continue;
            _areaIds.Add(a.MobId);
            Count(a.MobId);
        }
        // ... and the types bots have SEEN within reach (the host-wide survey) that no spawn area places there: the roamers.
        // Counted from spawn areas alone, a WereBearFighter (lv 46, beats L1Joker one on one, keeps pace) roaming EldGbl01's
        // goblin camp priced nothing until it had driven L1Joker off and killed it (06:39), and a KaraTempler and SeniorTorturers
        // roaming EldPri01's quest areas killed L1Cleric three times in an hour (08:03-09:00)
        if ((Ctx.Knowledge as KnowledgeStore)?.Survey is { } sv && Ctx.Data.Map(mapId) is { } smi)
        {
            _seen.Clear();
            sv.TypesSeenNear(smi.MapName, x, y, r, _seen);
            foreach (var id in _seen)
                if (_areaIds.Add(id)) Count(id);
        }
        // (each type's deaths fade as the danger marks do, from the last one counted against it: counted whole, L1Mage's
        // WereBearFighter deaths kept EldGbl01's goblin camps priced 0.3-0.7 deaths a visit for the rest of its level and it
        // ground lv-35 mobs for 2 exp/s instead, 13:45-15:40)
        var unixNow = SystemClock.UnixMs(Ctx.Now);
        foreach (var id in _strongIds)
        {
            var c = W.Economy.Mob(id);
            poolDeaths += c.Deaths * W.Economy.DeathFade(id, unixNow, WorldAtlas.DangerHalfLifeMs); poolMeets += c.Kills + c.Abandons + c.Deaths;
        }
        var survive = 1.0;
        if (poolMeets > 0)
            foreach (var id in _strongIds)
            {
                var c = W.Economy.Mob(id);
                var meets = c.Kills + c.Abandons + c.Deaths;
                var q = meets > 0 ? c.Deaths * W.Economy.DeathFade(id, unixNow, WorldAtlas.DangerHalfLifeMs) / (meets + 1.0) : poolDeaths / (poolMeets + 1.0);
                survive *= 1 - Math.Clamp(q, 0, 1);
            }
        return (all > 0 ? strong / all : 0, 1 - survive, top);
    }
    private readonly List<int> _strongIds = new();
    private readonly HashSet<int> _areaIds = new();
    private readonly List<int> _seen = new();

    /// <summary>The spot's danger prior for the log: the share of the hostile spawns within r that beat us one on one, and
    /// the strongest of them (-1, "" none).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok, Alloc = Alloc.LuaString)]
    public (double Share, int Mob, string Name) SpawnStrength(string map, double x, double y, double r)
    {
        if (Ctx.Data.Map(map ?? "") is not { } mi) return (0, -1, "");
        var (sh, _, mob) = StrongShare(mi.Id, x, y, r + WorldAtlas.MarkRadius);
        return (sh, mob, mob >= 0 ? Ctx.Data.Mob(mob)?.Name ?? "" : "");
    }
    /// <summary>Our work reached its spot (a hunt or grind pick, once per pick): counted for the spot's danger per visit.</summary>
    [LuaFn] public bool Visit(string map, double x, double y)
    {
        if (Ctx.Data.Map(map ?? "") is not { } mi) return false;
        Ctx.Atlas.AddVisit(mi.Id, x, y, SystemClock.UnixMs(Ctx.Now), W.Self.Level);
        return true;
    }
    /// <summary>The work visits (faded) that reached within r of a spot.</summary>
    [LuaFn] public double VisitsNear(string map, double x, double y, double r)
        => Ctx.Data.Map(map ?? "") is { } mi ? Ctx.Atlas.VisitsNear(mi.Id, x, y, r, SystemClock.UnixMs(Ctx.Now), W.Self.Level) : 0;
    /// <summary>The most deaths one pick of a spot can cost before the plan prices it again: one.</summary>
    public const double MaxDangerPerPick = 1.0;
    private bool BeatsUs(int[]? mobs)
    {
        if (mobs is null) return false;
        foreach (var t in mobs) if (Fiesta.Bot.Api.Burst.OneOnOne(Ctx, t).Stronger) return true;
        return false;
    }

    /// <summary>A grind spot for a level band: the spawn area of hostile mobs with level in [minLv, maxLv] that has the
    /// most such areas on its map nearby, weighed against the route to it. Returns map, centre, radius, mob id.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y, double R, int MobId) GrindSpot(int minLv, int maxLv)
    {
        // every spawn area of every map with a density count each: answers are kept per (here, band) for 30 s
        Grind(minLv, maxLv);
        return _grind;
    }

    /// <summary>The band's mob types by their best spot's score (density, danger, what a pull wakes, the walk), best first,
    /// at most <see cref="GrindTypesMax"/>: the plan prices each by our own record of the type when the best spot's type
    /// does not pay. One pick per band judged the whole band: L1Cleric's (lv 30) was the ArchMageBook it keeps fleeing
    /// ('-272 exp a kill net in 100.8 s'), and it dropped two bands to lv-18 MaraSailors at 0.14 exp/s (20:58).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.Iterator)]
    public LuaIter GrindTypes(int minLv, int maxLv)
    {
        Grind(minLv, maxLv);
        var s = Ctx.Scratch(GrindTypesMax); var n = 0;
        foreach (var (mob, _) in _grindTypes) if (n < s.Length) s[n++] = mob;
        return ApiScope.Iter(s[..n]);
    }
    /// <summary>A type's best grind spot in the band (as <see cref="GrindTypes"/> ranks them): map, centre, radius, mob id
    /// ("" when the type has no spot there).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y, double R, int MobId) GrindSpotFor(int minLv, int maxLv, int mobId)
    {
        Grind(minLv, maxLv);
        // (every type of the band, not only the four GrindTypes ranks: the plan also prices the types it has worked - Urg's
        // mob 331, a kill every 12 s for NextA, fell out of its lv-54-60 band's four and was never priced, 12:52)
        return _grindSpots.TryGetValue(mobId, out var spot) ? spot : ("", -1, -1, -1, -1);
    }
    /// <summary>How many of a band's types the plan may price (bot behaviour: each costs a walk and a kill estimate).</summary>
    public const int GrindTypesMax = 4;
    /// <summary>The band's best spot of a mob type (the one <see cref="GrindSpotFor"/> answers): its density n (the spawns the
    /// scan counted in it) and the type's measured respawn time there (ms; the type's elsewhere, else every type's; -1 none).
    /// (0, -1) when the band has no spot of it. A spot of one Stonie read a kill every 7 s from L1Archer's search overhead on
    /// dense Linkfield02, 107 exp/s, and sent it through lv-76-78 mobs on EldSleep01 to die (20:05:30-20:06:21).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public (int N, double RespawnMs) SpotCapacity(int minLv, int maxLv, int mobId)
    {
        Grind(minLv, maxLv);
        if (!_grindSpots.TryGetValue(mobId, out var spot)) return (0, -1);
        var n = 0;
        foreach (var r in _grindAll) if (r.Mob == mobId && r.Map == spot.Map) { n = r.N; break; }
        var ms = (Ctx.Knowledge as KnowledgeStore)?.Survey is { } sv && !string.IsNullOrEmpty(spot.Map) ? sv.RespawnMs(spot.Map, mobId) : -1;
        return (n, ms);
    }

    /// <summary>Every type of the band by its best spot's score, best first, with the score's parts (density n, danger,
    /// joiners j, walk): which types the plan never prices and why. NextA (lv 61) was sent to grind a dense lv-58 Pri spot
    /// while Urg's band types (Orc, Pinky, OrcHunter) never reached the four priced (2026-12-02 23:05).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public string GrindReport(int minLv, int maxLv, int max = 12)
    {
        Grind(minLv, maxLv);
        var sb = new System.Text.StringBuilder();
        var k = 0;
        foreach (var r in _grindAll.OrderByDescending(r => r.Score))
        {
            if (k++ >= max) break;
            if (sb.Length > 0) sb.Append("; ");
            sb.Append($"mob {r.Mob} on {r.Map} score {r.Score:0.00} (n {r.N}, danger {r.Danger:0.00}, joiners {r.Joiners}, walk {r.Walk:0})");
        }
        // ... and the types none of whose areas were scanned, with why (areas: map avoided / watched empty / no route)
        foreach (var (mob, c) in _grindSkipped)
        {
            if (_grindAll.Exists(r => r.Mob == mob)) continue;
            if (sb.Length > 0) sb.Append("; ");
            sb.Append($"mob {mob} left out (areas: {c[0]} on an avoided map, {c[1]} watched empty, {c[2]} with no route)");
        }
        return sb.ToString();
    }
    private readonly List<(int Mob, string Map, double Score, int N, double Danger, int Joiners, double Walk)> _grindAll = new();
    // spawn areas of the band left out of the scan, per type: [map avoided, watched empty, no route]
    private readonly Dictionary<int, int[]> _grindSkipped = new();
    private void Skip(int mob, int why)
    {
        if (!_grindSkipped.TryGetValue(mob, out var c)) _grindSkipped[mob] = c = new int[3];
        c[why]++;
    }

    // the band's scan, kept per (here, band, maps avoided) for 30 s
    private void Grind(int minLv, int maxLv)
    {
        if (_grindKey == (W.Map.MapId, minLv, maxLv, Ctx.RefusedMaps.Count) && Ctx.Now - _grindAt < 30_000) return;
        _grindKey = (W.Map.MapId, minLv, maxLv, Ctx.RefusedMaps.Count); _grindAt = Ctx.Now;
        _grind = GrindSpotScan(minLv, maxLv);
    }
    private readonly List<(int Mob, (string Map, double X, double Y, double R, int MobId) Spot)> _grindTypes = new();
    private readonly Dictionary<int, (string Map, double X, double Y, double R, int MobId)> _grindSpots = new();
    private (int, int, int, int) _grindKey = (-1, -1, -1, -1);   // (here, band, maps avoided)
    private long _grindAt = long.MinValue / 2;
    private (string Map, double X, double Y, double R, int MobId) _grind;

    private (string Map, double X, double Y, double R, int MobId) GrindSpotScan(int minLv, int maxLv)
    {
        SpawnArea? best = null; var bestScore = double.NegativeInfinity;
        var byType = new Dictionary<int, (SpawnArea A, double Score)>();
        var parts = new Dictionary<int, (int N, double Danger, int Joiners, double Walk)>();
        var hood = HoodOf(Ctx.Atlas, Ctx.Data);
        _grindSkipped.Clear();
        foreach (var (a, n, i) in Candidates(minLv, maxLv))
        {
            if (Ctx.Refused(a.MapId)) { Skip(a.MobId, 0); continue; }
            if (EmptyArea(a, a.MobId, typeWide: true)) { Skip(a.MobId, 1); continue; }
            var route = a.MapId == W.Map.MapId ? 0 : Ctx.Atlas.MapDistance(W.Map.MapId, a.MapId);
            if (route < 0) { Skip(a.MobId, 2); continue; }
            var walk = a.MapId == W.Map.MapId ? MoveController.Dist(W.Self.Pos.X, W.Self.Pos.Y, a.X, a.Y) : route;
            // the danger learned there (deaths / big HP losses to mobs above our level, weighed for us now - as a quest's spot
            // is priced): each expected death halves the spot's worth. Density alone sent L1Cleric to grind in ValDn01's
            // dungeon, where it died at once (03:18:55 -> 03:20:21) and before (02:45)
            var danger = MapName(a.MapId) is { Length: > 0 } mn ? Danger(mn, a.X, a.Y, Math.Max(150, a.Extent)) : 0;
            // ... and what a lone pull there wakes: density counts the band's areas within 1500, and in a dungeon that
            // density is the packs - L1Cleric's band picked ValDn01 and it died ~30 times an hour there (1 % of lv 25 for
            // an hour) while L1Archer of the same band ground RouVal02's open field at 20-30k exp/h (06:30-07:35)
            var joiners = Joiners(hood, i);
            var score = n / (1 + danger) / (1 + joiners) - walk / 4000.0;
            if (score > bestScore) { bestScore = score; best = a; }
            if (!byType.TryGetValue(a.MobId, out var t) || score > t.Score)
            {
                byType[a.MobId] = (a, score);
                parts[a.MobId] = (n, danger, joiners, walk);
            }
        }
        _grindAll.Clear(); _grindSpots.Clear();
        foreach (var (mob, t) in byType)
        {
            var pp = parts[mob];
            _grindAll.Add((mob, MapName(t.A.MapId), t.Score, pp.N, pp.Danger, pp.Joiners, pp.Walk));
            _grindSpots[mob] = (MapName(t.A.MapId), t.A.X, t.A.Y, Math.Max(150, t.A.Extent), t.A.MobId);
        }
        _grindTypes.Clear();
        foreach (var (mob, t) in byType.OrderByDescending(kv => kv.Value.Score).Take(GrindTypesMax))
            _grindTypes.Add((mob, (MapName(t.A.MapId), t.A.X, t.A.Y, Math.Max(150, t.A.Extent), t.A.MobId)));
        return best is { } b ? (MapName(b.MapId), b.X, b.Y, Math.Max(150, b.Extent), b.MobId) : ("", -1, -1, -1, -1);
    }

    // how many spawn areas round area i would join a pull at its centre: types that notice us (not a gather object, their
    // level within MobIgnoresLevelGap of ours - as MobSight.Notices judges a live mob) whose sight (learned per type)
    // from their own area reaches it - its own kind in the next area too (a packmate comes to help a hit one).
    private int Joiners(Hood h, int i)
    {
        var a = h.Areas[i]; var lv = W.Self.Level; var c = 0;
        foreach (var j in h.Near[i])
        {
            if (j == i) continue;
            var b = h.Areas[j];
            if (Ctx.Data.Mob(b.MobId) is not { } m || GameRules.GatherTypes.Contains(m.Type) || m.Level + GameRules.MobIgnoresLevelGap < lv) continue;
            if (MoveController.Dist(a.X, a.Y, b.X, b.Y) <= MobSight.Detect(Ctx, b.MobId) + Math.Max(b.HalfW, b.HalfH)) c++;
        }
        return c;
    }

    // the spawn areas of a level band with their density (matching areas within 1500 on the same map): client data
    // only, shared by every bot. The neighbourhoods (which areas lie within 1500 of each hostile area) are computed once
    // per host - Prepare runs it at host start, off the tick - and a band then only counts its own neighbours.
    private sealed record Hood(SpawnArea[] Areas, int[] Level, int[][] Near);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<object, Hood> _hoods = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(object, int, int), (SpawnArea A, int N, int I)[]> _bands = new();

    /// <summary>Compute the spawn-area neighbourhoods of an atlas (seconds of work; call it off the tick at host start).</summary>
    public static void Prepare(WorldAtlas atlas, IClientData data)
    {
        HoodOf(atlas, data);
        atlas.PrepareMapCosts();
        atlas.PrepareWalkLevels(id => data.Mob(id) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi ? mi.Level : -1);
    }

    private static Hood HoodOf(WorldAtlas atlas, IClientData data) => _hoods.GetOrAdd(atlas, _ =>
    {
        var areas = new List<SpawnArea>(); var lv = new List<int>(); var near = new List<int[]>();
        foreach (var map in atlas.SpawnMaps)
        {
            if (data.Map(map) is not { IsInstance: false }) continue;
            var start = areas.Count;
            foreach (var x in atlas.SpawnsOn(map))
                if (data.Mob(x.MobId) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } m) { areas.Add(x); lv.Add(m.Level); }
            for (var i = start; i < areas.Count; i++)
            {
                var n = new List<int>();
                for (var j = start; j < areas.Count; j++)
                    if (MoveController.Dist(areas[j].X, areas[j].Y, areas[i].X, areas[i].Y) < 1500) n.Add(j);
                near.Add(n.ToArray());
            }
        }
        return new Hood(areas.ToArray(), lv.ToArray(), near.ToArray());
    });

    private (SpawnArea A, int N, int I)[] Candidates(int minLv, int maxLv) => _bands.GetOrAdd((Ctx.Atlas, minLv, maxLv), _ =>
    {
        var h = HoodOf(Ctx.Atlas, Ctx.Data);
        var list = new List<(SpawnArea, int, int)>();
        // only ordinary field mobs are ground (MobInfo GradeType 0; not a gather object): the band's level alone took a
        // boss-grade quest mob for a grind spot - L1Sentinel 'ground' Q_A_KaraTempler (lv 59, grade 4, 5,434 HP) on
        // EldPri01 at -273 exp/s and died to it 7 times (20:08-20:22)
        bool Grindable(int k) => Ctx.Data.Mob(h.Areas[k].MobId) is { GradeType: 0 } m && !GameRules.GatherTypes.Contains(m.Type);
        for (var i = 0; i < h.Areas.Length; i++)
        {
            if (h.Level[i] < minLv || h.Level[i] > maxLv || !Grindable(i)) continue;
            var n = 0;
            foreach (var j in h.Near[i]) if (h.Level[j] >= minLv && h.Level[j] <= maxLv && Grindable(j)) n++;
            list.Add((h.Areas[i], n, i));
        }
        return list.ToArray();
    });

    /// <summary>Avoid a map for this bot for a while (a death trap, a refusing gate): routes and grind spots skip it.</summary>
    [LuaFn] public bool Avoid(string map, int minutes)
    {
        if (Ctx.Data.Map(map) is not { } m) return false;
        Ctx.RefusedMaps[m.Id] = Ctx.Now + minutes * 60_000L;
        return true;
    }

    /// <summary>Is a map avoided for this bot now?</summary>
    [LuaFn] public bool Avoided(string map) => Ctx.Data.Map(map) is { } m && Ctx.Refused(m.Id);

    /// <summary>The nearest NPC (by route) whose learned role matches the mask (npc.SHOP / SOUL_STONE / SKILL / SMITH ...):
    /// map, x, y, npc id ("" none known).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y, int NpcId) ServiceSpot(int roleMask)
    {
        // asked by the upkeep's conditions every tick: the answer is kept per (role, here) until what it depends on changes -
        // the known NPCs, the maps refused to us, our level (the danger marks it weighs) - or ServiceCacheMs passes (our
        // spot on the map moves the nearest): a 10 s life re-priced ~2.2 ms of routes inside a 2 ms condition each time it
        // ran out, and L1Joker's upkeep layer restarted twice (stones / stonePrices, 02:55-02:59)
        var ver = (Ctx.Knowledge as Fiesta.Bot.Services.KnowledgeStore)?.NpcVersion ?? 0;
        var key = (roleMask, W.Map.MapId);
        var stamp = (ver, Ctx.RefusedMaps.Count, W.Self.Level);
        var has = _svc.TryGetValue(key, out var c);
        if (has && c.Stamp == stamp && Ctx.Now - c.At < ServiceCacheMs) return c.Spot;
        // ... stale: a new answer is priced in ONE job off the tick - every candidate's route, from a snapshot of what the
        // pricing reads (RoutePricer.Snapshot) - while the old answer stands (none known: nothing until it is in). Priced on
        // the tick, whole it cost 3-7 ms inside the upkeep's 2 ms conditions (L1Joker, L1Cleric, NextA's upkeep layers
        // restarted, 03:02-08:42), and even one route a tick took 6-26 ms on NextA and HALTED its upkeep layer (15:59:16)
        if (!_svcScan.TryGetValue(key, out var sc) || sc.Stamp != stamp || sc.Ticket.Value < 0)
        {
            if (sc is { Ticket.Value: >= 0 }) Ctx.Jobs.Forget(sc.Ticket);
            sc = new ServiceScan { Stamp = stamp };
            ServiceCandidatesOf(roleMask, sc);
            _svcScan[key] = sc;
            var cands = sc.Near.AsSpan(0, sc.Count).ToArray();
            var pricer = Fiesta.Bot.Agent.RoutePricer.Snapshot(Ctx);
            var atlas = Ctx.Atlas; var from = W.Map.MapId; var (px, py) = W.Self.Pos;
            sc.Ticket = Ctx.Jobs.Submit(Ctx.BotIndex, JobKind.TravelPlan, ct =>
            {
                (int Map, double X, double Y, int Id)? best = null; var bestCost = double.PositiveInfinity;
                foreach (var (_, map, x, y, id) in cands)
                {
                    if (ct.IsCancellationRequested) break;
                    var rc = Fiesta.Bot.Agent.TravelProcedure.RouteCost(pricer, atlas, from, px, py, map, x, y);
                    if (rc < bestCost) { bestCost = rc; best = (map, x, y, id); }
                }
                return best;
            }, (t, ok) => Ctx.PostJobDone(t, ok));
            // (the pool is saturated: asked again next tick, the old answer meanwhile)
            if (sc.Ticket.Value < 0) return has && c.Spot.NpcId >= 0 ? c.Spot : ("", -1, -1, -1);
        }
        if (!Ctx.Jobs.IsDone(sc.Ticket)) return has && c.Spot.NpcId >= 0 ? c.Spot : ("", -1, -1, -1);
        var res = Ctx.Jobs.Result(sc.Ticket);
        Ctx.Jobs.Forget(sc.Ticket);
        _svcScan.Remove(key);
        var spot = res is ValueTuple<int, double, double, int> b ? (MapName(b.Item1), b.Item2, b.Item3, b.Item4) : ("", -1, -1, -1);
        _svc[key] = (spot, Ctx.Now, stamp);
        return spot;
    }
    private readonly Dictionary<(int, int), ((string Map, double X, double Y, int NpcId) Spot, long At, (int, int, int) Stamp)> _svc = new();
    /// <summary>A service-spot answer being priced: the nearest candidates by map hops, priced one route a tick.</summary>
    private sealed class ServiceScan
    {
        public (int, int, int) Stamp;
        public readonly (double C, int Map, double X, double Y, int Id)[] Near = new (double, int, double, double, int)[ServiceCandidates];
        public int Count;
        public JobTicket Ticket = JobTicket.None;
    }
    private readonly Dictionary<(int, int), ServiceScan> _svcScan = new();
    /// <summary>How long a service-spot answer stands when nothing it depends on changed (bot behaviour).</summary>
    public const long ServiceCacheMs = 300_000;

    /// <summary>Is an NPC with a role in the mask known on the map we stand on (no trip to reach it; no route priced)?</summary>
    [LuaFn]
    public bool ServiceOnThisMap(int roleMask)
    {
        // stones.need asked serviceSpot for "on this map?" and paid its route pricing (8.8 ms, NextM 20:33) in a 2 ms
        // condition each time its 10 s answer ran out: the steady overruns at stones.planned/need, 19:40-20:20
        return !Ctx.Refused(W.Map.MapId) && Ctx.Knowledge.KnownNpc(roleMask, W.Map.MapId) is not null;
    }

    /// <summary>Is an NPC with a role in the mask known on a map we can reach (no route priced: whether to go at all, not
    /// where - <c>serviceSpot</c> prices the few nearest when the trip is made)?</summary>
    [LuaFn]
    public bool ServiceKnown(int roleMask)
    {
        // the upkeep asked serviceSpot of five roles in one condition: when their 10 s answers ran out together the call
        // priced ~20 routes and ran over its 2 ms (NextM, 'services.wantDiscover', every minute 18:37-19:06)
        if (Ctx.Knowledge is not Fiesta.Bot.Services.KnowledgeStore ks) return false;
        foreach (var (_, mask, map, x, y) in ks.KnownNpcs())
            if ((mask & roleMask) != 0 && !Ctx.Refused(map) && !double.IsPositiveInfinity(CostTo(map, x, y))) return true;
        return false;
    }
    /// <summary>How many of the nearest service NPCs (by map hops) are priced by their full route (bot behaviour: one
    /// route search each, every 10 s at most).</summary>
    public const int ServiceCandidates = 4;

    // the few nearest by map hops, to be priced as the trip will be (the walk from where we stand, the stronger spawns and the
    // danger marks on the way - TravelProcedure.RouteCost, one a tick): hops alone sent NextM through lv 32-37 spawns to a
    // healer one gate further than a safe one
    private void ServiceCandidatesOf(int roleMask, ServiceScan sc)
    {
        sc.Count = 0;
        if (Ctx.Knowledge is not Fiesta.Bot.Services.KnowledgeStore ks) return;
        var near = sc.Near.AsSpan();
        var nn = 0;
        foreach (var (id, mask, map, x, y) in ks.KnownNpcs())
        {
            if ((mask & roleMask) == 0 || Ctx.Refused(map)) continue;
            var c = CostTo(map, x, y);
            if (double.IsPositiveInfinity(c)) continue;
            int at;
            if (nn < near.Length) at = nn++;
            else if (c < near[^1].C) at = near.Length - 1;
            else continue;
            near[at] = (c, map, x, y, id);
            for (var i = at; i > 0 && near[i].C < near[i - 1].C; i--) (near[i], near[i - 1]) = (near[i - 1], near[i]);
        }
        sc.Count = nn;
    }

    /// <summary>Every known NPC with a role in the mask, nearest by route first (npc ids; maps refused to us left out).
    /// The spot of one: <c>atlas.serviceSpotOf(id)</c>.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.Iterator)]
    public LuaIter ServiceNpcs(int roleMask)
    {
        var s = Ctx.Scratch(256); var n = 0;
        if (Ctx.Knowledge is Fiesta.Bot.Services.KnowledgeStore ks)
        {
            var list = new List<(double C, int Id)>();
            foreach (var (id, mask, map, x, y) in ks.KnownNpcs())
                if ((mask & roleMask) != 0 && !Ctx.Refused(map)) list.Add((CostTo(map, x, y), id));
            list.Sort((a, b) => a.C.CompareTo(b.C));
            foreach (var (_, id) in list) if (n < s.Length) s[n++] = id;
        }
        return ApiScope.Iter(s[..n]);
    }

    /// <summary>Where a known service NPC stands (its learned spot): map, x, y ("" unknown).</summary>
    [LuaFn(Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y) ServiceSpotOf(int npcId)
    {
        if (Ctx.Knowledge is Fiesta.Bot.Services.KnowledgeStore ks)
            foreach (var (id, _, map, x, y) in ks.KnownNpcs()) if (id == npcId && !Ctx.Refused(map)) return (MapName(map), x, y);
        return ("", -1, -1);
    }

    /// <summary>NPCs whose role nobody has learned (no window opened at them yet) standing in towns (maps without a
    /// hostile spawn) or on the map we stand on (a town among fields, as Uruga), nearest by route first; each once. A player looking for a service none of the known NPCs offers
    /// (the new class's skill master after a promotion) walks the towns and asks the NPCs it has not asked yet.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.Iterator)]
    public LuaIter UnprobedNpcs()
    {
        // kept per (here, maps avoided, NPCs learned) for 30 s: a scan prices the route to every town (up to 40 ms cold) and the
        // upkeep's 2 ms conditions ask it - L1Archer's upkeep layer restarted on one 39.9 ms call (21:18:59)
        var nv = (Ctx.Knowledge as Fiesta.Bot.Services.KnowledgeStore)?.NpcVersion ?? 0;
        if (_unprobedKey == (W.Map.MapId, Ctx.RefusedMaps.Count, nv) && Ctx.Now - _unprobedAt < 30_000)
            return ApiScope.Iter(_unprobed.AsSpan());
        var s = Ctx.Scratch(256); var n = 0;
        var best = new Dictionary<int, double>();
        // each map is judged once (a town: no hostile spawn; the gate distance to it): per spot, the atlas lookups took
        // its lock once per NPC in the world and the scan cost 15-18 ms (NextA 20:37-21:23)
        var town = new Dictionary<int, double>();
        foreach (var (id, spot) in Ctx.Atlas.AllNpcSpots())
        {
            if (Ctx.Knowledge.NpcProbed(id)) continue;   // a role learned, or probed by any bot with no shop
            if (!town.TryGetValue(spot.MapId, out var hop))
                town[spot.MapId] = hop = Ctx.Refused(spot.MapId) || Ctx.Atlas.EasiestMobLevel(spot.MapId, Hostile) >= 0 ? double.NaN : HopCost(spot.MapId);
            // ... and the NPCs of the map we stand on, a town among fields or not: Uruga's town shares its map (Urg) with fields
            // of Orcs and Pinkies, so none of its NPCs counted, and NextA (Warrior since 23:01) stood in Uruga without asking
            // anyone while the only seller of its class's books stood there (23:49-23:52)
            if (double.IsNaN(hop) && (spot.MapId != W.Map.MapId || Ctx.Refused(spot.MapId))) continue;
            if (Ctx.Data.Mob(id) is { IsNpc: false }) continue;
            var c = spot.MapId == W.Map.MapId ? CostTo(spot.MapId, spot.X, spot.Y) : hop;
            if (double.IsFinite(c) && (!best.TryGetValue(id, out var o) || c < o)) best[id] = c;
        }
        foreach (var (id, _) in best.OrderBy(kv => kv.Value)) if (n < s.Length) s[n++] = id;
        _unprobed = s[..n].ToArray(); _unprobedKey = (W.Map.MapId, Ctx.RefusedMaps.Count, nv); _unprobedAt = Ctx.Now;
        return ApiScope.Iter(s[..n]);
    }
    private int[] _unprobed = [];
    private (int, int, int) _unprobedKey = (-1, -1, -1);
    private long _unprobedAt = long.MinValue / 2;

    /// <summary>Role bits of the shops that sell items (the item and the weapon windows).</summary>
    public const int ItemShopRoles = (int)(Fiesta.Bot.Api.NpcRole.Shop | Fiesta.Bot.Api.NpcRole.Smith);
    /// <summary>Merchants whose window is known to sell items but whose list nobody has read (the role was learned
    /// before the lists were kept, or from another bot's visit), standing in towns, nearest by route first. A player
    /// looking for something no list it read has (a mount it can pay for) asks the merchants it has not browsed: Rou's
    /// item merchant sells a 500-cen wooden horse that NextA never saw, its role known and its list never read.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.Iterator)]
    public LuaIter UnreadShops()
    {
        var s = Ctx.Scratch(256); var n = 0;
        if (Ctx.Knowledge is not Fiesta.Bot.Services.KnowledgeStore ks) return ApiScope.Iter(s[..0]);
        var best = new Dictionary<int, double>();
        foreach (var (id, spot) in Ctx.Atlas.AllNpcSpots())
        {
            if ((Ctx.Knowledge.NpcRole(id) & ItemShopRoles) == 0 || ks.ShopRead(id) || Ctx.Refused(spot.MapId) || Ctx.Atlas.EasiestMobLevel(spot.MapId, Hostile) >= 0) continue;
            var c = CostTo(spot.MapId, spot.X, spot.Y);
            if (double.IsFinite(c) && (!best.TryGetValue(id, out var o) || c < o)) best[id] = c;
        }
        foreach (var (id, _) in best.OrderBy(kv => kv.Value)) if (n < s.Length) s[n++] = id;
        return ApiScope.Iter(s[..n]);
    }
    /// <summary>Has anyone read the NPC's shop list?</summary>
    [LuaFn] public bool ShopRead(int npcId) => Ctx.Knowledge is Fiesta.Bot.Services.KnowledgeStore ks && ks.ShopRead(npcId);

    /// <summary>Has any bot of the host probed the NPC (a role learned, or its menu answered with no shop)?</summary>
    [LuaFn] public bool NpcProbed(int npcId) => Ctx.Knowledge.NpcProbed(npcId);
    /// <summary>Learned role mask of an NPC id (0 = not probed or no shop).</summary>
    [LuaFn] public int NpcRole(int npcId) => Ctx.Knowledge.NpcRole(npcId);

    /// <summary>A mob's level from MobInfo (-1 unknown).</summary>
    [LuaFn] public int MobLevel(int mobId) => Ctx.Data.Mob(mobId)?.Level ?? -1;
    /// <summary>A mob type's max HP from MobInfo (-1 unknown): the planner prices a type it never killed by it (a flat
    /// average kill time priced NextA's Werewolf Robo, 17,297 HP, like its usual 1-2k HP kills - EldCem02 08:19-08:23).</summary>
    [LuaFn] public double MobMaxHp(int mobId) => Ctx.Data.Mob(mobId)?.MaxHp ?? -1;

    /// <summary>Gate hops from here to a map (-1 no known route, 0 on it).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public int Hops(string map)
    {
        if (Ctx.Data.Map(map) is not { } m) return -1;
        var (px, py) = W.Self.Pos;
        return Ctx.Atlas.Route(W.Map.MapId, px, py, m.Id) is { } r ? r.Hops.Count : -1;
    }

    /// <summary>The way out of this map nearest by walking (WorldAtlas.ExitHop): the map its gate leads to, the gate's spot
    /// and the walk; ("", -1, -1, -1) none known. Maps the bot refuses are left out. A flight in the saddle from a train it
    /// outruns rides out through it: in PriDn01 L1Cleric's flight steps stayed inside ~1,000 u among nine mobs for 34 s - no
    /// gate in view, every step 'away (no clear spot)' - until one led into six of them, dead from full HP (05:57:45).
    /// (Kept for the map and a 250 u cell: a flight asks at every step.)
    /// <paramref name="maxLevel"/>: maps whose easiest hostile mob is above it are no way out (-1 any); <paramref name="notTo"/>:
    /// a map not to leave for (the one we just fled). The nearest exit of EldPriDn01 led on into EldPriDn02, above L1Sentinel3's
    /// band, and the flight gave the ride out up instead of taking the next one (09:47:12).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached, Alloc = Alloc.LuaString)]
    public (string Map, double X, double Y, double Walk) ExitGate(int maxLevel = -1, string? notTo = null)
    {
        var (px, py) = W.Self.Pos;
        var notId = notTo is { Length: > 0 } && Ctx.Data.Map(notTo) is { } nm ? nm.Id : -1;
        var key = (W.Map.MapId, (int)(px / 250), (int)(py / 250), maxLevel, notId);
        if (_exitKey == key) return _exit;
        _exitKey = key;
        var hop = Ctx.Atlas.ExitHop(W.Map.MapId, px, py,
            m => Ctx.Refused(m) || m == notId || (maxLevel >= 0 && Ctx.Atlas.EasiestMobLevel(m, Hostile) > maxLevel));
        _exit = hop is { } e && Ctx.Data.Map(e.To) is { } m ? (m.MapName, e.X, e.Y, e.Walk) : ("", -1, -1, -1);
        return _exit;
    }
    private (int, int, int, int, int) _exitKey = (-1, 0, 0, 0, 0);
    private (string, double, double, double) _exit = ("", -1, -1, -1);

    /// <summary>Route cost (world units) from here to a map (-1 no known route).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public double Cost(string map) => Ctx.Data.Map(map) is { } m ? Ctx.Atlas.MapDistance(W.Map.MapId, m.Id) : -1;

    /// <summary>Travel to a map and optionally a spot on it (x &lt; 0 = anywhere on the map), across gates; an action.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Job)]
    public int TravelTo(string map, double x = -1, double y = -1, double within = 150, int maxMobLevel = -1)
    {
        // a nil map is the caller's bug: an error with its traceback, not a trip (L1Archer's froze the bot, Eld 06:01:08)
        if (string.IsNullOrEmpty(map)) { ApiScope.ArgError("atlas.travelTo", "map missing"); return -1; }
        return Ctx.Procedures.Start(new TravelProcedure(map, x < 0 ? double.NaN : x, x < 0 ? double.NaN : y, within, maxMobLevel < 0 ? int.MaxValue : maxMobLevel),
            ActionKind.Travel, CallingLayer, Ctx, 900000).Value;
    }

    /// <summary>The deaths the route from here to a spot is worth by the danger marks it passes (TravelProcedure.RouteDeaths);
    /// a large number when no route is known, <see cref="RoutePending"/> while it is being priced. Kept per destination cell
    /// and our map for RouteDangerCacheMs: the planner asks for every candidate.</summary>
    /// <remarks>Priced in a job off the tick (TravelProcedure.RouteDeaths over a RoutePricer.Snapshot), the stale answer
    /// standing meanwhile: one route search on the tick took 30-100 ms and ran the plan tick over its 8 ms budget 31 times
    /// in an hour (NextA 19 of them, 22:14-23:14) - every bot's tick stalls that long, fights included.</remarks>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public double RouteDanger(string map, double x, double y)
    {
        if (Ctx.Data.Map(map ?? "") is not { } mi) return RouteNone;
        var key = (W.Map.MapId, mi.Id, (int)(x / 200), (int)(y / 200));
        var has = _routeDanger.TryGetValue(key, out var hit);
        if (has && Ctx.Now - hit.At <= RouteDangerCacheMs) return hit.D;
        if (_routeJob.TryGetValue(key, out var job))
        {
            if (!Ctx.Jobs.IsDone(job)) return has ? hit.D : RoutePending;
            var res = Ctx.Jobs.Result(job);
            Ctx.Jobs.Forget(job);
            _routeJob.Remove(key);
            var (d, why) = res is ValueTuple<double, string> r && !double.IsInfinity(r.Item1) && !double.IsNaN(r.Item1) ? (r.Item1, r.Item2) : (RouteNone, "");
            _routeDanger[key] = (d, Ctx.Now);
            // ... and what a priced route is made of, when it weighs (the plan's line says only the total)
            if (d >= RouteWhyAt && d < RouteNone && Ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Note))
                Ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"route to {map} ({(int)x},{(int)y}): {d:0.00} deaths a pass = {why}");
            return d;
        }
        // (one snapshot a tick, however many routes the plan asks for in it)
        if (_routePricerAt != Ctx.Now || _routePricer is null) { _routePricer = RoutePricer.Snapshot(Ctx); _routePricerAt = Ctx.Now; }
        var pricer = _routePricer; var atlas = Ctx.Atlas; var from = W.Map.MapId; var (px, py) = W.Self.Pos; var to = mi.Id;
        var t = Ctx.Jobs.Submit(Ctx.BotIndex, JobKind.TravelPlan, _ => TravelProcedure.RouteDeathsExplained(pricer, atlas, from, px, py, to, x, y),
            (tk, ok) => Ctx.PostJobDone(tk, ok));
        // (the pool is saturated: asked again next tick)
        if (t.Value >= 0) _routeJob[key] = t;
        return has ? hit.D : RoutePending;
    }
    private readonly Dictionary<(int, int, int, int), (double D, long At)> _routeDanger = new();
    private readonly Dictionary<(int, int, int, int), JobTicket> _routeJob = new();
    private RoutePricer? _routePricer; private long _routePricerAt = long.MinValue;
    /// <summary>What RouteDanger answers while a route is being priced for the first time.</summary>
    public const double RoutePending = -1;
    /// <summary>A route priced at or above this many deaths a pass logs what it is made of (bot behaviour).</summary>
    public const double RouteWhyAt = 0.1;
    /// <summary>How long a route's danger stands (bot behaviour).</summary>
    public const long RouteDangerCacheMs = 30000;
    /// <summary>What RouteDanger answers for no known route.</summary>
    public const double RouteNone = 1e9;

    /// <summary>The level of the easiest hostile mob spawning on a map (-1 none / unknown map).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public int EasiestLevel(string map) => Ctx.Data.Map(map) is { } m ? Ctx.Atlas.EasiestMobLevel(m.Id, Hostile) : -1;

    /// <summary>Route cost to a map avoiding maps whose easiest hostile mob is above maxMobLevel (-1 no such route).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public double SafeCost(string map, int maxMobLevel)
    {
        if (Ctx.Data.Map(map) is not { } m) return -1;
        if (Ctx.Refused(m.Id)) return -1;
        // a route search with the danger test per walk is not cheap, and the planner asks for many maps per decision: ONE
        // search from here answers every map, kept per (here, level) for 30 s
        if (_safeFrom != W.Map.MapId || _safeLevel != maxMobLevel || Ctx.Now - _safeAt >= 30_000)
        {
            var (px, py) = W.Self.Pos;
            Ctx.Atlas.RouteCostsBelow(W.Map.MapId, px, py, _safe, x => Ctx.Refused(x), maxMobLevel, _hostile ??= Hostile);
            _safeFrom = W.Map.MapId; _safeLevel = maxMobLevel; _safeAt = Ctx.Now;
        }
        return _safe.TryGetValue(m.Id, out var c) ? c : -1;
    }
    private readonly Dictionary<int, double> _safe = new();
    private int _safeFrom = -1, _safeLevel = -1;
    private long _safeAt = long.MinValue / 2;

    private Func<int, int>? _hostile;
    private int Hostile(int id) => Ctx.Data.Mob(id) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi ? mi.Level : -1;
}
