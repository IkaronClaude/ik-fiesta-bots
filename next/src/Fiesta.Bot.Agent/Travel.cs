using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Fiesta.Bot.Services.Logging;

namespace Fiesta.Bot.Agent;

/// <summary>Travel to a map (and a spot on it) across any number of gates: route over the world atlas, walk to each
/// gate exit, hop through the gate whose destination is the next map, re-plan after every map change. When the atlas
/// has no route from here (a map the client graph does not link), the map's unexplored gate exits are visited so the
/// gates seen there are learned, then it plans again.</summary>
public sealed class TravelProcedure(string targetMap, double x = double.NaN, double y = double.NaN, double within = 150, int maxMobLevel = int.MaxValue) : ProcedureBase
{
    /// <summary>The stretch of a walk through the spawn area of mobs k levels above us costs RouteAboveCost * k * k extra
    /// per unit (bot behaviour): danger grows much faster than the gap - a +1 mob is a fair fight, a +7 kills in seconds.
    /// Linear, Sand Hill's walk past lv 34-39 still beat Eld > Moonlight Tomb to the Graveyard; squared, it does not.</summary>
    public const double RouteAboveCost = 0.5;
    /// <summary>Distance walked through a type's areas assumed fight-free before any is measured (bot behaviour): one short
    /// walk with a fight in it does not price the type's every area as a wall.</summary>
    public const double TripStretchPrior = 2000;

    /// <summary>What fighting a mob type costs a walk through its spawn areas, per unit walked: the seconds trips lost to it
    /// over the distance walked inside its areas, as walking distance at our speed. Counted while the type still notices us
    /// and gone once we are more than <see cref="GameRules.MobIgnoresLevelGap"/> levels above it (operator: once we are 10
    /// levels above, it no longer fights us and the cost goes) - <see cref="StillFights"/>.</summary>
    public static double TripFightCost(Economy.MobCost c, int mobLevel, int level, double speed)
    {
        if (c.TripFightMs <= 0 || speed <= 0 || !StillFights(mobLevel, level)) return 0;
        return (c.TripFightMs / 1000.0) * speed / (c.TripStretch + TripStretchPrior);
    }
    /// <summary>Does a type of this level still turn on us at ours (game rule: a mob ignores a player MORE than
    /// <see cref="GameRules.MobIgnoresLevelGap"/> levels above it - MobSight.Notices)? Faded linearly to 0 AT the gap, a type
    /// exactly 10 below counted nothing: L1Cleric's (lv 63) two trip deaths to lv-53 D_VampireBats - which hit it, in a train
    /// of 13 - priced PriDn01's crossing at 0.05 deaths a pass, and it died there (16:17:06) and went back 13 min later.</summary>
    public static bool StillFights(int mobLevel, int level) => level - mobLevel <= GameRules.MobIgnoresLevelGap;

    /// <summary>Extra cost per unit of a walk through a danger mark of weight 1 (bot behaviour).</summary>
    public const double MarkCost = 6;

    /// <summary>A death (or a near one) this close to the work's spot, on its map, counts for the work - it applies whichever
    /// way we come - and any farther for the route (operator 2026-12-01; the brain's judge.ARRIVAL_R).</summary>
    public const double ArrivalRadius = 2000;

    /// <summary>The most a survived fight's mark weighs (a death weighs 2): one that cost a whole max HP or more, healed
    /// through, is half a death (bot behaviour).</summary>
    public const double SurvivedMaxWeight = 1;

    /// <summary>A danger mark's weight for a bot of this level and max HP: a death counts 2, a survived fight its HP lost
    /// (as a share of max HP); times the square root of the mobs that were on us; it halves with every level gained since
    /// (the operator: allow the leg back slowly on level-up), shrinks with the square of max HP grown since (better gear,
    /// more levels: the same hits take less of us), and is gone once the mobs there ignore us (more than
    /// <see cref="GameRules.MobIgnoresLevelGap"/> levels below).</summary>
    public static double MarkWeight(DangerMark m, int level, double maxHp, double speed = 0, long nowUnixMs = 0)
    {
        if (m.MobLevel >= 0 && m.MobLevel + GameRules.MobIgnoresLevelGap < level) return 0;
        // (a survived fight weighs at most SurvivedMaxWeight - half a death: its HP lost counts what stones and heals put back
        // mid-fight, and uncapped a near-miss weighed more than a death - 3,620 of 6,707 survived marks over 1, 1,162 over 2, one
        // 'lost 1002 %' worth five deaths; L1Sentinel3's daily Urg -> Linkfield02 ride read 0.42 deaths a pass and it rode to
        // Rou for a 50-exp event accept over its 65 exp/s grind, 2026-12-04 04:06)
        var w = (m.Died ? 2 : Math.Min(m.HpLost, SurvivedMaxWeight)) * Math.Sqrt(Math.Max(1, m.Attackers));
        // ... and it fades with age (MarkHalfLifeMs): every bot's marks are kept and none aged, so a field many bots worked
        // read as tens of deaths, and capped at one a pick every route out of Eld read a whole death - L1Cleric took a
        // 0.06 exp/s grind over a hand-in (18:04). A mark with no time (an old file) counts as long faded.
        if (nowUnixMs > 0) w *= m.AtUnixMs > 0 ? Math.Pow(0.5, Math.Max(0, nowUnixMs - m.AtUnixMs) / (double)MarkHalfLifeMs) : 0;
        if (level > m.OurLevel) w *= Math.Pow(0.5, level - m.OurLevel);
        if (maxHp > 0 && m.OurMaxHp > 0 && maxHp > m.OurMaxHp) w *= (m.OurMaxHp / maxHp) * (m.OurMaxHp / maxHp);
        // faster now (a mount, a faster mount): the mobs there keep up with less of the walk (operator: a new mount
        // reconsiders the marked legs)
        if (speed > 0 && m.OurSpeed > 0 && speed > m.OurSpeed) w *= (m.OurSpeed / speed) * (m.OurSpeed / speed);
        return MarkCost * w;
    }

    /// <summary>What a trip from here to a spot would cost, priced as the trip itself prices its route (the walk, the
    /// stretches through stronger mobs' spawns, our danger marks; maps refused to us are no way through). Infinity when
    /// no route is known. A choice between destinations (which healer) by map hops alone sent NextM from the Moonlight
    /// Tomb revive point through lv 32-37 spawns to the Graveyard's healer and back, 12 deaths in 10 min (13:12-13:23),
    /// with Elderine's healer one gate away on the safe side.</summary>
    public static double RouteCost(AgentContext ctx, int toMap, double x, double y)
    {
        var (px, py) = ctx.World.Self.Pos;
        return RouteCost(RoutePricer.Live(ctx), ctx.Atlas, ctx.World.Map.MapId, px, py, toMap, x, y);
    }
    /// <summary><see cref="RouteCost(AgentContext,int,double,double)"/> from (fromMap, px, py) with a pricer - off the tick
    /// with <see cref="RoutePricer.Snapshot"/> (the atlas locks its own search).</summary>
    public static double RouteCost(RoutePricer p, WorldAtlas atlas, int fromMap, double px, double py, int toMap, double x, double y)
    {
        if (p.Refused(toMap)) return double.PositiveInfinity;
        var (avoid, hazard, marks) = Pricing(p);
        var route = atlas.Route(fromMap, px, py, toMap, x, y, avoid, null, p.Level, hazard, marks);
        return route?.Cost ?? double.PositiveInfinity;
    }

    /// <summary>The deaths a trip from here to a spot is worth by the danger marks its route passes (each once, weighed as the
    /// trip weighs it, in deaths: a death 1 x the root of the mobs on us, a survived fight its HP share / 2, fading with
    /// levels, max HP and speed gained); infinity when no route is known. Deaths on the way count to the route (operator
    /// 2026-12-01): L1Sentinel died on its way through EldPri01 to EldPriDn01 and L1Cleric through RouTemDn01 / ValDn01
    /// (13:08-13:22) while the planner priced the trip in seconds only.
    /// ... per PASS: each mark is read against how often bots went by it (<see cref="WorldAtlas.PassesNear"/>, faded alike) -
    /// one death on a road ridden a hundred times is not one on a road ridden once. Summed as outcomes the charge saturated on
    /// every route out of Eld and was turned off twice (2026-12-01 13:40, 18:08).</summary>
    public static double RouteDeaths(AgentContext ctx, int toMap, double x, double y)
    {
        var (px, py) = ctx.World.Self.Pos;
        return RouteDeaths(RoutePricer.Live(ctx), ctx.Atlas, ctx.World.Map.MapId, px, py, toMap, x, y);
    }
    /// <summary><see cref="RouteDeaths(AgentContext,int,double,double)"/> from (fromMap, px, py) with a pricer - off the tick
    /// with <see cref="RoutePricer.Snapshot"/> (the atlas locks its own search and its pass cells).</summary>
    public static double RouteDeaths(RoutePricer p, WorldAtlas atlas, int fromMap, double px, double py, int toMap, double x, double y)
        => RouteDeathsExplained(p, atlas, fromMap, px, py, toMap, x, y).Deaths;
    /// <summary><see cref="RouteDeaths(RoutePricer,WorldAtlas,int,double,double,int,double,double)"/> and what makes it up:
    /// the danger marks' part and the three spawn-area types that weigh most (the route line said only the total, and
    /// L1Sentinel3's Urg -> Linkfield02 ride read 0.42-0.46 deaths a pass with nothing to say whose - 04:06, 05:36).</summary>
    public static (double Deaths, string Why) RouteDeathsExplained(RoutePricer p, WorldAtlas atlas, int fromMap, double px, double py, int toMap, double x, double y)
    {
        if (p.Refused(toMap)) return (double.PositiveInfinity, "refused");
        var (avoid, hazard, marks) = Pricing(p);
        // ... the marks at the work's arrival (within ArrivalRadius of the spot, on its map) are the work's, priced with the spot
        // (AtlasModule.Danger: by what was above us there) - read as the route too, two near-misses of NextA's to lv-61 Pixies
        // inside its own Linkfield02 grind priced the ride back to that grind 1.31 deaths a pass, and it took a 0-exp hand-in
        // instead ('nothing pays', 02:50)
        var route = atlas.Route(fromMap, px, py, toMap, x, y, avoid, null, p.Level, hazard, marks,
            m => AtArrival(m, toMap, x, y) ? 0
                : marks(m) / MarkCost / 2 / Math.Max(1, atlas.PassesNear(m.MapId, m.X, m.Y, WorldAtlas.MarkRadius, p.NowUnix, p.Level)),
            a => p.TripDeathRate(a));
        if (route is null) return (double.PositiveInfinity, "no route");
        var sb = new System.Text.StringBuilder();
        sb.Append("marks ").Append(route.MarkDeaths.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        if (route.AreaDeathsByMob is { Count: > 0 } am)
        {
            sb.Append(", areas");
            foreach (var (mob, d) in am.OrderByDescending(kv => kv.Value).Take(3))
                sb.Append(' ').Append(p.Data.Mob(mob)?.Name ?? mob.ToString()).Append('(').Append(mob).Append(") ")
                  .Append(d.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        }
        return (route.Deaths, sb.ToString());
    }

    /// <summary>Whether a mark lies at the work's arrival: on its map, within <see cref="ArrivalRadius"/> of its spot.</summary>
    public static bool AtArrival(DangerMark m, int toMap, double x, double y)
        => m.MapId == toMap && !double.IsNaN(x) && MoveController.Dist(m.X, m.Y, x, y) <= ArrivalRadius;

    // how a route is priced for this bot now (shared by the trip and the cost of a trip)
    private static (Func<int, bool> Avoid, Func<SpawnArea, double> Hazard, Func<DangerMark, double> Marks) Pricing(AgentContext ctx)
        => Pricing(RoutePricer.Live(ctx));
    private static (Func<int, bool> Avoid, Func<SpawnArea, double> Hazard, Func<DangerMark, double> Marks) Pricing(RoutePricer p)
    {
        var lv = p.Level;
        return (p.Refused,
            a => p.Data.Mob(a.MobId) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi
                ? (mi.Level > lv ? RouteAboveCost * (mi.Level - lv) * (mi.Level - lv) : 0) + TripFightCost(p.Mob(a.MobId), mi.Level, lv, p.Speed)
                  + p.TripDeathRate(a) * p.DeathUnits
                : 0,
            m => MarkWeight(m, lv, p.MaxHp, p.Speed, p.NowUnix));
    }

    /// <summary>Deaths per unit walked through a spawn area of this type on our trips (Economy.TripDeaths over the stretch
    /// walked inside its areas, with the same fight-free prior stretch as <see cref="TripFightCost"/>), fading to 0 as we
    /// outlevel it by <see cref="GameRules.MobIgnoresLevelGap"/>. Priced by fights alone in seconds, a corridor of lv-61
    /// MiniJewelKeepers read as a slow road, not a deadly one: L1Sentinel (lv 62) died in it on the way to quest 439 (EldPriDn01
    /// 11:01:38), five of its eight deaths since 08:31 in EldPriDn01.
    /// ... and the prior stretch of a type above us carries what our trips through types at least as far above us did (pooled
    /// by level gap, <see cref="TripPool"/>), not 0 deaths: a type never died to priced none, however far above, and L1Archer
    /// (lv 51) rode to npc 148 through Urg's lv-63 OrcHunters at '0.00 deaths per pass' and died (16:55:25).</summary>
    public static double TripDeathRate(AgentContext ctx, SpawnArea a)
    {
        if (ctx.Data.Mob(a.MobId) is not { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi) return 0;
        var c = ctx.World.Economy.Mob(a.MobId);
        var lv = ctx.World.Self.Level;
        return TripDeathRateOf(c, mi.Level, lv, mi.Level > lv ? TripPool(ctx, mi.Level - lv) : 0,
            c.TripFlights > 0 ? ctx.World.Economy.TripFlightRisk() : 0,
            Economy.FadeOf(c.LastDeathAt, SystemClock.UnixMs(ctx.Now), WorldAtlas.DangerHalfLifeMs), ctx.Team.IsDisabler(a.MobId) ? 1 : 0);
    }
    /// <summary><see cref="TripDeathRate(AgentContext,SpawnArea)"/> from its inputs: the type's record, its level and ours,
    /// the pooled prior of the types as far above us (<see cref="TripPool"/>), what a flight costs (Economy.TripFlightRisk),
    /// and the weight its deaths keep now (Economy.FadeOf: they fade from the last one, as the danger marks do - that, not
    /// our level over it, is what retires an old record; the level counts only once the type no longer notices us).</summary>
    public static double TripDeathRateOf(Economy.MobCost c, int mobLevel, int lv, double prior, double flightRisk, double deathFade = 1, int teamRoots = 0)
    {
        if (!StillFights(mobLevel, lv)) return 0;
        // ... and each time a type above us held us in place counts as a death on that ride: rooted, the mount outruns
        // nothing and its area's stronger mobs arrive (NextA, EldPriDn01's corridor, Nox entangles: two deaths at the same
        // spot, the route still priced 0.05 deaths per pass, 17:55:43 and 19:20:23)
        // ... at any level that still turns on us, not only above it ('above us' is strength, and a hold makes a type much
        // stronger: operator 2026-12-01), and a hold a teammate took counts once (teamRoots, Team.IsDisabler): gated to
        // types above us, EldPriDn01's lv-64 Nox read nothing to NextA (lv 64) - rooted 6 s mid-ride among 8, dead at
        // (10894,5004) 23:07:26, beside L1Cleric's Nox death at (10778,5103) 22:38:34
        // ... the holds taken on trips only (MobCost.TripRoots): a hold in a fight we chose is no ride's risk
        var roots = Math.Max(c.TripRoots, teamRoots);
        // ... and the flights off trips this type drove: each a fight the trip could not take, at what a flight costs on our
        // record (Economy.TripFlightRisk) - L1Joker fled 13 times in CemDn01's corridor, the route read 0.00 deaths per pass,
        // and the next pass killed it (00:57:29)
        var fled = c.TripFlights > 0 ? c.TripFlights * flightRisk : 0;
        if (c.TripDeaths <= 0 && roots <= 0 && prior <= 0 && fled <= 0) return 0;
        return (Math.Max(c.TripDeaths * deathFade, roots) + fled + prior * TripStretchPrior) / (c.TripStretch + TripStretchPrior);
    }

    /// <summary>Level gaps the trip-death pool is kept for (a type further above us counts in the last; bot behaviour).</summary>
    public const int TripPoolGaps = 30;
    /// <summary>Deaths per unit our trips had through the types at least <paramref name="gap"/> levels above us (their trip
    /// deaths over the stretch walked in their areas plus one fight-free prior stretch; 0 with none), worked out once a tick.</summary>
    public static double TripPool(AgentContext ctx, int gap)
    {
        if (gap < 1) return 0;
        var lv = ctx.World.Self.Level;
        if (ctx.TripPoolTick != ctx.Now || ctx.TripPoolLevel != lv)
        {
            ctx.TripPoolTick = ctx.Now; ctx.TripPoolLevel = lv;
            ctx.World.Economy.TripsAbove(id => ctx.Data.Mob(id) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } m ? m.Level : -1, lv,
                ctx.TripPoolDeaths, ctx.TripPoolStretch);
        }
        var g = Math.Min(TripPoolGaps, gap);
        var d = ctx.TripPoolDeaths[g];
        return d > 0 ? d / (ctx.TripPoolStretch[g] + TripStretchPrior) : 0;
    }
    /// <summary>The trip pool for every gap 0..TripPoolGaps, worked out now (for a <see cref="RoutePricer.Snapshot"/>).</summary>
    public static double[] TripPoolNow(AgentContext ctx)
    {
        var p = new double[TripPoolGaps + 1];
        for (var g = 1; g <= TripPoolGaps; g++) p[g] = TripPool(ctx, g);
        return p;
    }
    /// <summary>A danger mark's half-life (bot behaviour: the spot's mobs stay, but the fight that left the mark was an earlier
    /// build of the bot or another bot - what still kills us leaves fresh marks).</summary>
    public const long MarkHalfLifeMs = WorldAtlas.DangerHalfLifeMs;

    /// <summary>Target map name.</summary>
    public string TargetMap { get; } = targetMap;
    /// <summary>Where this map's leg of the trip ends: the next gate or portal (Hop true: the map change takes us off the
    /// mount) or the trip's spot on its own map; null while no leg is under way (planning, exploring, done).</summary>
    public (double X, double Y, bool Hop)? LegEnd => Status != ProcedureStatus.Running ? null : Step switch
    {
        "walkGate" or "hop" => (_next.X, _next.Y, true),
        "walkFinal" when !double.IsNaN(x) => (x, y, false),
        _ => null,
    };
    /// <summary>Its gate hop is at the gate (see <see cref="GateHopProcedure.AtGate"/>).</summary>
    public bool AtGate => Status == ProcedureStatus.Running && _hop is GateHopProcedure { AtGate: true };
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.Travel;
    private ActionId _move = ActionId.None;
    private ProcedureBase? _hop;
    private RouteHop _next;
    private int _hopFails, _replans;
    // destinations whose gate refused us (no menu: the server refuses silently, e.g. a level requirement); routed around
    private bool _waited;
    private readonly HashSet<(int, int)> _explored = new();
    private const double GateSight = 700;

    private static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        switch (Step)
        {
            case "start": Plan(ctx); return;
            case "walkFinal": case "walkGate": case "explore": AdvanceWalk(ctx); return;
            case "hop":
                _hop!.Advance(ctx);
                Settle(ctx);
                return;
        }
    }

    private JobTicket? _planJob;
    private void Plan(AgentContext ctx)
    {
        var w = ctx.World;
        if (!w.Self.InWorld) { Go("start", ctx, 0); return; }
        var target = ctx.Data.Map(TargetMap);
        if (target is null) { Fail($"unknown map {TargetMap}"); return; }
        var (px, py) = w.Self.Pos;
        if (w.Map.MapId == target.Id)
        {
            if (double.IsNaN(x) || Dist(px, py, x, y) <= within) { Done(); return; }
            _move = ctx.Move.Order(new MoveOrder(x, y, true, within, ActionId.None), ctx, OwnerLayer(ctx));
            Go("walkFinal", ctx, 600000);
            return;
        }
        if (_planJob is null && _replans + 1 > 40) { Fail("too many re-plans"); return; }
        // maps whose easiest hostile mob is above maxMobLevel are routed around (crossing them is how bots died)
        // (and maps our level may not enter: their level limit is in the client data)
        // the walk avoids the spawn areas of hostile mobs above maxMobLevel that lie on it
        Func<SpawnArea, bool>? danger = maxMobLevel == int.MaxValue ? null : a => ctx.Data.Mob(a.MobId) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi && mi.Level > maxMobLevel;
        if (ctx.Refused(target.Id)) { Fail($"{TargetMap} is avoided"); return; }
        // the route search runs in a job off the tick (from a snapshot of what prices it): on the tick it took 42 ms inside
        // the caller's 2 ms - L1Archer's upkeep visit to Rou 'failed' on the budget at its start (EldFor01 09:26:15); the
        // step waits for it (the walk is not started before its route is known)
        WorldRoute? route;
        if (_planJob is { } job)
        {
            if (!ctx.Jobs.IsDone(job)) return;
            route = ctx.Jobs.Result(job) as WorldRoute;
            ctx.Jobs.Forget(job);
            _planJob = null;
        }
        else
        {
            var pr = RoutePricer.Snapshot(ctx);
            var (avoid, hazard, marks) = Pricing(pr);
            var atlas = ctx.Atlas; var from = w.Map.MapId; var to = target.Id; var lv = w.Self.Level; double tx = x, ty = y;
            var t = ctx.Jobs.Submit(ctx.BotIndex, JobKind.TravelPlan, _ => atlas.Route(from, px, py, to, tx, ty, avoid, danger, lv, hazard, marks),
                (tk, ok) => ctx.PostJobDone(tk, ok));
            if (t.Value >= 0) { _planJob = t; _replans++; }   // (the pool is saturated: asked again next tick)
            return;
        }
        if (route is null || route.Hops.Count == 0)
        {
            // no known link from this map: walk to the nearest gate exit we have not explored, to learn where it leads
            (double X, double Y)? best = null; var bd = double.MaxValue;
            foreach (var g in ctx.Atlas.GatePoints(w.Map.MapId))
            {
                var key = ((int)g.X / 100, (int)g.Y / 100);
                if (_explored.Contains(key) || ctx.Atlas.GateKnown(w.Map.MapId, g.X, g.Y)) continue;
                var d = Dist(px, py, g.X, g.Y);
                if (d < bd) { bd = d; best = g; }
            }
            if (best is not { } e) { Fail($"no route from {w.Map.MapName} to {TargetMap}"); return; }
            _explored.Add(((int)e.X / 100, (int)e.Y / 100));
            ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"travel: no known route {w.Map.MapName} -> {TargetMap}; exploring the gate exit at ({e.X:0},{e.Y:0})");
            _move = ctx.Move.Order(new MoveOrder(e.X, e.Y, true, 200, ActionId.None), ctx, OwnerLayer(ctx));
            Go("explore", ctx, 600000);
            return;
        }
        _next = route.Hops[0];
        ctx.Log.Log(LogCategory.Nav, LogLevel.Info,
            $"travel: {w.Map.MapName} -> {TargetMap} in {route.Hops.Count} hop(s), next {(_next.Portal >= 0 ? "town portal" : "gate")} ({_next.X:0},{_next.Y:0}) to {ctx.Data.Map(_next.To)?.MapName}");
        if (_next.Portal >= 0)
        {
            // a town portal: the hop walks to it, clicks it and asks for the destination
            _hop = new PortalHopProcedure(_next.Portal, _next.X, _next.Y, ctx.Data.Map(_next.To)?.MapName ?? "?") { Action = Action };
            Go("hop", ctx, 180000);
            _hop.Advance(ctx);
            return;
        }
        if (TryHop(ctx)) return;
        _move = ctx.Move.Order(new MoveOrder(_next.X, _next.Y, true, 120, ActionId.None), ctx, OwnerLayer(ctx));
        Go("walkGate", ctx, 600000);
    }

    // a gate to the next map in sight: hop through it
    private bool TryHop(AgentContext ctx)
    {
        var name = ctx.Data.Map(_next.To)?.MapName;
        if (name is null) return false;
        var e = ctx.World.Entities; var (px, py) = ctx.World.Self.Pos;
        var best = -1; var bd = GateSight;
        for (var i = 0; i < e.Count; i++)
        {
            var s = e.LiveSlot(i);
            if ((e.Kind(s) & EntityKind.Gate) == 0 || !string.Equals(e.NameOf(s), name, StringComparison.OrdinalIgnoreCase)) continue;
            var (gx, gy) = e.Pos(s, ctx.Now);
            var d = Dist(px, py, gx, gy);
            if (d < bd) { bd = d; best = e.HandleOf(s); }
        }
        if (best < 0) return false;
        if (_move.Value > 0 && ctx.Actions.Get(_move).Pending) ctx.Move.Stop(ctx, resolveCancelled: true);
        _hop = new GateHopProcedure(best, name) { Action = Action };
        Go("hop", ctx, 120000);
        _hop.Advance(ctx);
        return true;
    }

    private void AdvanceWalk(AgentContext ctx)
    {
        if (Step == "walkGate" && TryHop(ctx)) return;
        var r = ctx.Actions.Get(_move);
        if (r.Id != 0 && r.Pending && !Expired(ctx)) return;
        // our walk was taken over by another move (a higher layer fighting, looting, fleeing): not a failure of the trip.
        // Wait while that layer holds the legs or its walk runs, then plan again from wherever we are.
        // ... or refused at the start (its moves are its layer's now: a higher layer holding the legs refuses them)
        if ((r.State == ActionState.Cancelled || _move.Value <= 0) && Status == ProcedureStatus.Running)
        {
            if (ctx.Actions.Preempted(ctx.Actions.Get(Action).Layer, Resource.Movement) || ctx.Move.Moving || ctx.Move.Planning) { _waited = true; return; }
            if (_waited) ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"travel: the legs are free again, walking on to {TargetMap}");
            _waited = false; _move = ActionId.None; _replans = Math.Max(0, _replans - 1);
            Go("start", ctx, 0);
            Plan(ctx);
            return;
        }
        if (Step == "walkFinal")
        {
            var (px, py) = ctx.World.Self.Pos;
            if (r.State == ActionState.Acked || Dist(px, py, x, y) <= within * 1.5) Done();
            else Fail($"could not reach ({x:0},{y:0}) on {TargetMap}: {r.State}");
            return;
        }
        if (Step == "walkGate")
        {
            if (TryHop(ctx)) return;
            var (gx, gy) = ctx.World.Self.Pos; var gd = Dist(gx, gy, _next.X, _next.Y);
            // only a walk that got there says the gate is missing; one that ended short (timed out, failed) is just retried
            if (gd > GateSight)
                ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"travel: the walk to the gate exit ({_next.X:0},{_next.Y:0}) ended {gd:0} u short ({r.State}): again");
            else
            {
                ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"travel: at the gate exit ({_next.X:0},{_next.Y:0}) but no gate to {ctx.Data.Map(_next.To)?.MapName} in view");
                if (++_hopFails > 3) { Fail("the gate to the next map never came into view"); return; }
            }
        }
        Go("start", ctx, 0);   // explore arrival or a retry: plan again
        Plan(ctx);
    }

    private void Settle(AgentContext ctx)
    {
        if (_hop is null || _hop.Status == ProcedureStatus.Running) return;
        if (_hop.Status == ProcedureStatus.Succeeded) { _hop = null; _hopFails = 0; Go("start", ctx, 0); return; }
        ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"travel: {(_hop is PortalHopProcedure ? "portal" : "gate")} hop failed ({_hop.FailReason})");
        // the client data put a portal where none stands: routes stop using this map's portal
        if (_hop is PortalHopProcedure { Missing: true } && ctx.Atlas.PortalMissing(ctx.World.Map.MapId))
            ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"atlas: no town portal stands on {ctx.World.Map.MapName} (the client data has one): its portal links dropped");
        // a gate that did not answer is never avoided (it answers a real player every time: the fault is ours, logged
        // loudly by the hop); the hop is retried, re-checking its preconditions (walk in again, the game-held position)
        // a hop whose walk was cancelled by another layer (a fight, mounting) did not fail: NextA's quest-76 trip was given
        // up as 'gate hops keep failing' after the mount and a fight cancelled its walks to the gate (01:57)
        var interrupted = _hop.Interrupted;
        _hop = null;
        if (!interrupted && ++_hopFails > 3) { Fail("gate hops keep failing"); return; }
        Go("start", ctx, 0);
    }

    /// <inheritdoc/>
    public override void Apply(in InboundEvent evt, AgentContext ctx)
    {
        if (_hop is not null) { _hop.Apply(evt, ctx); Settle(ctx); }
        else if (evt.Kind == InboundKind.MapLink && Step is "walkGate" or "explore") Go("start", ctx, 0);   // walked into a gate by chance
    }
}

/// <summary>Teaches the world atlas the gates seen in the world (their destination is on the gate) and where hops land.</summary>
public sealed class AtlasLearner : ILearner
{
    private int _mapBefore = -1;

    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        switch (e.Kind)
        {
            case InboundKind.EntityAppeared when (((EntityKind)(int)e.A) & EntityKind.Gate) != 0 && !string.IsNullOrEmpty(e.Text):
                if (ctx.Data.Map(e.Text!) is { } dest && ctx.Atlas.LearnGate(ctx.World.Map.MapId, e.X, e.Y, dest.Id))
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"atlas: learned gate {ctx.World.Map.MapName} ({e.X},{e.Y}) -> {dest.MapName}");
                break;
            case InboundKind.MapLink:
                if (_mapBefore >= 0 && e.A != _mapBefore) ctx.Atlas.LearnArrival(_mapBefore, (int)e.A, e.X, e.Y);
                break;
            // an NPC standing in view: where to find it (the client data misses many)
            case InboundKind.EntityAppeared when (((EntityKind)(int)(e.A & ~Fiesta.Bot.Protocol.EntityDecoder.KSpawning)) & (EntityKind.Npc | EntityKind.Gate)) == EntityKind.Npc:
                if (SurveyLearner.OnMap(ctx, e.X, e.Y) && ctx.Atlas.LearnNpc((int)e.B, ctx.World.Map.MapId, e.X, e.Y))
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"atlas: npc {(int)e.B} ({ctx.Data.Mob((int)e.B)?.Name}) learned on {ctx.World.Map.MapName} ({e.X},{e.Y})");
                break;
            // a map where players may kill us (free battle / party battle zone, told by the zone on entry): never a
            // way through again (the client's gate tables link such zones like any field, so routes used to cross one)
            case InboundKind.PvpZone when e.A == 1 && ctx.World.Map.MapId >= 0:
                if (ctx.Atlas.LearnPvp(ctx.World.Map.MapId))
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"{ctx.World.Map.MapName} is a player-fight area ({(e.B == 2 ? "free battle" : "party battle")}): every bot routes around it from now on");
                break;
        }
        if (e.Kind is InboundKind.MapLoginAck or InboundKind.MapLink) _mapBefore = e.Kind == InboundKind.MapLink ? (int)e.A : ctx.World.Map.MapId;
    }
}

/// <summary>Instance doors in the paths: a door's state (BUILDDOOR names its block in the map's .sbi, DOORSTATE switches
/// it) selects that door's bitmap; the tiles it blocks beyond the map's own blocks go into the bot's nav overlay, so
/// paths go around a closed door and through an open one.</summary>
public sealed class DoorLearner : ILearner
{
    private readonly Dictionary<int, string> _block = new();

    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind == InboundKind.MapLink || e.Kind == InboundKind.MapLoginAck) { _block.Clear(); return; }
        if (e.Kind != InboundKind.Scenario || e.A is not (9 or 1000)) return;
        if (e.A == 1000 && e.Text is { Length: > 0 } b) _block[e.Handle] = b;
        if (!_block.TryGetValue(e.Handle, out var name)) return;
        var map = ctx.World.Map.MapName;
        MapDoor? door = null;
        foreach (var d in ctx.Nav.Doors(map)) if (string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) { door = d; break; }
        if (door is null) { ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"door {e.Handle} '{name}' is not in {map}'s door file: paths ignore it"); return; }
        var layer = ctx.Nav.Layer(map);
        var tiles = new HashSet<long>();
        var state = (int)e.B;
        for (var ty = door.Y0; ty <= door.Y1; ty++)
            for (var tx = door.X0; tx <= door.X1; tx++)
                if (door.Blocked(state, tx, ty) && (layer is null || !layer.Blocked(tx, ty))) tiles.Add(((long)tx << 32) | (uint)ty);
        ctx.Overlay.SetDoorTiles(name, tiles);
        ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"door '{name}' state {state}: {tiles.Count} tiles blocked beyond the map's own");
    }
}

/// <summary>The map survey's eyes: every mob, NPC, gate and drop that comes into view goes into the host's survey store
/// (where, when, what level), the distance live entities leave view at measures the sight radius, and a mob type showing
/// again where one died gives its respawn gap.</summary>
/// <summary>What NPC shops sell, from the lists they open (host-wide, persisted): where to buy an item is learned by
/// having seen it on a shelf, never from a table of sellers.</summary>
public sealed class ShopLearner : ILearner
{
    private int _npc = -1;
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (ctx.Knowledge is not KnowledgeStore ks) return;
        if (e.Kind == InboundKind.ShopList)
        {
            var s = ctx.World.Entities.SlotOf(e.Handle);
            _npc = s >= 0 ? ctx.World.Entities.MobId(s) : -1;
            if (_npc < 0) return;
            var (x, y) = ctx.World.Entities.Pos(s, ctx.Now);
            ks.ShopOpened(_npc, ctx.World.Map.MapName, (uint)x, (uint)y);
        }
        else if (e.Kind == InboundKind.ShopItem && _npc >= 0) ks.ShopSells(_npc, (int)e.B);
    }
}

public sealed class SurveyLearner : ILearner
{
    // in the world on this map long enough for our position to be the game's (bot behaviour: past the entry burst)
    private static bool Settled(AgentContext ctx) => ctx.World.Self.InWorld && ctx.Now - ctx.World.Self.SpawnedAt > SettleMs;
    /// <summary>Does a sighting stand on this map's walkable ground (a walkable tile within <see cref="OnMapTiles"/>)? A batch of
    /// the last map's NPCs recorded on the new one at a map change - Eld's 112, 90, 10185 and 10186 on Linkfield01, at their Eld
    /// spots - sent a hand-in trip to ground no path reaches ('goal not near walkable ground', L1Archer 21:36-21:38). True with no
    /// walkability for the map.</summary>
    internal static bool OnMap(AgentContext ctx, double x, double y)
    {
        if ((ctx.Nav as NavService)?.Layer(ctx.World.Map.MapName) is not { } l) return true;
        var (tx, ty) = BlockLayer.ToTile(x, y);
        return PathSearch.Snap((a, b) => !l.Blocked(a, b), ref tx, ref ty, OnMapTiles);
    }
    /// <summary>Tiles round a sighting searched for walkable ground (bot behaviour: ~50 u - NPCs stand on or by it).</summary>
    public const int OnMapTiles = 8;
    /// <summary>How long after a map entry sight samples are ignored (bot behaviour: the entry lists and the position
    /// sync arrive in the first moments).</summary>
    public const long SettleMs = 3000;

    /// <summary>How often what is in view is recorded as a look (bot behaviour).</summary>
    public const long LookMs = 5000;
    private long _lookAt = long.MinValue / 2;
    private readonly (int Mob, double X, double Y)[] _present = new (int, double, double)[EntityTable.Cap];

    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if ((ctx.Knowledge as KnowledgeStore)?.Survey is not { } sv) return;
        var w = ctx.World; var map = w.Map.MapName;
        if (string.IsNullOrEmpty(map)) return;
        var unix = SystemClock.UnixMs(ctx.Now);
        // a look: the cells in view and the mob types in them now - a spot looked at long after its mob was last there no
        // longer counts as the mob's (SurveyStore.Stale)
        if (ctx.Now - _lookAt >= LookMs && Settled(ctx))
        {
            _lookAt = ctx.Now;
            var n = 0;
            for (var i = 0; i < w.Entities.Count && n < _present.Length; i++)
            {
                var sl = w.Entities.LiveSlot(i);
                if (w.Entities.MobId(sl) < 0 || w.Entities.IsDead(sl)) continue;
                var (mx, my) = w.Entities.Pos(sl, ctx.Now);
                _present[n++] = (w.Entities.MobId(sl), mx, my);
            }
            sv.Look(map, w.Self.Pos.X, w.Self.Pos.Y, unix, _present.AsSpan(0, n));
        }
        switch (e.Kind)
        {
            case InboundKind.EntityAppeared when e.Handle != w.Self.Handle:
            {
                var spawning = (e.A & Fiesta.Bot.Protocol.EntityDecoder.KSpawning) != 0;
                var kind = (EntityKind)(int)(e.A & ~Fiesta.Bot.Protocol.EntityDecoder.KSpawning);
                var d = MoveController.Dist(w.Self.Pos.X, w.Self.Pos.Y, e.X, e.Y);
                // a sight sample only from a single entity coming into view (REGENMOB / LOGINCHARACTER), never the list
                // a map entry sends (everything in view, measured from a position not settled yet - it read 14,679), and
                // never a mob spawning inside our view (it did not cross the edge of sight)
                if ((kind & (EntityKind.Mob | EntityKind.Npc | EntityKind.Player)) != 0 && e.Opcode is 0x1C08 or 0x1C06 && !spawning && Settled(ctx)) sv.Appeared(d);
                if ((kind & EntityKind.Gate) != 0 && !string.IsNullOrEmpty(e.Text)) sv.SawGate(map, e.X, e.Y, e.Text!);
                else if ((kind & EntityKind.Npc) != 0) { if (OnMap(ctx, e.X, e.Y)) sv.SawNpc(map, (int)e.B, e.X, e.Y, unix); }
                else if ((kind & EntityKind.Mob) != 0) sv.SawMob(map, (int)e.B, e.C >= 0 ? (int)e.C : ctx.Data.Mob((int)e.B)?.Level ?? -1, e.X, e.Y, unix, spawning);
                else if ((kind & EntityKind.Drop) != 0)
                {
                    // the drop frame names the mob it fell from: an item -> mob link (quest items only show this way)
                    var by = e.Handle2 >= 0 ? w.Entities.SlotOf(e.Handle2) : -1;
                    sv.SawDrop(map, (int)e.B, by >= 0 ? w.Entities.MobId(by) : -1);
                }
                break;
            }
            case InboundKind.EntityLeft:
            {
                // only the out-of-view frame (BRIEFINFODELETE), not a logout (MAP_LOGOUT_CMD), and not around a map entry
                if (e.Opcode != 0x1C0E || !Settled(ctx)) break;
                var s = w.Entities.SlotOf(e.Handle);
                if (s < 0 || w.Entities.IsDead(s)) break;   // a death is not the edge of sight
                var (x, y) = w.Entities.Pos(s, ctx.Now);
                sv.Left(MoveController.Dist(w.Self.Pos.X, w.Self.Pos.Y, x, y));
                break;
            }
            case InboundKind.EntityDied:
            {
                var s = w.Entities.SlotOf(e.Handle);
                if (s < 0 || w.Entities.MobId(s) < 0) break;
                var (x, y) = w.Entities.Pos(s, ctx.Now);
                sv.MobDied(map, w.Entities.MobId(s), x, y, unix);
                break;
            }
        }
    }
}

/// <summary>What a route is priced with for this bot (TravelProcedure.Pricing): our level, max HP and speed, the clock, what a
/// death costs as walking distance, the maps refused to us, our per-type records, the pooled trip deaths and a flight's risk.
/// <see cref="Live"/> reads them on the tick; <see cref="Snapshot"/> copies them for a job that prices routes off the tick -
/// a single route cost 6-26 ms inside the upkeep's 2 ms condition and halted NextA's upkeep layer (15:59:16).</summary>
public sealed class RoutePricer
{
    public required Func<int, bool> Refused { get; init; }
    public required int Level { get; init; }
    public required double MaxHp { get; init; }
    public required double Speed { get; init; }
    public required long NowUnix { get; init; }
    public required double DeathUnits { get; init; }
    public required Func<int, Economy.MobCost> Mob { get; init; }
    public required Func<int, double> Pool { get; init; }
    public required Func<double> FlightRisk { get; init; }
    public required IClientData Data { get; init; }
    /// <summary>Has a teammate been held by this type (Team.IsDisabler)? A thread-safe read, on or off the tick.</summary>
    public Func<int, bool> Disabler { get; init; } = _ => false;

    /// <summary>Deaths per unit walked through an area of this type on our trips (TravelProcedure.TripDeathRate).</summary>
    public double TripDeathRate(SpawnArea a)
    {
        if (Data.Mob(a.MobId) is not { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi) return 0;
        var c = Mob(a.MobId);
        return TravelProcedure.TripDeathRateOf(c, mi.Level, Level, mi.Level > Level ? Pool(mi.Level - Level) : 0, c.TripFlights > 0 ? FlightRisk() : 0,
            Economy.FadeOf(c.LastDeathAt, NowUnix, WorldAtlas.DangerHalfLifeMs), Disabler(a.MobId) ? 1 : 0);
    }

    // a death on the way as walking distance: what a death costs us in time (measured) at our speed
    private static double DeathUnitsOf(AgentContext ctx) => ctx.World.Economy.DeathCostS() is var ds and > 0 ? ds * ctx.World.Self.RunSpeed : 0;

    /// <summary>Priced from the live world (on the tick).</summary>
    public static RoutePricer Live(AgentContext ctx)
    {
        var w = ctx.World;
        return new RoutePricer
        {
            Refused = ctx.Refused, Level = w.Self.Level, MaxHp = w.Self.MaxHp, Speed = w.Self.RunSpeed,
            NowUnix = SystemClock.UnixMs(ctx.Now), DeathUnits = DeathUnitsOf(ctx), Mob = w.Economy.Mob,
            Pool = g => TravelProcedure.TripPool(ctx, g), FlightRisk = w.Economy.TripFlightRisk, Data = ctx.Data,
            Disabler = ctx.Team.IsDisabler,
        };
    }

    /// <summary>Copied now, for a job off the tick: nothing it reads changes under it.</summary>
    public static RoutePricer Snapshot(AgentContext ctx)
    {
        var w = ctx.World;
        var mobs = w.Economy.CopyMobs();
        var pool = TravelProcedure.TripPoolNow(ctx);
        var risk = w.Economy.TripFlightRisk();
        return new RoutePricer
        {
            Refused = ctx.RefusedSnapshot(), Level = w.Self.Level, MaxHp = w.Self.MaxHp, Speed = w.Self.RunSpeed,
            NowUnix = SystemClock.UnixMs(ctx.Now), DeathUnits = DeathUnitsOf(ctx), Mob = id => mobs.GetValueOrDefault(id),
            Pool = g => pool[Math.Clamp(g, 0, pool.Length - 1)], FlightRisk = () => risk, Data = ctx.Data,
            Disabler = ctx.Team.IsDisabler,
        };
    }
}
