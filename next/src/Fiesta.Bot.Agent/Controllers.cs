using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Fiesta.Bot.Services.Logging;

namespace Fiesta.Bot.Agent;

/// <summary>Why the game refused a move.</summary>
public enum MoveFailKind : byte
{
    /// <summary>Our `from` was more than 200 u from the game's position (adopt the carried position; no wall learned).</summary>
    Desync,
    /// <summary>The segment was refused on a plausible position (a wall the static grid lacks; learn in the bot's overlay).</summary>
    Blocked,
}

/// <summary>What the movement controller is asked to do.</summary>
public readonly record struct MoveOrder(double X, double Y, bool UsePath, double ArriveWithin, ActionId Action);

/// <summary>Owns MOVERUN/STOP: requests the path (a job), streams legs at the client's pace, keeps the believed position
/// within the game's tolerance, classifies MOVEFAIL, and tells the combat controller about moves.</summary>
public sealed class MoveController
{
    private readonly List<(uint X, uint Y)> _path = new();
    private int _leg = -1;
    private double _legFx, _legFy, _legTx, _legTy;
    // the distance covered along the current leg, summed tick by tick at the speed of each tick, and when it was last summed
    private double _legDone;
    private long _legAt;
    private bool _awaitFold, _awaitRoot;
    private long _rootLoggedAt = long.MinValue / 2;

    /// <summary>Does an abnormal state on us stop movement now (client data: its SubAbState's no-move action)?</summary>
    public static bool Rooted(AgentContext ctx)
    {
        if (ctx.Data is not ClientData cd) return false;
        var self = ctx.World.Self;
        for (var i = 0; i < self.AbstateCount; i++)
        {
            var (id, until) = self.AbstateAt(i);
            if (until > ctx.Now && cd.IsRootState(id)) return true;
        }
        return false;
    }
    private ActionId _action = ActionId.None;
    private MoveOrder? _order;
    private JobTicket _ticket = JobTicket.None;
    private volatile bool _jobDone;
    private bool _jobOk;
    private int _fails;
    private bool _waitMesh;
    // re-planning a walk under way: the mobs the plan knew (handles), when the path ahead was last checked / re-planned
    private readonly HashSet<int> _planSeen = new();
    private long _replanCheckAt, _replanAt = long.MinValue / 2;
    private bool _replanning;
    /// <summary>How often a walk checks the path ahead for mobs it was not planned round (bot behaviour).</summary>
    public const int ReplanCheckMs = 500;
    /// <summary>At most one re-plan in this long (bot behaviour).</summary>
    public const int ReplanGapMs = 1500;
    /// <summary>How far along the path ahead a newly seen mob counts (bot behaviour: about the view).</summary>
    public const double ReplanLookahead = 2500;
    /// <summary>Re-plans started (a newly seen mob's sight on the path ahead).</summary>
    public long Replans;
    /// <summary>A re-plan of the walk under way is out.</summary>
    public bool Replanning => _replanning;
    /// <summary>How long a refused leg's tiles stay blocked in an instance (bot behaviour: scripted doors there open
    /// within a room's fight).</summary>
    public const int InstanceBlockMs = 30_000;
    /// <summary>Maximum leg length sent in one MOVERUN (longer funnel legs are split).</summary>
    public const double MaxLeg = 800;
    /// <summary>An order arrives mid-leg (within its ArriveWithin of its point) only when more of the leg than this is left
    /// and its radius is wider than this: a short remainder is walked out, no STOP for it (bot behaviour).</summary>
    public const double MidLegArriveMin = 25;
    /// <summary>After a spawn (map login, link, revive) the game refuses moves for about a second (measured on the
    /// live bots: 63 % of MOVEFAILs were moves sent within 1 s of a spawn); orders wait this long.</summary>
    public const int SpawnSettleMs = 1000;
    /// <summary>Moves streamed / failed (telemetry).</summary>
    public long Legs, MoveFails, Desyncs;

    /// <summary>Moving now?</summary>
    public bool Moving => _leg >= 0 && _leg < _path.Count;
    /// <summary>When an order last arrived (agent clock ms, -inf never): a trip's next order follows within a tick or two,
    /// and in that gap Moving reads false (NavModule.OnTheMove).</summary>
    public long ArrivedAt { get; private set; } = long.MinValue / 2;
    /// <summary>Until when (ctx.Now ms, -1 none) the legs of moves from layers below <see cref="HoldLayer"/> wait where we
    /// stand - the trip waits out the mount's cooldown instead of walking on foot (NavModule.HoldForMount; the ride layer
    /// decides when). Never while something attacks us.</summary>
    public long HoldUntil { get; set; } = -1;
    /// <summary>The layer index that asked the hold: moves of this layer and above (combat, survival) are never held. Layer
    /// indices run by descending priority (1 = the highest; 0 = the operator), so a lower layer has a LARGER index.</summary>
    public int HoldLayer { get; set; }
    private bool Held(AgentContext ctx) =>
        ctx.Now < HoldUntil && HoldLayer > 0 && _action.Value > 0 && ctx.Actions.Get(_action).Layer > HoldLayer && !UnderAttack(ctx);
    /// <summary>When the game last answered a move with MOVEFAIL (its position for us), -inf never.</summary>
    public long LastMoveFailAt { get; private set; } = long.MinValue / 2;
    /// <summary>Where the current order goes, null without one.</summary>
    public (double X, double Y)? Destination => _order is { } o ? (o.X, o.Y) : null;
    /// <summary>The leg being walked now (its end point), null standing.</summary>
    public (double X, double Y)? LegTarget => Moving ? (_legTx, _legTy) : null;
    /// <summary>Index of the path point being walked to (-1 standing).</summary>
    public int Leg => _leg;
    /// <summary>Waiting for a path job.</summary>
    public bool Planning => _order is not null && _ticket.Value >= 0 && !_jobDone;
    /// <summary>Current waypoint list (sensor view; the list object is reused).</summary>
    public IReadOnlyList<(uint X, uint Y)> Path => _path;
    /// <summary>The current order's action.</summary>
    public ActionId Current => _action;
    /// <summary>Raised to the combat controller when a leg starts.</summary>
    public Action<AgentContext>? Moved { get; set; }

    /// <summary>Start a move (replaces the current one); returns the MOVE action.</summary>
    public ActionId Order(MoveOrder order, AgentContext ctx, byte layer)
    {
        var kind = order.UsePath ? ActionKind.Move : ActionKind.MoveDirect;
        var d = Dist(ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, order.X, order.Y);
        var timeout = WalkTimeoutMs(d, ctx.World.Self.RunSpeed);
        // the same destination again (a state tick re-issuing its move): keep the running order and its action
        if (_order is { } cur && _action.Value > 0 && cur.UsePath == order.UsePath && Dist(cur.X, cur.Y, order.X, order.Y) < Math.Max(25, order.ArriveWithin * 0.5)
            && !ctx.Actions.Preempted(layer, Resource.Movement))
            return _action;
        var id = order.Action.Value > 0 ? order.Action : ctx.Actions.Begin(kind, layer, (long)order.X, (long)order.Y, timeout);
        if (id.Value < 0) return id;
        if (_action.Value > 0 && _action != id) ctx.Actions.Resolve(_action, ActionState.Cancelled, 0);
        DropReplan(ctx);
        _action = id; _order = order; _fails = 0;
        _path.Clear(); _leg = -1;
        if (d <= order.ArriveWithin) { Arrive(ctx); return id; }
        Plan(ctx);
        return id;
    }

    /// <summary>How long a walk of <paramref name="length"/> may take at <paramref name="speed"/> (bot behaviour: 2.5x the
    /// walking time for stops, bends and fights on the way, plus 5 s).</summary>
    public static int WalkTimeoutMs(double length, double speed) => (int)(length / Math.Max(30, speed) * 1000 * 2.5) + 5000;

    private void Plan(AgentContext ctx)
    {
        var o = _order!.Value;
        _jobDone = false;
        _waitMesh = false;
        if (o.UsePath && ctx.Nav.Layer(ctx.World.Map.MapName) is null && !ctx.Nav.Ready(ctx.World.Map.MapName))
        {
            // the map's walkability is still loading on the job pool: plan when it is ready
            _waitMesh = true; _ticket = JobTicket.None;
            return;
        }
        // every walk is a pathfinder walk (operator: walks without pathfinding are nonsense): no straight-line fallback,
        // a map without walkability refuses the move loudly instead of walking into walls
        if (ctx.Nav.Layer(ctx.World.Map.MapName) is null)
        {
            Fail(ctx, LocalRefusal.NoPath, $"no walkability for map {ctx.World.Map.MapName}");
            return;
        }
        ctx.Overlay.OnMap(ctx.World.Map.MapName);   // the blocks learned on this map (kept across visits)
        var (sx, sy) = ctx.World.Self.Pos;
        if (!_replanning) RememberSeen(ctx);
        var avoid = MobSight.ForWalk(ctx, sx, sy, o.X, o.Y);
        // a straight line whose every 10 u sample is walkable, crossed by no sight circle and no learned block, IS the path
        // search's answer (its funnel returns the line): taken at once, no job. Every flee step and short walk went through
        // the job queue - L1Cleric's flight sent no move for 8 s under four D_Prisoners while its path waited (PriDn01
        // 16:16:51-59)
        if (!_replanning && ctx.Overlay.Count == 0 && ctx.Nav.Layer(ctx.World.Map.MapName) is { } layer
            && StraightClear(layer, sx, sy, o.X, o.Y) && !CrossesSight(avoid, sx, sy, o.X, o.Y))
        {
            _path.Clear(); _path.Add(((uint)o.X, (uint)o.Y));
            _ticket = JobTicket.None; _jobOk = true; _jobDone = true;
            return;
        }
        // the walk bends round the sight of mobs that would pick us (snapshot now; the job reads only the snapshot)
        _ticket = ctx.Nav.RequestPath(ctx.BotIndex, ctx.World.Map.MapName, ctx.Overlay.Count > 0 ? ctx.Overlay.SnapshotBlocked(ctx.Now) : null,
            (uint)sx, (uint)sy, (uint)o.X, (uint)o.Y, (_, ok) => { _jobOk = ok; _jobDone = true; ctx.PostJobDone(_ticket, ok); },
            avoid);
        if (_ticket.Value < 0) Fail(ctx, LocalRefusal.NoPath, "path queue full");
    }

    /// <summary>Stop and commit the position (sends STOP at the believed position).</summary>
    public void Stop(AgentContext ctx, bool resolveCancelled = true)
    {
        var was = Moving;
        DropReplan(ctx);
        if (_action.Value > 0 && resolveCancelled) ctx.Actions.Resolve(_action, ActionState.Cancelled, 0);
        _action = ActionId.None; _order = null; _path.Clear(); _leg = -1;
        if (was)
        {
            var (x, y) = ctx.World.Self.Pos;
            ctx.Actions.Send(IntentEncoder.Stop((uint)x, (uint)y, -1));
            ctx.World.Self.ServerPos = ((uint)x, (uint)y);
        }
    }

    /// <summary>Step 4 of the tick.</summary>
    public void Advance(AgentContext ctx)
    {
        var self = ctx.World.Self;
        if (_awaitFold && _leg >= 0) { StartLeg(ctx); if (_awaitFold) return; }
        if (_awaitRoot && _leg >= 0) { StartLeg(ctx); if (_awaitRoot) return; }
        // the order's action was resolved from outside (timed out, cancelled by the caller): stop walking for it
        if (_action.Value > 0 && ctx.Actions.Get(_action) is { Id: > 0, Pending: false })
        {
            ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move {_action.Value} ended from outside ({ctx.Actions.Get(_action).State}): stopping");
            Stop(ctx, resolveCancelled: false);
        }
        // a re-plan of the walk under way came back: walk it from here
        if (_replanning && _jobDone && Moving) AdoptReplan(ctx);
        // believed position along the current leg
        if (Moving)
        {
            var d = Dist(_legFx, _legFy, _legTx, _legTy);
            // summed per tick at that tick's speed: elapsed time x the CURRENT speed rewrote the whole leg at the new speed
            // when it changed mid-leg - a dismount (335 -> 120 u/s) snapped our belief back toward the leg's start, 291 u
            // short of where the game had carried us (L1Sentinel EldPri01 04:52:59; 385 u at Linkfield02 04:46:40), and the
            // casts after it were refused out of reach
            _legDone += (ctx.Now - _legAt) / 1000.0 * self.RunSpeed; _legAt = ctx.Now;
            var t = _legDone;
            // a stun / root landed while we walk: the game stops us where it caught us and says nothing (it never sends a
            // STOP for our own character - none in 3M packet-log lines), so the leg must not run on in our head: freeze
            // the position here and hold the leg; it is re-sent from this spot when the state ends (StartLeg). Running on
            // carried our position up to run speed x the stun (600 u for a 5 s stun) past the game's, and every swing and
            // cast after it was refused as out of range.
            if (Rooted(ctx))
            {
                var tt = Math.Min(t, d);
                self.Pos = d > 1e-6 ? (_legFx + (_legTx - _legFx) / d * tt, _legFy + (_legTy - _legFy) / d * tt) : (_legTx, _legTy);
                _awaitRoot = true;
                if (ctx.Now - _rootLoggedAt > 5000) { _rootLoggedAt = ctx.Now; ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: rooted mid-leg at ({self.Pos.X:0},{self.Pos.Y:0}) - the leg waits for the state to end"); }
                return;
            }
            // the trip waits for the mount (HoldUntil): stop where we are now - the game is told, unlike a root - and the leg
            // is sent again from here when the hold ends (StartLeg)
            if (Held(ctx))
            {
                var tt = Math.Min(t, d);
                self.Pos = d > 1e-6 ? (_legFx + (_legTx - _legFx) / d * tt, _legFy + (_legTy - _legFy) / d * tt) : (_legTx, _legTy);
                ctx.Actions.Send(IntentEncoder.Stop((uint)self.Pos.X, (uint)self.Pos.Y, -1));
                self.ServerPos = ((uint)self.Pos.X, (uint)self.Pos.Y);
                _awaitRoot = true;
                if (ctx.Now - _rootLoggedAt > 5000) { _rootLoggedAt = ctx.Now; ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: held mid-leg at ({self.Pos.X:0},{self.Pos.Y:0}) - the trip waits {HoldUntil - ctx.Now} ms for the mount"); }
                return;
            }
            if (t >= d)
            {
                self.Pos = (_legTx, _legTy);
                NextLeg(ctx);
            }
            else
            {
                self.Pos = (_legFx + (_legTx - _legFx) / d * t, _legFy + (_legTy - _legFy) / d * t);
                // within the order's radius in the middle of a leg: stop here (a STOP where we stand) and arrive. Checked only
                // at the order and between legs, an order 'to the zone's edge' (its centre, within its radius) ran a straight
                // leg to the centre: L1Mage walked 537 u into a WereBear pack's middle and two of them landed 651 of its
                // 857 HP in one volley (EldGbl01 08:14:08-13). Only with a real stretch of the leg left (MidLegArriveMin).
                if (_order is { } ord && ord.ArriveWithin > MidLegArriveMin && d - t > MidLegArriveMin
                    && Dist(self.Pos.X, self.Pos.Y, ord.X, ord.Y) <= ord.ArriveWithin)
                {
                    var id = _action;
                    Stop(ctx, resolveCancelled: false);
                    _action = id;
                    Arrive(ctx);
                    return;
                }
            }
            CheckAhead(ctx);
            return;
        }
        if (_order is null) return;
        if (_waitMesh) { if (ctx.Nav.Ready(ctx.World.Map.MapName)) Plan(ctx); return; }
        if (!_jobDone) return;
        if (_leg >= 0) return;
        // the path arrived (or a direct move): start streaming once the spawn settle has passed
        if (self.SpawnedAt >= 0 && ctx.Now - self.SpawnedAt < SpawnSettleMs) return;
        if (self.Dead) { Fail(ctx, LocalRefusal.Dead, "dead"); return; }
        if (_ticket.Value >= 0)
        {
            var r = ctx.Nav.Result(_ticket);
            ctx.Jobs.Forget(_ticket);
            _ticket = JobTicket.None;
            if (r is null || r.Status != PathStatus.Ready || !_jobOk) { Fail(ctx, LocalRefusal.NoPath, r?.FailReason ?? "path job failed"); return; }
            _path.Clear();
            foreach (var p in r.Waypoints) _path.Add(p);
            // the deadline was set from the straight line; the path is the walk: a route bending round a cliff ran out
            // of time 3,700 u short of EldGbl02's gate to EldCem01, the trip re-planned on the spot among lv-39 HobB and
            // fought 14 of them (NextA 12:19:56-12:24)
            ctx.Actions.ExtendDeadline(_action, ctx.Now + WalkTimeoutMs(r.Length, ctx.World.Self.RunSpeed));
            if (r.Note is { } note) ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"path to ({_order.Value.X:0},{_order.Value.Y:0}): {note}");
            if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Debug))
                ctx.Log.Log(LogCategory.Nav, LogLevel.Debug, $"path to ({_order.Value.X:0},{_order.Value.Y:0}): {_path.Count} waypoints, {r.Length:0} u{(r.Partial ? " (partial: goal not reachable, walking to the nearest point)" : "")}");
        }
        _leg = 0;
        StartLeg(ctx);
    }

    /// <summary>Is every 10 u sample of the straight line from (fx,fy) to (tx,ty) walkable?</summary>
    public static bool StraightClear(BlockLayer layer, double fx, double fy, double tx, double ty)
    {
        var d = Dist(fx, fy, tx, ty);
        var n = Math.Max(1, (int)(d / 10));
        for (var i = 0; i <= n; i++)
            if (!layer.WalkableWorld(fx + (tx - fx) * i / n, fy + (ty - fy) * i / n)) return false;
        return true;
    }
    // does the straight line cross any of the sight circles a walk should stay out of?
    private static bool CrossesSight(List<PathAvoid>? avoid, double fx, double fy, double tx, double ty)
    {
        if (avoid is null) return false;
        foreach (var c in avoid) if (SegDist(c.X, c.Y, fx, fy, tx, ty) < c.R) return true;
        return false;
    }

    // every mob in view now: what a plan made now knows about
    private void RememberSeen(AgentContext ctx)
    {
        _planSeen.Clear();
        var w = ctx.World; var s = ctx.Scratch(1024); var (x, y) = w.Self.Pos;
        var n = w.Grid.Query(x, y, 100_000, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
        for (var i = 0; i < n; i++) _planSeen.Add(w.Entities.HandleOf(s[i]));
    }

    // A path is planned round the mobs in view when the walk starts; a long walk meets mobs that were out of view then,
    // and ran straight through them (operator: 'the travel pathfinding fully ignores a swarm of mobs in the middle of the
    // path, we still run straight through even though there's a clean, mob-free path right next to it'). Every
    // ReplanCheckMs: a mob seen since, whose avoid circle crosses the path within ReplanLookahead ahead, re-plans the walk
    // from here (the old path is walked until the new one is in).
    private void CheckAhead(AgentContext ctx)
    {
        if (_replanning || _order is not { UsePath: true } o || ctx.Now - _replanCheckAt < ReplanCheckMs || ctx.Now - _replanAt < ReplanGapMs) return;
        _replanCheckAt = ctx.Now;
        var w = ctx.World; var s = ctx.Scratch(1024); var (px, py) = w.Self.Pos;
        var n = w.Grid.Query(px, py, ReplanLookahead + MobSight.AvoidMargin, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
        for (var i = 0; i < n; i++)
        {
            var h = w.Entities.HandleOf(s[i]);
            if (!_planSeen.Add(h)) continue;   // known to the plan, or checked already
            if (MobSight.AvoidCircle(ctx, s[i]) is not { } c) continue;
            if (Dist(c.X, c.Y, px, py) <= c.R) continue;   // we stand in it already: no bend takes us out (the search ignores it)
            // the path still ahead, up to the lookahead
            double ax = px, ay = py, walked = 0;
            for (var k = _leg; k < _path.Count && walked < ReplanLookahead; k++)
            {
                double bx = _path[k].X, by = _path[k].Y;
                // (a circle holding the goal is not walked round: we must go there)
                if (MoveController.Dist(c.X, c.Y, o.X, o.Y) > c.R && SegDist(c.X, c.Y, ax, ay, bx, by) < c.R)
                {
                    _replanning = true; _replanAt = ctx.Now; Replans++;
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info,
                        $"move: {ctx.Data.Mob(w.Entities.MobId(s[i]))?.Name ?? "?"} ({h}) came into view with its sight on the path ~{walked:0} u ahead - re-planning the walk round it");
                    Plan(ctx);
                    if (_ticket.Value < 0) _replanning = false;
                    return;
                }
                walked += MoveController.Dist(ax, ay, bx, by); ax = bx; ay = by;
            }
        }
    }

    private static double SegDist(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        var t = l2 <= 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0, 1);
        return Dist(px, py, ax + t * dx, ay + t * dy);
    }

    // a re-plan still out when the walk ends or is replaced: its result is not wanted
    private void DropReplan(AgentContext ctx)
    {
        if (!_replanning) return;
        _replanning = false;
        if (_ticket.Value >= 0) ctx.Jobs.Forget(_ticket);
        _ticket = JobTicket.None;
    }

    private void AdoptReplan(AgentContext ctx)
    {
        _replanning = false;
        var r = _ticket.Value >= 0 ? ctx.Nav.Result(_ticket) : null;
        if (_ticket.Value >= 0) ctx.Jobs.Forget(_ticket);
        _ticket = JobTicket.None;
        if (r is null || r.Status != PathStatus.Ready || !_jobOk || r.Partial)
        {
            ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: the re-plan came back {(r is null ? "empty" : r.Partial ? "partial" : r.Status.ToString())} - keeping the walk");
            return;   // keep the old path
        }
        _path.Clear();
        foreach (var p in r.Waypoints) _path.Add(p);
        ctx.Actions.ExtendDeadline(_action, ctx.Now + WalkTimeoutMs(r.Length, ctx.World.Self.RunSpeed));
        ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: re-planned to ({_order?.X:0},{_order?.Y:0}): {r.Note ?? "no mob sight to bend round now"}, {r.Length:0} u");
        _leg = 0;
        StartLeg(ctx);
    }

    /// <summary>A live mob is on us (WorldState.KindOf Aggro). Not 'in combat' (a hit within 8 s): the hits that killed us
    /// counted after the revive, far from their mobs.</summary>
    private static bool UnderAttack(AgentContext ctx)
    {
        var w = ctx.World;
        for (var i = 0; i < w.Entities.Count; i++)
        {
            var k = w.KindOf(w.Entities.LiveSlot(i), ctx.Now);
            if ((k & EntityKind.Mob) != 0 && (k & EntityKind.Aggro) != 0) return true;
        }
        return false;
    }

    private void StartLeg(AgentContext ctx)
    {
        var self = ctx.World.Self;
        if (_leg >= _path.Count) { Arrive(ctx); return; }
        // a move from a pitched tent is not taken by the game either (NextM walked 133 legs across RouCos03 camped while
        // the server kept it at the tent, 02:24-02:33): fold first, the leg starts on the fold ack (Advance)
        _awaitFold = Camp.FoldFirst(ctx, _action.Value);
        if (_awaitFold) return;
        // rooted (stun, entangle - client data): the game drops a move without an answer, so none is sent; the leg
        // starts when the state ends (Advance retries)
        if (Rooted(ctx))
        {
            _awaitRoot = true;
            if (ctx.Now - _rootLoggedAt > 5000) { _rootLoggedAt = ctx.Now; ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: held - we are rooted (an abnormal state that stops movement)"); }
            return;
        }
        if (Held(ctx))
        {
            _awaitRoot = true;
            if (ctx.Now - _rootLoggedAt > 5000) { _rootLoggedAt = ctx.Now; ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: held - the trip waits {HoldUntil - ctx.Now} ms for the mount"); }
            return;
        }
        // a mount's cast bar is running: any move cancels it (CANCELCASTBAR 0x2048 - NextA re-planned 0.45 s into the cast
        // and never got on, 01:34): the leg waits for the mount to land
        // ... unless the move is a higher layer's: a flee ordered while the ride layer summoned stood still under three
        // mobs until the summon timed out and died (NextA, EldCem01 21:06:14-21:06:22). It preempts the summon as the
        // arbiter does any lower claim: the move goes and cancels the cast bar.
        // ... and only when we are under attack: an unhurried walk of a higher layer waits the summon out like any other. A rest
        // walk clear of the revive point's NPCs cancelled L1Cleric's summon five times running at 29 % HP with nothing near,
        // and it walked 1,500 u on foot into the KingCall brothers' pack it had died to 37 s before (EldPri01 10:49:21-53)
        var mount = ctx.Actions.Pending(ActionKind.Mount);
        if (mount.Value > 0 && _action.Value > 0 && ctx.Actions.Get(_action).Layer < ctx.Actions.Get(mount).Layer && UnderAttack(ctx))
        {
            ctx.Actions.Resolve(mount, ActionState.Cancelled, (ushort)LocalRefusal.Preempted);
            ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"move: a higher layer's move cancels the mount summon (move {ctx.Actions.Get(_action).Kind} {_action.Value} layer {ctx.Actions.Get(_action).Layer}, mount layer {ctx.Actions.Get(mount).Layer})");
        }
        else if (mount.Value > 0)
        {
            _awaitRoot = true;
            if (ctx.Now - _rootLoggedAt > 5000) { _rootLoggedAt = ctx.Now; ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: held - the mount is being summoned (a move would cancel its cast)"); }
            return;
        }
        _awaitRoot = false;
        var (fx, fy) = self.Pos;
        var (tx, ty) = (_path[_leg].X, (double)_path[_leg].Y);
        var d = Dist(fx, fy, tx, ty);
        if (d > MaxLeg)
        {
            // split a long leg so a refusal costs little and the believed position stays close to the game's
            var k = MaxLeg / d;
            _path.Insert(_leg, ((uint)(fx + (tx - fx) * k), (uint)(fy + (ty - fy) * k)));
            (tx, ty) = (_path[_leg].X, _path[_leg].Y);
        }
        if (Dist(fx, fy, tx, ty) < 1) { _leg++; StartLeg(ctx); return; }
        _legFx = fx; _legFy = fy; _legTx = tx; _legTy = ty; _legDone = 0; _legAt = ctx.Now;
        ctx.Actions.Send(IntentEncoder.MoveRun((uint)fx, (uint)fy, (uint)tx, (uint)ty, _action.Value));
        var dd = Dist(fx, fy, tx, ty);
        // (the leg's end and its run time, a second's slack: EntityWorld's run-at-us check)
        self.RunningTo(tx, ty, ctx.Now + (long)(dd / Math.Max(1, self.RunSpeed) * 1000) + 1000);
        if (dd > 1e-6) self.Facing = ((tx - fx) / dd, (ty - fy) / dd);
        Legs++;
        Moved?.Invoke(ctx);
    }

    private void NextLeg(AgentContext ctx)
    {
        _leg++;
        if (_order is { } ord && Dist(ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, ord.X, ord.Y) <= ord.ArriveWithin && _leg < _path.Count)
        {
            // Stop forgets the order's action: kept here for Arrive to resolve. Resolved as None, the action stayed pending
            // and its caller waited out its deadline at the goal - NextA stood 76 s at EldGbl02's portal, 93 u from it,
            // until 'walk to the portal timed out' (22:36:22-22:37:39; 7 portal / gate hops today)
            var id = _action;
            Stop(ctx, resolveCancelled: false);
            _action = id;
            Arrive(ctx);
            return;
        }
        if (_leg >= _path.Count) { Arrive(ctx); return; }
        StartLeg(ctx);
    }

    private void Arrive(AgentContext ctx)
    {
        DropReplan(ctx);
        var id = _action;
        _leg = -1; _path.Clear(); _order = null; _action = ActionId.None;
        ArrivedAt = ctx.Now;
        ctx.World.Self.ServerPos = ((uint)ctx.World.Self.Pos.X, (uint)ctx.World.Self.Pos.Y);
        ctx.Actions.Resolve(id, ActionState.Acked, 0);
        ctx.Events.Raise(EventKind.Arrived, id.Value);
    }

    private void Fail(AgentContext ctx, LocalRefusal why, string text)
    {
        DropReplan(ctx);
        var id = _action;
        _leg = -1; _path.Clear(); _order = null; _action = ActionId.None;
        ctx.Actions.Resolve(id, ActionState.Failed, (ushort)why);
        if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Info)) ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move failed: {text}");
    }

    /// <summary>Feed MOVEFAIL / map events.</summary>
    public void Apply(in InboundEvent evt, AgentContext ctx)
    {
        switch (evt.Kind)
        {
            // off the mount in the middle of a leg: the game held L1Cleric where the ride-off found it - 160 ms into a 289 u
            // leg, 54 u along (its MOVEFAIL 4.6 s later: (6841,8874)) - while we believed the leg ran on, stood 4.5 s 236 u
            // short of the GoblinCaptains we had committed to and died once they reached us (EldGbl01 22:41:24-38). A STOP
            // where we now stand states it to the game (its answer corrects us if it holds us elsewhere, as after the STOP
            // before a mount summon) and the rest of the order is planned again on foot from there
            case InboundKind.Mount when evt.A != 1 && (Moving || _order is not null):
            {
                var (x, y) = ctx.World.Self.Pos;
                ctx.Actions.Send(IntentEncoder.Stop((uint)x, (uint)y, -1));
                ctx.World.Self.ServerPos = ((uint)x, (uint)y);
                if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Info))
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: off the mount mid-leg at ({x:0},{y:0}) - STOP there, the rest of the way on foot");
                _leg = -1; _path.Clear();
                if (_order is not null) Plan(ctx);
                break;
            }
            // our own skill moved us (a dash): we stand at its end now. The leg we were running started elsewhere; an order
            // still running plans again from here
            case InboundKind.SkillWarp when evt.Handle == ctx.World.Self.Handle && ctx.World.Self.Handle >= 0:
            {
                ctx.World.Self.Pos = (evt.X, evt.Y); ctx.World.Self.ServerPos = ((uint)evt.X, (uint)evt.Y);
                if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Info))
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: skill {evt.C} warped us ({evt.A},{evt.B}) -> ({evt.X},{evt.Y}), {Dist(evt.A, evt.B, evt.X, evt.Y):0} u{(Moving || _order is not null ? " - re-planning from there" : "")}");
                if (Moving || _order is not null) { _leg = -1; _path.Clear(); if (_order is not null) Plan(ctx); }
                break;
            }
            case InboundKind.MoveFail:
            {
                MoveFails++; LastMoveFailAt = ctx.Now;
                // measured against the last position we told the game - a STOP's spot too, not only a leg's start: the
                // STOP before a mount summon cuts a leg anywhere along it, and the game's answer read 239-673 u off the
                // leg's start as five 'desyncs' an hour on NextA, each re-planned, though it lay 28 u from our STOP (03:58)
                var stopAnswer = ctx.Actions.LastToldStop;
                var kind = Classify(ctx.Actions.LastToldPos, (evt.X, evt.Y));
                var believed = ctx.World.Self.Pos;
                ctx.World.Self.Pos = (evt.X, evt.Y);
                if (kind == MoveFailKind.Desync) Desyncs++;
                if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Info))
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"MOVEFAIL {kind}{(stopAnswer ? " (to our STOP)" : "")}: game has us at ({evt.X},{evt.Y}), we told it ({ctx.Actions.LastToldPos.X},{ctx.Actions.LastToldPos.Y}), our leg was ({_legFx:0},{_legFy:0})->({_legTx:0},{_legTy:0})");
                if (stopAnswer)
                {
                    // the game's word on where our STOP left us: its position is the truth (taken above). No leg was refused
                    // - nothing is learned blocked and no refusal counts; an order still running re-plans from here
                    if (kind == MoveFailKind.Desync)
                        ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"move: position corrected to the game's ({evt.X},{evt.Y}), {Dist(believed.X, believed.Y, evt.X, evt.Y):0} from where we believed (after our STOP)");
                    if (Moving || _order is not null) { _leg = -1; _path.Clear(); Plan(ctx); }
                    break;
                }
                ctx.Events.Raise(EventKind.MoveFailed, (long)kind);
                // a desync: the game's position is the truth (taken above); the re-plan below starts from it
                if (kind == MoveFailKind.Desync && Rooted(ctx))
                {
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"move: refused while we are rooted: the game holds us at ({evt.X},{evt.Y}); waiting for the state to end");
                    if (_order is not null) { _leg = -1; _path.Clear(); Plan(ctx); }   // the new path's first leg waits for the root to end
                    break;
                }
                if (kind == MoveFailKind.Desync)
                {
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"move: position corrected to the game's ({evt.X},{evt.Y}), {Dist(believed.X, believed.Y, evt.X, evt.Y):0} from where we believed; re-planning from there");
                }
                if (!Moving && _order is null) break;
                if (kind == MoveFailKind.Blocked && Moving)
                {
                    // the game refused the whole leg: every tile it crosses past the one we stand on is learned as blocked
                    // for this map (the client's grid allows moves the game refuses in places), so the
                    // next path goes round it instead of repeating the same refused leg
                    var dx = _legTx - evt.X; var dy = _legTy - evt.Y; var d = Math.Sqrt(dx * dx + dy * dy);
                    var (sx, sy) = BlockLayer.ToTile(evt.X, evt.Y);
                    // in an instance a refusal is often a closed scripted door that opens later: its tiles are learned
                    // only for InstanceBlockMs (NextA's job change: the legs refused at Door02 / Door03 stayed blocked
                    // after the doors opened, and the final room read 'unreachable' - 19:01)
                    var until = ctx.World.Map.IsInstance ? ctx.Now + InstanceBlockMs : long.MaxValue;
                    for (var s = 0.0; d > 1 && s <= d; s += BlockLayer.WorldPerTile / 2)
                    {
                        var (tx, ty) = BlockLayer.ToTile(evt.X + dx / d * s, evt.Y + dy / d * s);
                        if (tx != sx || ty != sy) ctx.Overlay.LearnBlocked(tx, ty, until);
                    }
                    ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"nav: the game refused ({_legFx:0},{_legFy:0})->({_legTx:0},{_legTy:0}) on {ctx.World.Map.MapName}: its tiles are blocked for this map now, re-planning");
                }
                if (++_fails > 4 || _order is null) { Fail(ctx, kind == MoveFailKind.Desync ? LocalRefusal.Desync : LocalRefusal.MoveFailed, $"{_fails} refusals"); break; }
                _leg = -1; _path.Clear();
                Plan(ctx);
                break;
            }
            case InboundKind.MapLink:
            case InboundKind.Revive:
            case InboundKind.MapLoginAck:
                if (_action.Value > 0) ctx.Actions.Resolve(_action, ActionState.Failed, (ushort)LocalRefusal.NotInWorld);
                _action = ActionId.None; _order = null; _path.Clear(); _leg = -1;
                ctx.Overlay.Clear();
                ctx.Overlay.OnMap(ctx.World.Map.MapName);
                break;
        }
    }

    /// <summary>Classify a MOVEFAIL from our last sent `from` and the carried position.</summary>
    public static MoveFailKind Classify((uint X, uint Y) sentFrom, (uint X, uint Y) carried)
        => Dist(sentFrom.X, sentFrom.Y, carried.X, carried.Y) > GameRules.MoveFromTolerance ? MoveFailKind.Desync : MoveFailKind.Blocked;

    public static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
}

/// <summary>Owns battle mode, targeting, BASHSTART/STOP and the cast state (reach from GameRules, nothing learned).</summary>
public sealed class CombatController
{
    private int _bashTarget = -1;
    private bool _bashWanted;
    private bool _rearm;
    private long _castUntil;
    // the hold after a refused cast (RefusedCastHoldMs): kept apart from the cast in progress, which a move cancels - one
    // field for both, every approach step wiped the hold and L1Sentinel re-sent its cast every ~100 ms, RUN / STOP / CAST,
    // 115 refusals 0x0FC4 in 10 s (EldGbl01 15:12:14-24)
    private long _refusedUntil;
    // the motion of our last started cast: from its start until its own hit lands (matched by the cast's index). The real
    // client asks for the next skill only after it - over 392 chained casts of a level-60 fighter it never asked within
    // 0.96 s of a Devastate start (its hit lands 0.75-1.29 s after the start), and only 5 times before the previous hit
    // landed, each within 0.11 s of it (capture FighterDamageLvl60). The game takes ours sooner (NextA chained four skills
    // inside Devastate's 0.94 s, all started and landed, EldCem02 14:55:49-50) - a pace no player has.
    private int _motionIdx = -1, _motionSkill = -1;
    private long _motionStart, _motionUntil;
    /// <summary>A motion whose hit never shows is let go after this (bot behaviour: past the longest start-to-hit the real
    /// client showed, 1.29 s).</summary>
    public const int MotionCapMs = 1500;
    private readonly Dictionary<int, double> _hitDelay = new();
    private int _supersededVersion = -1;
    private readonly HashSet<int> _superseded = new();
    /// <summary>How long casts wait after a refusal that a retry at tick rate would only repeat (0x0FC4, 0x0FC6,
    /// 0x0FCA; bot behaviour, as the old drivers learned).</summary>
    public const int RefusedCastHoldMs = 600;
    private int _castSkill = -1;
    private int _castTarget = -1;
    // per skill: the hold after the last 0x0FC8 (doubles per refusal, cleared when the game starts the skill)
    private readonly Dictionary<int, long> _cooldownProbe = new();
    // the line of the last cast at an object: from where we stood to where the target stood (the game checks it)
    private double _castFx = -1, _castFy, _castTx, _castTy;
    private double _castDist = -1;
    private byte _castLayer, _bashLayer;
    private long _probeAt = long.MinValue / 2;
    /// <summary>The re-sync step (operator: a ~50 u step toward or away from the mob makes the game snap every position
    /// back, ours and the mobs'; then wait for the mob to chase / send a position, then run straight back at it).</summary>
    public const double ResyncStep = 50;
    /// <summary>How long the re-sync waits after its step for the target's next position from the game before running
    /// back anyway (bot behaviour: a chasing mob answers a step within a few hundred ms).</summary>
    public const int ResyncWaitMs = 1500;
    // the re-sync in progress: 0 none, 1 stepping, 2 waiting for the target's position, 3 running back
    private int _rsPhase, _rsTarget = -1; private byte _rsLayer; private bool _rsBash; private long _rsAt, _rsMoveAt;
    /// <summary>A re-sync (step out, wait for the target's position, run back) holds the fight's actions.</summary>
    public bool Resyncing => _rsPhase != 0;
    /// <summary>At most one re-sync step this often (bot behaviour: the game answers a step within a round trip).</summary>
    public const int ResyncGapMs = 3000;
    /// <summary>Range refusals that count as repeated (bot behaviour: two of different skills, or this many of one).</summary>
    public const int RangeRefusalsOneSkill = 3;
    /// <summary>Refusals older than this no longer count together (bot behaviour).</summary>
    public const int RangeRefusalWindowMs = 10000;
    private int _rangeN, _rangeSkill = -1; private bool _rangeMixed; private long _rangeAt = long.MinValue / 2;

    // A cast refused out of range by the game while the client's range rule had it in range: counted; repeated (two
    // different skills, or RangeRefusalsOneSkill of one) it is a desync, not one bad shot.
    private void RangeRefused(AgentContext ctx, int skill, int target, byte layer)
    {
        if (ctx.Now - _rangeAt > RangeRefusalWindowMs) { _rangeN = 0; _rangeSkill = -1; _rangeMixed = false; }
        _rangeAt = ctx.Now; _rangeN++;
        if (_rangeSkill >= 0 && _rangeSkill != skill) _rangeMixed = true;
        _rangeSkill = skill;
        if (((_rangeMixed && _rangeN >= 2) || _rangeN >= RangeRefusalsOneSkill) && ctx.Now - ctx.Move.LastMoveFailAt > ResyncGapMs) ResyncStep_(ctx, target, layer, $"{_rangeN} casts", false);
    }

    // The game refuses by range what our positions put in reach: we, the mob, or both are not where we believe - our own
    // position run on (NextA's ran 186 u past the game's, 08:50) or the game's snapshot of the mob's. A real step of
    // ResyncStep toward or away from the mob, whichever spot fewer other mobs' sight covers: the game answers with where
    // it holds us (MOVEFAIL, taken as the truth) and moves everyone on its own word, so the next approach starts from
    // positions it agrees with. (The old 're-sync' copied ServerPos - our own last STOP - into our position: a no-op.)
    private void ResyncStep_(AgentContext ctx, int targetHandle, byte layer, string what, bool bash)
    {
        if (ctx.Move.Moving || ctx.Now - _probeAt < ResyncGapMs) return;
        // ... and not when the fight cannot spare it: the step, the wait for the game's word and the run back hold our
        // actions (heals too: a cast while we move is refused) - L1Cleric stepped out at ~50 % HP under four, its heals were
        // refused 'moving', and the re-sync ran it back into them at 13 %: dead 3 s later (Linkfield02 07:44:29-32).
        // A STOP where we believe we stand instead, which costs no time: the game answers it with where it holds us when it
        // holds us elsewhere (MOVEFAIL, taken as the truth). Dropped outright, the desync stayed: L1Cleric under four had 10
        // of its 12 casts refused out of reach at 27 u and died 6 s later (Linkfield02 09:53:35-41)
        if (!CanSpareResync(ctx))
        {
            _probeAt = ctx.Now; _rangeN = 0; _rangeSkill = -1; _rangeMixed = false;
            var (sx, sy) = ctx.World.Self.Pos;
            ctx.Actions.Send(IntentEncoder.Stop((uint)sx, (uint)sy, -1));
            ctx.World.Self.ServerPos = ((uint)sx, (uint)sy);
            if (bash) { _bashTarget = targetHandle; _bashWanted = true; _rearm = true; _landedSinceStart = false; _refusedStarts = 0; }
            ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"{what} refused out of reach of {targetHandle}: a desync, and {ctx.World.Self.Hp:0} HP under what is on us cannot spare the re-sync step - a STOP where we stand, for the game to say where it holds us");
            return;
        }
        var s = ctx.World.Entities.SlotOf(targetHandle); if (s < 0) return;
        var (tx, ty) = ctx.World.Entities.Pos(s, ctx.Now);
        var (px, py) = ctx.World.Self.Pos;
        var d = MoveController.Dist(px, py, tx, ty);
        double ux = 1, uy = 0;
        if (d > 1e-3) { ux = (tx - px) / d; uy = (ty - py) / d; }
        var nav = ctx.Nav.Layer(ctx.World.Map.MapName);
        double toX = px + ux * ResyncStep, toY = py + uy * ResyncStep, awX = px - ux * ResyncStep, awY = py - uy * ResyncStep;
        var toward = Exposure(ctx, toX, toY, targetHandle, nav);
        var away = Exposure(ctx, awX, awY, targetHandle, nav);
        // away unless toward is strictly safer: out of reach the mob chases and the game re-sends it - but never away from a
        // mob that hits from range (its learned spell reach beyond the step): the step keeps us under its spells and the run
        // back eats a second round (NextA zigzagged at Lamp ViVis, operator 2026-11-30)
        var sr = ctx.Fact(ctx.World.Entities.MobId(s), MobFact.SpellReach);
        var ranged = sr.Samples > 0 && sr.Value > ResyncStep;
        var go = !ranged && away <= toward;
        var (x, y) = go ? (awX, awY) : (toX, toY);
        if (Math.Min(toward, away) == int.MaxValue) return;   // neither spot walkable
        _probeAt = ctx.Now; _rangeN = 0; _rangeSkill = -1; _rangeMixed = false;
        _rsPhase = 1; _rsTarget = targetHandle; _rsLayer = layer; _rsBash = bash; _rsAt = ctx.Now;
        ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"{what} refused out of reach of {targetHandle} at {d:0} u by our position: a desync - stepping {ResyncStep:0} u {(go ? "away from" : "toward")} it (other mobs seeing the spot: toward {(toward == int.MaxValue ? "blocked" : toward.ToString())}, away {(away == int.MaxValue ? "blocked" : away.ToString())}) so the game re-sends where it holds us and them");
        if (ctx.Move.Order(new MoveOrder(x, y, false, 5, ActionId.None), ctx, layer).Value <= 0) _rsPhase = 0;
    }

    // the re-sync's steps after the step out: wait for the target's next position from the game (it chases, or the game
    // re-sends it), then run straight back into reach; the swings re-arm on arrival
    private void AdvanceResync(AgentContext ctx)
    {
        if (_rsPhase == 0) return;
        var s = ctx.World.Entities.SlotOf(_rsTarget);
        if (s < 0 || ctx.World.Entities.IsDead(s) || ctx.Now - _rsAt > ResyncGapMs * 4) { _rsPhase = 0; return; }
        // (and dropped where it stands once the fight can no longer spare it: the heals come first)
        if (!CanSpareResync(ctx))
        {
            ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"re-sync: dropped - {ctx.World.Self.Hp:0} HP under what is on us cannot spare it");
            _rsPhase = 0; return;
        }
        if (_rsPhase == 1)
        {
            if (ctx.Move.Moving) return;
            _rsPhase = 2; _rsAt = ctx.Now; _rsMoveAt = ctx.World.Entities.MoveAt[s];
            return;
        }
        if (_rsPhase == 2)
        {
            if (ctx.World.Entities.MoveAt[s] == _rsMoveAt && ctx.Now - _rsAt < ResyncWaitMs) return;
            var (tx, ty) = ctx.World.Entities.Pos(s, ctx.Now);
            var reach = _rsBash ? GameRules.Attackable(ctx, s) - 1 : Math.Max(1, _castSkill >= 0 && ctx.Data.Skill(_castSkill) is { } sk ? GameRules.Skillable(ctx, sk, s) - 1 : GameRules.Attackable(ctx, s) - 1);
            ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"re-sync: {(ctx.World.Entities.MoveAt[s] != _rsMoveAt ? "the game moved" : "no word on")} {_rsTarget} after the step - running back to it at ({tx:0},{ty:0})");
            _rsPhase = 3; _rsAt = ctx.Now;
            if (ctx.Move.Order(new MoveOrder(tx, ty, true, reach, ActionId.None), ctx, _rsLayer).Value <= 0) _rsPhase = 0;
            return;
        }
        if (ctx.Move.Moving) return;
        _rsPhase = 0;
        if (_rsBash) { _bashTarget = _rsTarget; _bashWanted = true; _rearm = true; _landedSinceStart = false; _refusedStarts = 0; }
    }

    /// <summary>A re-sync is taken only while our time to die under the mobs on us is this many times what it costs (the
    /// two walks and the wait; bot behaviour).</summary>
    public const double ResyncSafety = 2;
    // whether the fight can spare a re-sync: our HP over the measured dps of the mobs on us (each type's mean hit over its
    // mean attack interval) against the step, the wait and the run back
    private static bool CanSpareResync(AgentContext ctx)
    {
        var w = ctx.World; var (px, py) = w.Self.Pos; var sc = ctx.Scratch(256);
        var n = w.Grid.Query(px, py, TripFightLearner.TrainRadius, EntityKind.Mob | EntityKind.Aggro | EntityKind.Alive, w, ctx.Now, sc);
        double dps = 0;
        for (var i = 0; i < n; i++)
        {
            var mob = w.Entities.MobId(sc[i]); if (mob < 0) continue;
            var hit = ctx.Hits.Of(ctx, mob); var iv = ctx.Fact(mob, MobFact.AttackInterval);
            if (hit.Samples > 0 && iv.Samples > 0 && iv.Value > 0) dps += hit.Value / (iv.Value / 1000.0);
        }
        if (dps <= 0) return true;
        var speed = Math.Max(1, w.Self.RunSpeed);
        var cost = 2 * ResyncStep / speed + ResyncWaitMs / 1000.0;
        return w.Self.Hp / dps >= cost * ResyncSafety;
    }

    // how many live mobs other than the target, not already on us, whose sight circle covers a spot (int.MaxValue: not
    // walkable)
    private static int Exposure(AgentContext ctx, double x, double y, int target, BlockLayer? nav)
    {
        if (nav is not null && !nav.WalkableWorld(x, y)) return int.MaxValue;
        var w = ctx.World; var s = ctx.Scratch(1024);
        var n = w.Grid.Query(x, y, 2000, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
        var c = 0;
        for (var i = 0; i < n; i++)
        {
            if (w.Entities.HandleOf(s[i]) == target || w.Entities.TargetOf(s[i]) == w.Self.Handle || !MobSight.Notices(ctx, s[i])) continue;
            var (cx, cy, r) = MobSight.Circle(ctx, s[i]);
            if (MoveController.Dist(cx, cy, x, y) < r) c++;
        }
        return c;
    }
    /// <summary>Casts the game started (SKILLBASH_HIT_OBJ_START for us) and casts it refused (CAST_FAIL), since the bot
    /// started: a fight's own count is the difference across it.</summary>
    public long CastsStarted, CastsRefused;
    private int _assertedTarget = -1;
    private readonly Intent[] _buf = new Intent[8];
    private bool _landedSinceStart;
    private int _refusedStarts;
    /// <summary>The last target whose swing starts the game refused (no damage before CEASE_FIRE, twice), and when.</summary>
    public int RefusedTarget { get; private set; } = -1;
    /// <summary>When (ms).</summary>
    public long RefusedAt { get; private set; } = -1;
    /// <summary>Server-confirmed / asserted target.</summary>
    public int Target => _assertedTarget;
    /// <summary>Bashing now?</summary>
    public bool Bashing => _bashWanted;
    /// <summary>Bash target.</summary>
    public int BashTarget => _bashTarget;
    /// <summary>Casting: the cast bar open, or our last cast's motion not over (its hit has not landed).</summary>
    public bool Casting(long now) => now < _castUntil || now < _motionUntil || now < _refusedUntil;
    /// <summary>Time left (ms) of our last cast's motion, 0 none.</summary>
    public long MotionLeftMs(long now) => Math.Max(0, _motionUntil - now);
    /// <summary>The measured time (ms) from a skill's start to its hit (our own casts), -1 not measured.</summary>
    public double HitDelayMs(int skill) => _hitDelay.TryGetValue(skill, out var v) ? v : -1;
    /// <summary>Is a learned skill of the same cooldown group stronger (client ActiveSkill: the same DlyGroupNum and the same
    /// state StaNameA, more damage)? Casting the weaker one only spends the group's cooldown: Concussive Charge (stun, no
    /// damage) and Devastate (the same stun, 643-717 damage) share group 19, and NextA stunned Robo with the Charge -
    /// Devastate then waited 20 s (EldCem02 14:56:11; operator: "shared cooldown so should use higher level").</summary>
    public bool Superseded(AgentContext ctx, int skillId)
    {
        var book = ctx.World.Skills;
        if (_supersededVersion != book.Version)
        {
            _supersededVersion = book.Version;
            _superseded.Clear();
            var learned = book.Learned;
            for (var i = 0; i < learned.Count; i++)
            {
                var a = ctx.Data.Skill(learned[i]);
                if (a is null || a.DelayGroup <= 0) continue;
                // ... and with no state, ranks of one damage skill: Magic Burst [01] (126-320) was cast beside a learned
                // [03] (347-869) of the same group and cooldown, and spent it - the stateless were never compared (L1Mage
                // EldGbl02 12:12). Damage skills only, and area with area (a single-target and an area skill of one group
                // are no ranks of each other)
                var stateless = a.StaNameA is not { Length: > 1 };
                if (stateless && a.MaxWc + a.MaxMa <= 0) continue;
                for (var j = 0; j < learned.Count; j++)
                {
                    if (i == j) continue;
                    var b = ctx.Data.Skill(learned[j]);
                    if (b is null || b.DelayGroup != a.DelayGroup || b.StaNameA != a.StaNameA) continue;
                    if (stateless && (b.Area > 0) != (a.Area > 0)) continue;
                    if (b.MaxWc + b.MaxMa > a.MaxWc + a.MaxMa) { _superseded.Add(a.Id); break; }
                }
            }
        }
        return _superseded.Contains(skillId);
    }
    /// <summary>When we last stopped the bash (ms), -1 never.</summary>
    public long BashStoppedAt { get; private set; } = -1;
    /// <summary>Time (ms) until our running swing is over: the game refuses a mount (0x10C3) while it runs. One measured
    /// swing interval after the last that landed, unless that one landed after we stopped the bash (the swing in flight at
    /// the stop is then done); 0 when none runs or the interval is not measured.</summary>
    public long SwingLeftMs(AgentContext ctx)
    {
        var iv = ctx.World.Fight.SwingInterval;
        if (LastSwingAt < 0 || iv.N == 0) return 0;
        if (!_bashWanted && BashStoppedAt >= 0 && LastSwingAt > BashStoppedAt) return 0;
        if (!_bashWanted && BashStoppedAt >= 0 && ctx.Now - BashStoppedAt > iv.Mean) return 0;
        return Math.Max(0, (long)(LastSwingAt + iv.Mean - ctx.Now));
    }
    /// <summary>Last swing we landed (ms), -1 none.</summary>
    public long LastSwingAt { get; private set; } = -1;
    /// <summary>Damage out in the current fight and when it started.</summary>
    public long FightDamage; private long _fightStart = -1;

    /// <summary>Our damage per second over the current fight.</summary>
    public double DpsOut(long now) => _fightStart < 0 ? 0 : FightDamage / Math.Max(1.0, (now - _fightStart) / 1000.0);

    private void EnsureTarget(int target, AgentContext ctx, int action, Span<Intent> buf, ref int n)
    {
        if (target != _assertedTarget) { buf[n++] = IntentEncoder.Target((ushort)target, action); _assertedTarget = target; }
    }

    private void EnsureMode(AgentContext ctx, Span<Intent> buf, ref int n, int action)
    {
        // battle mode once per zone session: the real client sends it after zone entry / item use, not per cast
        if (!ctx.World.Self.BattleMode) { buf[n++] = IntentEncoder.ChangeMode(2, action); ctx.World.Self.BattleMode = true; }
    }

    /// <summary>Cast a skill at an object; sequencing (target, mode, stop, face) is handled here.</summary>
    public ActionId Cast(int skillId, int targetHandle, byte layer, AgentContext ctx, bool onRun = false)
    {
        if (_rsPhase != 0) return ctx.Actions.Refuse(ActionKind.Cast, layer, LocalRefusal.Moving);   // the re-sync holds the legs
        var why = GameRules.CanUse(ctx, skillId, targetHandle);
        if (why != CanUseReason.Ok) return ctx.Actions.Refuse(ActionKind.Cast, layer, MapReason(why));
        var sk = ctx.Data.Skill(skillId)!;
        // (as the bash: a higher layer's walk is not stopped for a cast that must stand)
        if (ctx.Move.Moving && !sk.IsMovingSkill && ctx.Actions.Preempted(layer, Resource.Movement)) return ctx.Actions.Refuse(ActionKind.Cast, layer, LocalRefusal.Preempted);
        Span<Intent> buf = _buf;
        var n = 0;
        var self = targetHandle == ctx.World.Self.Handle;
        if (!self) EnsureTarget(targetHandle, ctx, -1, buf, ref n);
        EnsureMode(ctx, buf, ref n, -1);
        // the client stops before a cast, except a moving skill (ActiveSkill IsMovingSkill) cast on the way somewhere else:
        // one cast while walking into the target's range stops first too (its STOP_REQ before the cast)
        // ... but not a cast on a run of our own (onRun: a kite's or a flight's leg) that happens to head the target's way: a
        // kite's Nature's Mist into a group at its side drew a STOP the moment its leg pointed there (L1Archer 21:23:35)
        if (ctx.Move.Moving && (!sk.IsMovingSkill || (!onRun && Approaching(ctx, targetHandle)))) { ctx.Move.Stop(ctx); }
        // inside an instance, while our swings on this target land, we already face it (the swing stream turns us): the
        // face step's MOVERUN is refused in tight rooms and turns us away again (all casts refused 0x0FCA there)
        else if (ctx.World.Map.IsInstance && Bashing && BashTarget == targetHandle && LastSwingAt >= 0 && ctx.Now - LastSwingAt < 2500) { }
        // ... and never while the move controller walks (a moving skill cast on the way): the step + STOP would stop us at
        // the game while the controller's leg ran on, carrying our position along it - NextA's position ran 186 u past the
        // game's, every swing drew a cease fire and every cast 'out of range' at 16 u, and it tanked an ArchMageBook it
        // never hit (RouTemDn02 08:50:49-08:56)
        else if (!self && !ctx.Move.Moving && sk.UsableDegree > 0 && ctx.World.Entities.SlotOf(targetHandle) is var s and >= 0)
        {
            // a skill with a usable arc must be cast facing the target: a short face step + STOP when we are not
            var (tx, ty) = ctx.World.Entities.Pos(s, ctx.Now);
            var (px, py) = ctx.World.Self.Pos;
            var d = MoveController.Dist(px, py, tx, ty);
            if (d > 1)
            {
                var (fx, fy) = ctx.World.Self.Facing;
                var cos = ((tx - px) * fx + (ty - py) * fy) / d;
                if (cos < Math.Cos(sk.UsableDegree * Math.PI / 360.0))
                {
                    var step = Math.Min(16, d - 1);
                    uint ox = (uint)px, oy = (uint)py, nx = (uint)(px + (tx - px) / d * step), ny = (uint)(py + (ty - py) / d * step);
                    buf[n++] = IntentEncoder.MoveRun(ox, oy, nx, ny, -1);
                    buf[n++] = IntentEncoder.Stop(nx, ny, -1);
                    ctx.World.Self.Pos = (nx, ny);
                    ctx.World.Self.Facing = ((tx - px) / d, (ty - py) / d);
                }
            }
        }
        buf[n++] = IntentEncoder.CastObject((ushort)skillId, (ushort)targetHandle, -1);
        var id = ctx.Actions.Issue(ActionKind.Cast, layer, skillId, targetHandle, buf[..n], 1500 + sk.CastTimeMs);
        if (id.Value > 0)
        {
            _castSkill = skillId; _castTarget = targetHandle; _castUntil = ctx.Now + sk.CastTimeMs + 300; _castLayer = layer;
            var ts = ctx.World.Entities.SlotOf(targetHandle);
            if (ts >= 0)
            {
                var (cx, cy) = ctx.World.Entities.Pos(ts, ctx.Now);
                _castDist = MoveController.Dist(ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, cx, cy);
                (_castFx, _castFy, _castTx, _castTy) = (ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, cx, cy);
            }
            else { _castDist = -1; _castFx = -1; }
        }
        return id;
    }

    // the target stands (no move leg running by our view of it)
    private static bool TargetStanding(AgentContext ctx, int h)
    {
        var s = ctx.World.Entities.SlotOf(h); if (s < 0) return false;
        var (vx, vy) = ctx.World.Entities.Velocity(s, ctx.Now);
        return vx == 0 && vy == 0;
    }

    // within bash reach of the target by our own positions
    private static bool InBashReachNow(AgentContext ctx, int h)
    {
        var s = ctx.World.Entities.SlotOf(h); if (s < 0) return false;
        var (tx, ty) = ctx.World.Entities.Pos(s, ctx.Now);
        // the start reach (the client's attackable distance, + the start tolerance): these are refused starts
        return MoveController.Dist(ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, tx, ty) <= GameRules.BashStartReach(ctx.World.Entities.BodyOf(s), GameRules.Weapon(ctx));
    }

    // our move is a walk towards the target: its destination is nearer the target than we are
    private static bool Approaching(AgentContext ctx, int targetHandle)
    {
        var s = ctx.World.Entities.SlotOf(targetHandle);
        if (s < 0 || ctx.Move.Destination is not { } dst) return false;
        var (tx, ty) = ctx.World.Entities.Pos(s, ctx.Now);
        return MoveController.Dist(dst.X, dst.Y, tx, ty) < MoveController.Dist(ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, tx, ty);
    }

    private static LocalRefusal MapReason(CanUseReason r) => r switch
    {
        CanUseReason.NotLearned => LocalRefusal.UnknownSkill,
        CanUseReason.Range or CanUseReason.LineOfFire => LocalRefusal.OutOfRange,
        CanUseReason.Moving => LocalRefusal.Moving,
        CanUseReason.Mounted => LocalRefusal.Mounted,
        CanUseReason.Target => LocalRefusal.InvalidTarget,
        CanUseReason.Dead => LocalRefusal.Dead,
        _ => LocalRefusal.NotReady,
    };

    /// <summary>Queue a ground cast.</summary>
    public ActionId CastAt(int skillId, double x, double y, byte layer, AgentContext ctx)
    {
        var sk = ctx.Data.Skill(skillId);
        if (sk is null || !ctx.World.Skills.Has(skillId)) return ctx.Actions.Refuse(ActionKind.CastGround, layer, LocalRefusal.UnknownSkill);
        Span<Intent> buf = _buf;
        var n = 0;
        EnsureMode(ctx, buf, ref n, -1);
        if (ctx.Move.Moving && !sk.IsMovingSkill) ctx.Move.Stop(ctx);
        buf[n++] = IntentEncoder.CastGround((ushort)skillId, (uint)x, (uint)y, -1);
        var id = ctx.Actions.Issue(ActionKind.CastGround, layer, skillId, -1, buf[..n], 1500 + sk.CastTimeMs);
        if (id.Value > 0) { _castSkill = skillId; _castTarget = -1; _castUntil = ctx.Now + sk.CastTimeMs + 300; }
        return id;
    }

    /// <summary>Start auto-attack on a target. The caller must be within bash reach (walk there first): nothing moves us
    /// toward the target except our own moves.</summary>
    public ActionId Bash(int targetHandle, byte layer, AgentContext ctx)
    {
        if (GameRules.Stunned(ctx)) return ctx.Actions.Refuse(ActionKind.Bash, layer, LocalRefusal.NotReady);
        // swings right after a map entry are ceased like casts are refused (the same guard): L1Archer sent STOP + swing
        // start every tick for 3 s after its login, each ceased at once, and read them as a desync (EldFor01 12:00:54-57);
        // the same start from the same spot was taken 4.5 s after the entry
        if (GameRules.LoginGuardLeftMs(ctx) > 0) return ctx.Actions.Refuse(ActionKind.Bash, layer, LocalRefusal.NotReady);
        if (_rsPhase != 0) return ctx.Actions.Refuse(ActionKind.Bash, layer, LocalRefusal.Moving);   // the re-sync holds the legs
        var s = ctx.World.Entities.SlotOf(targetHandle);
        if (s < 0 || ctx.World.Entities.IsDead(s)) return ctx.Actions.Refuse(ActionKind.Bash, layer, LocalRefusal.InvalidTarget);
        // a higher layer's walk (a flee) is not ours to stop: the bash stopped it every tick and was refused after, and
        // L1Archer neither fled nor fought for 45 s, a RUN and a STOP ten times a second (RouCos03 22:36:40-22:37:25)
        if (ctx.Move.Moving && ctx.Actions.Preempted(layer, Resource.Movement)) return ctx.Actions.Refuse(ActionKind.Bash, layer, LocalRefusal.Preempted);
        Span<Intent> buf = _buf;
        var n = 0;
        EnsureTarget(targetHandle, ctx, -1, buf, ref n);
        EnsureMode(ctx, buf, ref n, -1);
        if (ctx.Move.Moving) ctx.Move.Stop(ctx);
        var (px, py) = ctx.World.Self.Pos;
        buf[n++] = IntentEncoder.Stop((uint)px, (uint)py, -1);
        buf[n++] = IntentEncoder.Bash(true, -1);
        var id = ctx.Actions.Issue(ActionKind.Bash, layer, targetHandle, 0, buf[..n]);
        if (id.Value > 0)
        {
            if (_bashTarget != targetHandle) _refusedStarts = 0;
            // a new target starts its own count: the stream that ended because the last target died counted as a refused
            // start on the next one, and its first real refusal then read as 'two' - 64 re-sync steps in an hour on L1Joker
            if (targetHandle != _bashTarget) _refusedStarts = 0;
            _bashTarget = targetHandle; _bashWanted = true; _rearm = false; _landedSinceStart = false; _bashLayer = layer;
            if (_fightStart < 0) { _fightStart = ctx.Now; FightDamage = 0; }
        }
        return id;
    }

    /// <summary>Stop auto-attack.</summary>
    public ActionId StopBash(byte layer, AgentContext ctx)
    {
        BashStoppedAt = ctx.Now;
        _bashWanted = false; _bashTarget = -1; _rearm = false;
        Span<Intent> buf = [IntentEncoder.Bash(false, -1)];
        return ctx.Actions.Issue(ActionKind.StopBash, layer, 0, 0, buf);
    }

    /// <summary>A selection sent outside this controller (the NPC click's TARGETTING): remembered so the next cast or
    /// bash re-selects its own target.</summary>
    public void NoteTarget(int handle) => _assertedTarget = handle;

    /// <summary>Set the selection explicitly (act.target).</summary>
    public ActionId SetTarget(int handle, byte layer, AgentContext ctx)
    {
        _assertedTarget = handle;
        Span<Intent> buf = [IntentEncoder.Target((ushort)handle, -1)];
        return ctx.Actions.Issue(ActionKind.Target, layer, handle, 0, buf);
    }

    /// <summary>Called by the move controller: a move ends the swing stream; the bash is re-armed when we stop.</summary>
    public void OnMoved(AgentContext ctx)
    {
        if (_bashWanted) _rearm = true;
        if (Casting(ctx.Now) && ctx.Data.Skill(_castSkill) is { IsMovingSkill: false }) _castUntil = 0;
    }

    /// <summary>Step 5 of the tick: re-arm the bash after moves, drop a dead target.</summary>
    public void Advance(AgentContext ctx)
    {
        AdvanceResync(ctx);
        if (_rsPhase != 0 || !_bashWanted) return;
        var s = ctx.World.Entities.SlotOf(_bashTarget);
        if (s < 0 || ctx.World.Entities.IsDead(s)) { _bashWanted = false; _bashTarget = -1; _rearm = false; if (_fightStart >= 0 && !ctx.World.Self.InCombat(ctx.Now)) _fightStart = -1; return; }
        // ... and not inside our own cast's window (the cast, its motion, a refusal's hold): a stream our skill ended is
        // re-armed after it - re-armed at once, each start drew another cease fire inside the window, not counted as refused,
        // and L1Archer sent STOP + swing start every tick, 51 times in 2.5 s (PriDn01 15:57:15-18)
        if (_rearm && !ctx.Move.Moving && !Casting(ctx.Now) && GameRules.LoginGuardLeftMs(ctx) == 0)
        {
            _rearm = false;
            var (px, py) = ctx.World.Self.Pos;
            ctx.Actions.Send(IntentEncoder.Stop((uint)px, (uint)py, -1));
            ctx.Actions.Send(IntentEncoder.Bash(true, -1));
        }
    }

    // a cast at a mob that spawned in view: its age then bounds the spawn guard (refused: at least; started: at most)
    private static bool SpawnGuardSample(AgentContext ctx, int target, bool refused)
    {
        var s = target >= 0 ? ctx.World.Entities.SlotOf(target) : -1;
        if (s < 0 || ctx.World.Entities.SpawnedAt(s) < 0) return false;
        var age = ctx.Now - ctx.World.Entities.SpawnedAt(s);
        var mob = ctx.World.Entities.MobId(s);
        // a refusal later than casts at this type (else at any) were already taken is no spawn guard: 0x0FCD has other
        // causes too. One at 163 s made the pooled guard 163 s against a 'taken from 87 ms', and L1Mage stood beside a
        // MaraSailor holding every spell for 20 s at a time, 28 times (RouCos03 20:09-20:11)
        if (refused && GameRules.TakenBound(ctx, mob) is var tb and >= 0 && age >= tb) return false;
        var f = refused ? MobFact.SpawnRefused : MobFact.SpawnTaken;
        if (refused) { ctx.Knowledge.ObserveAtLeast(mob, f, age); ctx.Knowledge.ObserveAtLeast(-1, f, age); }
        else { ctx.Knowledge.ObserveAtMost(mob, f, age); ctx.Knowledge.ObserveAtMost(-1, f, age); }
        if (ctx.Log.IsEnabled(LogCategory.Combat, LogLevel.Info))
        {
            var lo = ctx.Knowledge.Mob(mob, MobFact.SpawnRefused); var hi = ctx.Knowledge.Mob(mob, MobFact.SpawnTaken);
            ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"spawn guard: cast at {target} (mob {mob}) {(refused ? "refused" : "taken")} {age} ms after its spawn; refused up to {lo.Value:0} ms, taken from {hi.Value:0} ms");
        }
        return true;
    }

    /// <summary>Feed combat events.</summary>
    public void Apply(in InboundEvent e, AgentContext ctx)
    {
        switch (e.Kind)
        {
            case InboundKind.Damage when e.Handle == ctx.World.Self.Handle:
                if (!_landedSinceStart && ctx.Log.IsEnabled(LogCategory.Combat, LogLevel.Info) && ctx.World.Entities.SlotOf(e.Handle2) is var ls and >= 0)
                {
                    var (tx, ty) = ctx.World.Entities.Pos(ls, ctx.Now);
                    ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"swing landed on {e.Handle2} at dist {MoveController.Dist(ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, tx, ty):0}");
                }
                LastSwingAt = ctx.Now; FightDamage += Math.Max(0, e.A); _landedSinceStart = true; _refusedStarts = 0;
                break;
            case InboundKind.SkillDamage when e.Handle == ctx.World.Self.Handle:
                FightDamage += e.A; _castUntil = 0;
                // our motion's own hit: the motion is over, and its start-to-hit time is learned for the skill
                if ((int)e.C == _motionIdx && _motionIdx >= 0)
                {
                    var took = ctx.Now - _motionStart;
                    _hitDelay[_motionSkill] = _hitDelay.TryGetValue(_motionSkill, out var hd) ? hd * 0.7 + took * 0.3 : took;
                    _motionIdx = -1; _motionUntil = 0;
                }
                break;
            case InboundKind.SkillCastStart:
                CastsStarted++;
                // a damage skill's motion runs until its own hit lands (matched by the cast's index); a skill without damage
                // (a buff, a stun alone) has no hit to wait for
                if (ctx.Data.Skill((int)e.A) is { } msk && msk.MaxWc + msk.MaxMa > 0)
                {
                    _motionIdx = (int)e.B; _motionSkill = (int)e.A; _motionStart = ctx.Now; _motionUntil = ctx.Now + MotionCapMs;
                }
                _cooldownProbe.Remove((int)e.A);
                // each cast the game started, with where we and the target stood: only refusals were logged, so a fight's
                // casts could not be read back (did L1Sentinel's Advent - client data: special index 25, the caster moved
                // 300 u - start before its 299 u and 385 u desyncs? EldPri01 04:09, Linkfield02 04:47)
                if (ctx.Log.IsEnabled(LogCategory.Combat, LogLevel.Info))
                {
                    var csk = ctx.Data.Skill((int)e.A);
                    var cts = ctx.World.Entities.SlotOf((int)e.Handle2);
                    var (cpx, cpy) = ctx.World.Self.Pos;
                    var where = "";
                    if (cts >= 0) { var (tgx, tgy) = ctx.World.Entities.Pos(cts, ctx.Now); where = $", target at ({tgx:0},{tgy:0}) {MoveController.Dist(cpx, cpy, tgx, tgy):0} u"; }
                    ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"cast started: {csk?.Name ?? "skill"} ({e.A}) at {e.Handle2} from ({cpx:0},{cpy:0}){where}{(csk is { SpecialIndexA: 25 } ? $" - its data moves us up to {csk.SpecialValueA} u" : "")}");
                }
                SpawnGuardSample(ctx, (int)e.Handle2, refused: false);
                // the game started it: the line from where we stood to the target is clear of attack blocks
                if (_castFx >= 0 && (int)e.Handle2 == _castTarget) ctx.Nav.Layer(ctx.World.Map.MapName)?.LearnAttackLine(_castFx, _castFy, _castTx, _castTy, refused: false);
                break;
            // 0x0FD1 "Failed to Cast the Skill." (the client's text) at a cast on an object: its straight line to the target
            // crosses an attack block - one the client data may not show (RouTemDn01 has none in it). Learned on the map's
            // layer, so LineOfFire reads that line blocked; re-sent every tick it drew 470 refusals in 30 s (L1Archer 23:47)
            case InboundKind.CastFail when e.A == 0x0FD1 && _castFx >= 0:
            {
                CastsRefused++;
                _refusedUntil = ctx.Now + RefusedCastHoldMs; _castUntil = 0;
                var layer = ctx.Nav.Layer(ctx.World.Map.MapName);
                layer?.LearnAttackLine(_castFx, _castFy, _castTx, _castTy, refused: true);
                ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"skill {_castSkill} at {_castTarget}: refused 0x0FD1 - an attack block on the line ({_castFx:0},{_castFy:0}) -> ({_castTx:0},{_castTy:0}), {MoveController.Dist(_castFx, _castFy, _castTx, _castTy):0} u: learned{(layer is null ? " (no layer for the map)" : "")}");
                break;
            }
            // 0x0FCD "Skill has not been finished normally." (the client's text): the game's general 'not now'. Drawn at a mob
            // that spawned in view under ~2 s before (121 runs, 2026-11-26: learn the window, CanUse waits it out) and in the
            // ~0.85 s a stun outlasts its stated length (NextA 03:40, see Self.AbstateLateMs). Any other one is held like the
            // other refusals: re-sent every tick it drew 17 refusals in 0.8 s
            case InboundKind.CastFail when e.A == 0x0FCD:
                CastsRefused++;
                _castUntil = 0;
                if (!SpawnGuardSample(ctx, _castTarget, refused: true))
                {
                    _refusedUntil = ctx.Now + RefusedCastHoldMs; _castUntil = 0;
                    ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"skill {_castSkill} at {_castTarget}: refused 0x0FCD at a target not seen spawning - held {RefusedCastHoldMs} ms");
                }
                break;
            // 0x0FC4 "Casting another skill now." / 0x0FC6 "Incorrect Skill." (the client's own error texts): every cast
            // waits 600 ms, as the old drivers learned - re-pressing at tick cadence drew runs of refusals (NextM: 138
            // 0x0FC4 refusals in an hour, 01:00-01:57)
            // 0x0FC1 "Cannot use the skill right after logging in." (the client's text): learn how long after our map entry
            case InboundKind.CastFail when e.A == 0x0FC1:
            {
                CastsRefused++;
                _castUntil = 0;
                if (ctx.World.Self.SpawnedAt >= 0)
                {
                    var age = ctx.Now - ctx.World.Self.SpawnedAt;
                    ctx.Knowledge.ObserveAtLeast(-1, MobFact.LoginRefused, age);
                    ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"login guard: cast refused {age} ms after our map entry; refused up to {ctx.Knowledge.Mob(-1, MobFact.LoginRefused).Value:0} ms");
                }
                break;
            }
            // 0x0FC8 "Cannot use the skill yet." (the client's text): the game holds a cooldown we do not know - one a
            // relog forgot, as the login skill list carries no remaining cooldowns (NextA's 42 skills all 0 at 01:01:58).
            // Re-asked every tick, L1Joker's Nimble Defense (7 min) drew up to 12 refusals in 10 s after a host restart
            // (01:02-01:03). Ask again after a hold that doubles per refusal, never past the skill's own cooldown
            case InboundKind.CastFail when e.A == 0x0FC8 && _castSkill >= 0:
            {
                CastsRefused++;
                _castUntil = 0;
                var full = Math.Max(ctx.Data.Skill(_castSkill)?.DelayMs ?? 0, RefusedCastHoldMs);
                var hold = _cooldownProbe.TryGetValue(_castSkill, out var h) ? Math.Min(h * 2, full) : Math.Min(RefusedCastHoldMs, full);
                _cooldownProbe[_castSkill] = hold;
                ctx.World.Skills.HoldUntil(_castSkill, ctx.Now + hold);
                ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"skill {_castSkill}: the game says it is still cooling (0x0FC8) - not asked again for {hold} ms (its cooldown {full} ms)");
                break;
            }
            case InboundKind.CastFail when e.A is 0x0FC4 or 0x0FC6:
                CastsRefused++;
                _refusedUntil = ctx.Now + RefusedCastHoldMs; _castUntil = 0;
                break;
            // out of range although the client's own range rule said in range: the game holds us (or the target) elsewhere
            // than we believe - re-sync our position to the game's, so the next check walks in from where we really are
            case InboundKind.CastFail when e.A == 0x0FCA && _castSkill >= 0:
                CastsRefused++;
                // held like the other refusals: re-sent every tick it drew 36 refusals in 2 s at a ranged mob (NextA,
                // Job1_Dn01, 18:36:57); the re-sync below lets the next try start from the game's position
                _refusedUntil = ctx.Now + RefusedCastHoldMs; _castUntil = 0;
                // the last position the game gave us (MOVEFAIL, our STOP echoed; after our own STOP it is our own and this
                // changes nothing - the repeated-refusal step below is what learns then)
                ctx.World.Self.Pos = (ctx.World.Self.ServerPos.X, ctx.World.Self.ServerPos.Y);
                if (_castTarget >= 0) RangeRefused(ctx, _castSkill, _castTarget, _castLayer);
                break;
            // a refusal we have no rule for: held like the others, not re-sent every tick
            case InboundKind.CastFail:
                CastsRefused++;
                _refusedUntil = ctx.Now + RefusedCastHoldMs; _castUntil = 0;
                break;
            case InboundKind.CastAborted:
                _castUntil = 0;
                break;
            case InboundKind.BashStop when e.Handle == ctx.World.Self.Handle:
                // the swing stream ended. Re-arm while the target lives - unless the stream landed nothing: then the
                // game refused the start (out of its reach) and re-arming from the same spot only repeats it. Two
                // such refusals in a row stop the bash and raise CAST_RESULT(-1, L_OUT_OF_RANGE) so the brain closes in.
                // (a stream that ended because its target died is no refusal)
                if (_bashWanted && ctx.World.Entities.SlotOf(_bashTarget) is var bt && (bt < 0 || ctx.World.Entities.IsDead(bt))) { _refusedStarts = 0; }
                else if (_bashWanted)
                {
                    if (_landedSinceStart) { _refusedStarts = 0; _rearm = true; }
                    // ceased inside the login guard: no refusal by range - re-armed once the guard ends
                    else if (GameRules.LoginGuardLeftMs(ctx) > 0) _rearm = true;
                    // our own skill ends the swing stream (the game ceases it as the skill starts): no refusal - re-arm.
                    // Three skills back to back drew three such ceases with nothing landed between them, read as refused
                    // starts: a re-sync step away and back in most of NextA's fights (EldCem01 00:28:19-00:28:22)
                    else if (Casting(ctx.Now)) _rearm = true;
                    else if (++_refusedStarts >= 2)
                    {
                        // only when nothing else explains it: a target that moves slides out of reach and the game ends the
                        // stream (27 steps in an hour on chasing DesertWolfs / Spiders, none a desync - NextA 09:04-09:24), and a
                        // MOVEFAIL just now already gave us the game's position (a step 150 ms after a correction, 09:08:57)
                        // (a ranged swing across an attack block is refused the same way: no desync - the brain closes in)
                        if (InBashReachNow(ctx, _bashTarget) && TargetStanding(ctx, _bashTarget) && ctx.Now - ctx.Move.LastMoveFailAt > ResyncGapMs
                            && GameRules.SwingLineClear(ctx, ctx.World.Entities.SlotOf(_bashTarget)))
                            ResyncStep_(ctx, _bashTarget, _bashLayer, "swing starts", true);
                        _bashWanted = false; _rearm = false; _refusedStarts = 0;
                        ctx.Events.Raise(EventKind.CastResult, -1, (long)LocalRefusal.OutOfRange);
                        RefusedTarget = _bashTarget; RefusedAt = ctx.Now;
                    }
                    else _rearm = true;
                }
                _landedSinceStart = false;
                if (ctx.Log.IsEnabled(LogCategory.Combat, LogLevel.Info) && ctx.World.Entities.SlotOf(_bashTarget) is var bs and >= 0)
                {
                    var (tx, ty) = ctx.World.Entities.Pos(bs, ctx.Now);
                    var (px, py) = ctx.World.Self.Pos;
                    ctx.Log.Log(LogCategory.Combat, LogLevel.Info, $"cease fire on {_bashTarget}: us ({px:0},{py:0}) server ({ctx.World.Self.ServerPos.X},{ctx.World.Self.ServerPos.Y}) target ({tx:0},{ty:0}) moving {ctx.World.Entities.Velocity(bs, ctx.Now).Vx:0.#} dist {MoveController.Dist(px, py, tx, ty):0} reach {GameRules.BashReach(ctx.World.Entities.BodyOf(bs), GameRules.Weapon(ctx)):0}");
                }
                break;
            case InboundKind.EntityLeft when e.Handle == _assertedTarget:
            case InboundKind.EntityDied when e.Handle == _assertedTarget:
                _assertedTarget = -1;
                break;
            case InboundKind.MapLink or InboundKind.MapLoginAck or InboundKind.Revive:
                _assertedTarget = -1; _bashWanted = false; _bashTarget = -1; _castUntil = 0; _refusedUntil = 0; _fightStart = -1;
                break;
        }
    }
}

/// <summary>Why <see cref="GameRules.CanUse"/> said no (the Lua `skills.R_*` codes).</summary>
public enum CanUseReason : byte
{
    Ok, NotLearned, Cooldown, Sp, Hp, Dead, State, Mounted, Casting, Moving, Weapon, Target, Range, LineOfFire, Map,
    /// <summary>The target spawned in view moments ago: the game refuses skills at it (0x0FCD) for a learned window.</summary>
    Spawning,
    /// <summary>We entered the map moments ago: the game refuses our casts (0x0FC1) for a learned window.</summary>
    JustEntered,
    /// <summary>The skill demands souls (ActiveSkill DemandSoul) and the target does not hold that many of ours (0x0FD3).</summary>
    Souls,
    /// <summary>A learned skill of the same cooldown group with the same state does more damage: use that one
    /// (<see cref="CombatController.Superseded"/>).</summary>
    Superseded,
}

/// <summary>Weapon class for reach.</summary>
public enum WeaponClass : byte { Melee, Bow, Crossbow, Staff, Wand, None }

/// <summary>The game's rules in one tested place (REVIEW section 5; each stated as measured behaviour).</summary>
/// <summary>A mob's sight (aggro shape): a circle of its detect radius centred <see cref="SightAhead"/> r ahead along its
/// facing; mobs ignore a player more than <see cref="GameRules.MobIgnoresLevelGap"/> levels above them.</summary>
public static class MobSight
{
    /// <summary>The detect radius before any mob has been measured (bot behaviour: the last fallback only).</summary>
    public const double DetectPrior = 300;
    /// <summary>The mob id the knowledge store pools every mob's sightings under: most mob types see about as far as
    /// each other (operator 2026-11-29), so a type not measured yet sees like the measured ones, not like nothing (the
    /// pull judge skipped unmeasured mobs and NextA met 4 at once after the sight radii were relearned).</summary>
    public const int PooledMob = Fiesta.Bot.Services.KnowledgeStore.PooledMob;
    /// <summary>Sight radius of a mob type: its own estimate once it has one, else what the measured types see typically
    /// (the median of their estimates weighted by their readings), else the pooled bound over all sightings, else
    /// <see cref="DetectPrior"/>.</summary>
    public static double Detect(AgentContext ctx, int mobId)
    {
        if (mobId >= 0 && ctx.Fact(mobId, MobFact.DetectRadius) is { Samples: > 0 } own) return own.Value;
        var typical = Typical(ctx);
        if (typical > 0) return typical;
        return ctx.Fact(PooledMob, MobFact.DetectRadius) is { Samples: > 0 } all ? all.Value : DetectPrior;
    }

    // The pooled estimate is the largest reading over every type (fenced): a bound for the farthest-seeing type, and every
    // unmeasured mob became that type - 362 u (a 507 u circle with the facing unknown) after the relearn, so each Kebing of
    // RouCos03's camp 'joined' every pull and 'saw' every rest spot, and L1Archer stood 8 min (22:39-22:47). Types see about
    // as far as each other (operator 2026-11-29): the typical one is their median. Kept per store, refreshed as types are
    // measured (and every TypicalRefreshMs, as their estimates grow).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, TypicalCache> _typical = new();
    private sealed class TypicalCache { public int Count = -1; public long At = long.MinValue / 2; public double Value = -1; }
    /// <summary>How often the typical sight radius is recomputed while the measured types stay the same (bot behaviour).</summary>
    public const long TypicalRefreshMs = 60_000;
    private static double Typical(AgentContext ctx)
    {
        var c = _typical.GetOrCreateValue(ctx.Knowledge);
        // the cheap check first, no lock and no store walk: Detect runs for every mob of every burst, and asking the store
        // for its measured types each time (a ConcurrentDictionary Count takes every bucket lock) suspended L1Archer's and
        // L1Cleric's brains on their tick budget (p99 18 ms, 22:55)
        if (ctx.Now - Volatile.Read(ref c.At) < TypicalRefreshMs) return c.Value;
        var ids = ctx.Knowledge.MobsWith(MobFact.DetectRadius);
        lock (c)
        {
            if (ctx.Now - c.At < TypicalRefreshMs) return c.Value;
            // each type's estimate is a lower bound that rises toward its true radius with its readings: weighted by them
            // (one-reading types sat at 80-145 u, the 6-13-reading ones at 220-260)
            var vals = new List<(double V, int W)>(ids.Count);
            var total = 0;
            foreach (var id in ids)
                if (id >= 0 && ctx.Knowledge.Mob(id, MobFact.DetectRadius) is { Samples: > 0 } e && e.Value > 0) { vals.Add((e.Value, e.Samples)); total += e.Samples; }
            vals.Sort((a, b) => a.V.CompareTo(b.V));
            c.Value = -1;
            for (int i = 0, acc = 0; i < vals.Count; i++) { acc += vals[i].W; if (acc * 2 >= total) { c.Value = vals[i].V; break; } }
            c.Count = ids.Count; Volatile.Write(ref c.At, ctx.Now);   // the value first, then its time (the unlocked reader)
            return c.Value;
        }
    }
    /// <summary>How far a mob type chases from where its chase began (<see cref="LeashLearner"/>): its own estimate once it
    /// has one, else the pooled one over all mobs, else -1 (unknown).</summary>
    public static double ChaseRange(AgentContext ctx, int mobId)
    {
        if (mobId >= 0 && ctx.Fact(mobId, MobFact.ChaseRange) is { Samples: > 0 } own) return own.Value;
        return ctx.Fact(PooledMob, MobFact.ChaseRange) is { Samples: > 0 } all ? all.Value : -1;
    }
    /// <summary>Share of the radius the centre sits ahead of the mob (~1.4 r ahead, ~0.6 r behind).</summary>
    public const double SightAhead = 0.4;
    /// <summary>The circle; with the facing unknown (or anyFacing, for a walk that passes later when the mob may have
    /// turned) a circle of (1 + SightAhead) r round the mob, which holds the shape for every facing.</summary>
    public static (double Cx, double Cy, double R) Circle(AgentContext ctx, int sl, bool anyFacing = false)
    {
        var w = ctx.World;
        var r = Detect(ctx, w.Entities.MobId(sl));
        var (mx, my) = w.Entities.Pos(sl, ctx.Now);
        if (anyFacing || w.Entities.Facing(sl) is not { } f) return (mx, my, (1 + SightAhead) * r);
        return (mx + f.Item1 * SightAhead * r, my + f.Item2 * SightAhead * r, r);
    }
    /// <summary>Would the mob pick us at all (level gap; a gather object never does)?</summary>
    /// <remarks>A mob on the players' side (MobInfo IsPlayerSide: a town guard) never comes for us: counted, a lv-150 Town
    /// Guard bent NextA's walks round its sight at weight 87 and re-planned them as each came into view (Urg 15:33).</remarks>
    public static bool Notices(AgentContext ctx, int sl) => !GameRules.IsGather(ctx, sl)
        && ctx.Data.Mob(ctx.World.Entities.MobId(sl)) is not { IsPlayerSide: true }
        && ctx.World.Entities.Level(sl) + GameRules.MobIgnoresLevelGap >= ctx.World.Self.Level;

    /// <summary>Walks shorter than this are not bent round sight circles (a step to a target, a loot hop).</summary>
    public const double AvoidMinWalk = 300;
    /// <summary>How far beside the straight line a mob is still considered for a walk.</summary>
    public const double AvoidMargin = 1200;
    /// <summary>At most this many circles go to a path search (the nearest to the line).</summary>
    public const int AvoidMax = 48;

    /// <summary>The sight circles a walk from (fx,fy) to (tx,ty) should stay out of: live mobs that would notice us and
    /// are not on us already (those we run from or fight), weighted 1 plus the levels they have over us - waking a
    /// stronger mob costs more. Null when there are none or the walk is short.</summary>
    /// <summary>The circle a walk should stay out of for one mob (null: it is on us already, or would not notice us): its
    /// sight circle, weighted 1 plus the levels it has over us. Faster than the mob (mounted), it may see us but cannot
    /// catch us unless we pass inside the circle of points it reaches before we do from the moment it sees us (the
    /// Apollonius circle of speed ratio k from its sight edge, radius ~ k r / (1 - k^2)), plus its reach - so a rider
    /// threads between mobs a walker must go round.</summary>
    public static PathAvoid? AvoidCircle(AgentContext ctx, int sl)
    {
        var w = ctx.World;
        if ((w.KindOf(sl, ctx.Now) & EntityKind.Aggro) != 0 || !Notices(ctx, sl)) return null;
        // a gather object (herb, ore, wood) never attacks: a MINE6 re-planned a walk every 1.5 s for nothing (19:34)
        if (ctx.Data.Mob(w.Entities.MobId(sl)) is { } gm && GameRules.GatherTypes.Contains(gm.Type)) return null;
        var (cx, cy, r) = Circle(ctx, sl, anyFacing: true);
        // outrunning it counts only while we keep moving: a type measured to disable us (StunLearner -> DisabledShare) stops
        // the ride with one hit from its reach, and the rest of the room arrives. L1Mage rode a re-planned path past an
        // ArchMageBook (its stun 37 % of a fight) inside its sight, was stunned 5 s on the mount and died under 9 skeletons
        // 2-9 levels below it (RouTemDn02 06:43:16-24). Its full sight circle stands, as for a walker.
        // (... or one that disabled a teammate: Team.IsDisabler)
        var mid = w.Entities.MobId(sl);
        // (... and one whose hits root us: a root stops the ride as a stun does - L1Cleric rode through EldPriDn01's Nox ground
        // with 10 behind it, a Nox's entangle held it 6 s in the saddle (its type had held us 22 times) and it died, 22:07:13-17)
        var rec = w.Economy.Mob(mid);
        var catchR = rec.DisabledShare > 0 || rec.Roots > 0 || ctx.Team.IsDisabler(mid) ? double.MaxValue : CatchRadius(ctx, sl, r);
        if (catchR < r) r = catchR;
        return new PathAvoid(cx, cy, r, 1 + Math.Max(0, w.Entities.Level(sl) - w.Self.Level));
    }

    public static List<PathAvoid>? ForWalk(AgentContext ctx, double fx, double fy, double tx, double ty)
    {
        var len = MoveController.Dist(fx, fy, tx, ty);
        if (len < AvoidMinWalk) return null;
        var w = ctx.World;
        var s = ctx.Scratch(1024);
        var n = w.Grid.Query((fx + tx) / 2, (fy + ty) / 2, len / 2 + AvoidMargin, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
        List<PathAvoid>? list = null;
        for (var i = 0; i < n; i++)
        {
            if (AvoidCircle(ctx, s[i]) is not { } c) continue;
            if (SegDist(c.X, c.Y, fx, fy, tx, ty) > c.R + AvoidMargin) continue;
            (list ??= new()).Add(c);
        }
        if (list is { Count: > AvoidMax })
        {
            list.Sort((a, b) => SegDist(a.X, a.Y, fx, fy, tx, ty).CompareTo(SegDist(b.X, b.Y, fx, fy, tx, ty)));
            list.RemoveRange(AvoidMax, list.Count - AvoidMax);
        }
        return list;
    }
    private static double SegDist(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        var t = l2 <= 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0, 1);
        return MoveController.Dist(px, py, ax + t * dx, ay + t * dy);
    }

    /// <summary>The first mob that would notice us (not on us yet, not a gather object) whose sight - its full circle, any
    /// facing - a walk ON FOOT from where we stand to (tx,ty) passes through; -1 none. On foot nothing is outrun, so no catch
    /// radius shrinks it (AvoidCircle's, taken at our speed now, is a rider's when we ride).</summary>
    public static int FootWalkSeenBy(AgentContext ctx, double tx, double ty)
    {
        var w = ctx.World; var (fx, fy) = w.Self.Pos;
        var len = MoveController.Dist(fx, fy, tx, ty);
        var s = ctx.Scratch(1024);
        var n = w.Grid.Query((fx + tx) / 2, (fy + ty) / 2, len / 2 + AvoidMargin, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
        for (var i = 0; i < n; i++)
        {
            var sl = s[i];
            if ((w.KindOf(sl, ctx.Now) & EntityKind.Aggro) != 0 || !Notices(ctx, sl) || GameRules.IsGather(ctx, sl)) continue;
            var (cx, cy, r) = Circle(ctx, sl, anyFacing: true);
            if (SegDist(cx, cy, fx, fy, tx, ty) < r) return w.Entities.HandleOf(sl);
        }
        return -1;
    }

    /// <summary>A mob's reach before it is measured (world units, bot behaviour).</summary>
    public const double ReachPrior = 60;
    /// <summary>Below this speed ratio (the mob's run speed over ours) a mob that sees us is outrun.</summary>
    public const double OutrunRatio = 0.9;
    /// <summary>How close a walk may pass a mob that sees us from <paramref name="sight"/> and still not be caught: the
    /// Apollonius radius k sight / (1 - k^2) for k = its run speed (MobInfo) over ours, plus its reach and our body;
    /// double.MaxValue when we are not clearly faster.</summary>
    public static double CatchRadius(AgentContext ctx, int sl, double sight)
    {
        var w = ctx.World;
        var vb = w.Self.RunSpeed;
        var vm = ctx.Data.Mob(w.Entities.MobId(sl)) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
        if (vb <= 0 || vm <= 0) return double.MaxValue;
        var reach = Reach(ctx, w.Entities.MobId(sl));
        return CatchRadius(vm / vb, sight, reach);
    }
    /// <summary>How far a mob type hits from: the farther of its swing reach and its spell reach (learned), else
    /// <see cref="ReachPrior"/>. Outrunning a caster does not take us out of its spells: NextA rode past two MasicStaffs
    /// (swing reach 10 u) that hit it for 330 each from range, 1124 HP gone in 2.5 s (EldCem01 11:20:41-44).</summary>
    public static double Reach(AgentContext ctx, int mobId)
    {
        var swing = ctx.Fact(mobId, MobFact.Reach) is { Samples: > 0 } re ? re.Value : -1;
        var spell = ctx.Fact(mobId, MobFact.SpellReach) is { Samples: > 0 } sp ? sp.Value : -1;
        var r = Math.Max(swing, spell);
        return r >= 0 ? r : ReachPrior;
    }
    /// <summary>The catch radius for speed ratio k (mob over us), sight radius and reach (double.MaxValue: not outrun).</summary>
    public static double CatchRadius(double k, double sight, double reach)
        => k >= OutrunRatio || k <= 0 ? double.MaxValue : k * sight / (1 - k * k) + reach + GameRules.PlayerBody;
}

public static class GameRules
{
    /// <summary>A quest give-up is refused (QUEST_GIVE_UP_ACK 0x0B49) for this long after our last quest dialogue answer
    /// (QUEST_SCRIPT_CMD_ACK); taken after it (game rule: L1Archer's and L1Cleric's board prunes asked 0.25 s after an
    /// accept talk and were refused, L1Archer's retry 2.5 min later was taken; 2026-12-03).</summary>
    public const long GiveUpAfterTalkMs = 10_000;
    /// <summary>A mob ignores a player more than this many levels above it (observed: lv-17 mobs never turn on a lv-29).</summary>
    public const int MobIgnoresLevelGap = 10;
    /// <summary>The equipment slots that hold combat gear (the client's item-equip enum: hat 1, necklace 6, body 7, left hand 10,
    /// right hand 12, bracelet 14, left / right ring 15 / 16, leg 19, shoes 21, earring 23). The others are cosmetics and pets
    /// - the costume accessories (8, 11, 13, 20, 22, 27, 29), back 9, tail 18, mouth 24, eye 26, effect 17, face tattoo 5 and
    /// the mini pets (25, 28): premium items the bots do not use (operator 2026-12-01). Scored by stats alone, a pet read as an
    /// upgrade in its empty slot and L1Mage bought '[Auto] Mini Chick (Permanent)' (05:27).</summary>
    public static readonly HashSet<int> GearSlots = [1, 6, 7, 10, 12, 14, 15, 16, 19, 21, 23];
    /// <summary>Does this equip slot hold combat gear (<see cref="GearSlots"/>)?</summary>
    public static bool IsGearSlot(int equip) => GearSlots.Contains(equip);
    /// <summary>The ring slots (left 15, right 16): a ring may go into either.</summary>
    public static readonly int[] RingSlots = [15, 16];
    private static readonly int[][] OneSlot = Enumerable.Range(0, 32).Select(i => new[] { i }).ToArray();
    /// <summary>The equipment slots a piece of this slot may go into: both ring slots for a ring, else its own. The game puts an
    /// equipped piece into the first of them that is empty, and replaces the first only when none is (a second ring goes on
    /// the free ring slot; the equip request names the bag slot only).</summary>
    public static int[] EquipLocations(int equip) => equip is 15 or 16 ? RingSlots : (uint)equip < OneSlot.Length ? OneSlot[equip] : [equip];
    /// <summary>A player's body size.</summary>
    public const double PlayerBody = 50;
    /// <summary>A soul stone's cooldown (HP and SP alike): always exactly 7 s - player knowledge from the operator
    /// (2026-11-28); no client table or ack carries it.</summary>
    public const long SoulStoneCooldownMs = 7000;
    // ---- the game client's range rules (its GetSkillableDistance / GetAttackableDistance and their callers):
    //   skill: a mob target adds its body (MobInfo AbsoluteSize * 50 / 1000) to the skill's Range, a character target 50,
    //   no target nothing, no skill row 50; it is cast while Range + 50 exceeds the distance, else walked to Range - 1.
    //   auto-attack: a gather object (MobInfo Type 8, 9, 10, 21, 22) 10, a mob its body (+ 450 for a bow), a character
    //   50 (450 for a bow); started within that + 50 - 10, else walked to that - 1.
    /// <summary>What the client adds to a skill's range for a character target, and the slack a cast is allowed.</summary>
    public const double ClientSlack = 50;
    /// <summary>A bow's extra auto-attack reach in the client's rule.</summary>
    public const double BowExtra = 450;
    /// <summary>The auto-attack reach of a gather object (the client's fixed 10).</summary>
    public const double GatherReach = 10;
    /// <summary>The client's swing start tolerance: within attackable + 50 - 10.</summary>
    public const double SwingStartSlack = ClientSlack - 10;
    /// <summary>MobInfo Type values the client treats as gather objects (fixed auto-attack reach).</summary>
    public static readonly HashSet<int> GatherTypes = [8, 9, 10, 21, 22];
    /// <summary>Is the entity in slot sl a gather object (herb, flower, tree: it never attacks, sees or chases)?</summary>
    /// <summary>A production skill counts as learned as the client counts it (Skill::IsLearnProdSkill, client 0x0069EF40):
    /// a skill named Herbing or WoodCutting always - every character gathers herbs, mushrooms and wood (operator
    /// 2026-12-04) - else when it is in our skill list. Read from the client binary, not the data: the Gather table names
    /// the skill and its tools ('-' none for herbs and wood), the client waives the skill by name.</summary>
    public static bool ProdSkillLearned(AgentContext ctx, int skillId)
        => ctx.Data.Skill(skillId)?.InxName is "Herbing" or "WoodCutting" || ctx.World.Skills.Has(skillId);
    public static bool IsGather(AgentContext ctx, int sl) => ctx.Data.Mob(ctx.World.Entities.MobId(sl)) is { } m && GatherTypes.Contains(m.Type);
    /// <summary>The gather kind of a MobInfo Type (Gather.shn Type), as the client's GatherInfoTable::MapMobTypeToGatherType
    /// maps it for a resource: MT_HERB 9 / MT_BOX_HERB 21 herbing (0), MT_WOOD 10 woodcutting (2), the rest (MT_MINE 8,
    /// MT_BOX_MINE 22) mining (1); -1 for a type that is no gather object.</summary>
    public static int GatherKind(int mobType) => !GatherTypes.Contains(mobType) ? -1 : mobType is 9 or 21 ? 0 : mobType == 10 ? 2 : 1;
    /// <summary>Maximum distance between our move's `from` and the game's position.</summary>
    public const double MoveFromTolerance = 200;
    /// <summary>A mob further than this from its spawn stops acquiring new targets.</summary>
    public const double HomeAcquireLimit = 3000;

    /// <summary>Body size of a mob (MobInfo AbsoluteSize * 50 / 1000).</summary>
    public static double MobBody(MobInfoRow mob) => mob.AbsoluteSize * 50.0 / 1000.0;
    /// <summary>A bow or crossbow (a ranged swing).</summary>
    public static bool IsBow(WeaponClass w) => w is WeaponClass.Bow or WeaponClass.Crossbow;
    /// <summary>A ranged swing needs the line to its target clear of attack blocks, as a skill does: L1Archer's bow swings
    /// at a JewelTombRaider were refused at 273-365 u across a block its Multi-Shot had just taught (RouTemDn01 02:03).
    /// Always true for melee.</summary>
    public static bool SwingLineClear(AgentContext ctx, int slot)
    {
        if (slot < 0 || !IsBow(Weapon(ctx))) return true;
        var (tx, ty) = ctx.World.Entities.Pos(slot, ctx.Now);
        return LineOfFire(ctx.Nav.Layer(ctx.World.Map.MapName), ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y, tx, ty);
    }
    /// <summary>The client's attackable distance to a mob of this body (not a gather object).</summary>
    public static double Attackable(double mobBody, WeaponClass weapon) => mobBody + (IsBow(weapon) ? BowExtra : 0);
    /// <summary>The client's attackable distance to an entity in view.</summary>
    public static double Attackable(AgentContext ctx, int slot)
    {
        var w = ctx.World; var weapon = Weapon(ctx);
        if ((w.Entities.Kind(slot) & EntityKind.Mob) == 0) return IsBow(weapon) ? BowExtra : ClientSlack;   // a character
        if (ctx.Data.Mob(w.Entities.MobId(slot)) is { } mi && GatherTypes.Contains(mi.Type)) return GatherReach;
        return Attackable(w.Entities.BodyOf(slot), weapon);
    }
    /// <summary>Auto-attack keep reach (a running swing stream): the client's attackable + 50.</summary>
    public static double BashReach(double targetBody, WeaponClass weapon) => Attackable(targetBody, weapon) + ClientSlack;
    /// <summary>Auto-attack start reach: the client's attackable + 50 - 10.</summary>
    public static double BashStartReach(double targetBody, WeaponClass weapon) => Attackable(targetBody, weapon) + SwingStartSlack;
    /// <summary>The client's skillable distance: Range + the mob's body (mob), Range + 50 (character), Range (no target).</summary>
    public static double Skillable(ActiveSkillRow? skill, double mobBody, bool targetIsMob, bool hasTarget)
        => skill is null ? ClientSlack : !hasTarget ? skill.Range : targetIsMob ? mobBody + skill.Range : skill.Range + ClientSlack;
    /// <summary>The client's skillable distance to an entity in view.</summary>
    public static double Skillable(AgentContext ctx, ActiveSkillRow? skill, int slot)
        => slot < 0 ? Skillable(skill, 0, false, false)
            : Skillable(skill, ctx.World.Entities.BodyOf(slot), (ctx.World.Entities.Kind(slot) & EntityKind.Mob) != 0, true);
    /// <summary>The distance a skill is cast within on a mob of this body: skillable + 50 (the client casts while that
    /// exceeds the distance).</summary>
    public static double SkillReach(ActiveSkillRow skill, double mobBody) => Skillable(skill, mobBody, true, true) + ClientSlack;
    /// <summary>A move destination is accepted when any tile of its 3x3 block is walkable.</summary>
    public static bool MoveTargetAccepted(BlockLayer layer, double x, double y)
    {
        var (tx, ty) = BlockLayer.ToTile(x, y);
        for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++) if (!layer.Blocked(tx + dx, ty + dy)) return true;
        return false;
    }
    /// <summary>A straight segment is refused only at two consecutive 10 u samples that are blocked with all four 10 u
    /// neighbours blocked.</summary>
    public static bool MoveSegmentAccepted(BlockLayer layer, double fx, double fy, double tx, double ty)
    {
        var d = Math.Sqrt((tx - fx) * (tx - fx) + (ty - fy) * (ty - fy));
        var n = Math.Max(1, (int)(d / 10));
        var prevBad = false;
        for (var i = 0; i <= n; i++)
        {
            double x = fx + (tx - fx) * i / n, y = fy + (ty - fy) * i / n;
            var bad = !layer.WalkableWorld(x, y) && !layer.WalkableWorld(x + 10, y) && !layer.WalkableWorld(x - 10, y)
                      && !layer.WalkableWorld(x, y + 10) && !layer.WalkableWorld(x, y - 10);
            if (bad && prevBad) return false;
            prevBad = bad;
        }
        return true;
    }
    /// <summary>Line of fire through the attack-block layer and the attack blocks learned from refusals (always clear on
    /// maps with neither).</summary>
    public static bool LineOfFire(BlockLayer? layer, double fx, double fy, double tx, double ty)
    {
        if (layer is null || (!layer.HasAttackLayer && !layer.HasLearnedAttack)) return true;
        var d = Math.Sqrt((tx - fx) * (tx - fx) + (ty - fy) * (ty - fy));
        var n = Math.Max(1, (int)(d / 6.25));
        for (var i = 0; i <= n; i++)
        {
            var (x, y) = BlockLayer.ToTile(fx + (tx - fx) * i / n, fy + (ty - fy) * i / n);
            if (layer.AttackBlocked(x, y) || layer.LearnedAttackBlocked(x, y)) return false;
        }
        return true;
    }
    /// <summary>Distance left before a chasing mob gives up (chase-distance estimate from its last-hit point).</summary>
    public static double LeashLeft(double mobX, double mobY, double lastHitX, double lastHitY, double chaseDistance)
        => chaseDistance < 0 ? -1 : Math.Max(0, chaseDistance - Math.Sqrt((mobX - lastHitX) * (mobX - lastHitX) + (mobY - lastHitY) * (mobY - lastHitY)));

    /// <summary>Weapon class of our equipped weapon (ItemInfo WeaponType of equip slot 12 = right hand by the
    /// 2016 equipment order; bow types read from the item name space are not hardcoded: unknown = melee).</summary>
    public static WeaponClass Weapon(AgentContext ctx) => WornWeapon(ctx)?.WeaponType switch
    {
        WtBow => WeaponClass.Bow,
        WtCrossbow => WeaponClass.Crossbow,
        _ => WeaponClass.Melee,
    };

    // the client's WeaponTypeEnum (ItemInfo WeaponType) and WeaponDemandType (ActiveSkill DemandType)
    private const int WtBow = 2, WtStaff = 3, WtMace = 5, WtCrossbow = 10, WtWand = 11, WtHammer = 13,
        WtInvincibleHammer = 16, WtDualSword = 17, WtClaw = 18, WtBlade = 19;
    private const int DtOneHand = 0, DtTwoHand = 1, DtAll = 2, DtWeapon = 3, DtHammer = 4, DtMace = 5, DtNone = 6, DtShield = 7,
        DtBow = 8, DtCrossbow = 9, DtStaff = 10, DtWand = 11, DtClaw = 12, DtDualSword = 13, DtBlade = 14;
    private const int MaxEquipSlots = 64;

    /// <summary>The weapon we wear (the first equipped item with a WeaponType), null bare-handed.</summary>
    public static ItemInfoRow? WornWeapon(AgentContext ctx)
    {
        for (var slot = 0; slot < MaxEquipSlots; slot++)
            if (ctx.World.Bag.Equipped(slot) is >= 0 and var item && ctx.Data.Item(item) is { WeaponType: > 0 } it) return it;
        return null;
    }

    /// <summary>Does what we wear meet a skill's weapon demand (ActiveSkill DemandType)? Slice and Dice wants a one-handed
    /// weapon: with an axe worn the game refuses it, yet the bot had it in every burst plan (NextA, 17:0x).</summary>
    public static bool WeaponMeets(AgentContext ctx, int demand) => WeaponMeets(ctx, WornWeapon(ctx), demand);
    /// <summary>Would weapon <paramref name="w"/> (null: bare-handed) meet a skill's weapon demand (a shield demand asks what
    /// we wear)?</summary>
    public static bool WeaponMeets(AgentContext ctx, ItemInfoRow? w, int demand)
    {
        if (demand is DtAll or DtNone) return true;
        if (demand == DtShield)
        {
            for (var slot = 0; slot < MaxEquipSlots; slot++)
                if (ctx.World.Bag.Equipped(slot) is >= 0 and var item && ctx.Data.Item(item) is { ShieldAc: > 0 }) return true;
            return false;
        }
        if (w is null) return false;
        return demand switch
        {
            DtOneHand => !w.TwoHand,
            DtTwoHand => w.TwoHand,
            DtWeapon => true,
            DtHammer => w.WeaponType is WtHammer or WtInvincibleHammer,
            DtMace => w.WeaponType == WtMace,
            DtBow => w.WeaponType == WtBow,
            DtCrossbow => w.WeaponType == WtCrossbow,
            DtStaff => w.WeaponType == WtStaff,
            DtWand => w.WeaponType == WtWand,
            DtClaw => w.WeaponType == WtClaw,
            DtDualSword => w.WeaponType == WtDualSword,
            DtBlade => w.WeaponType == WtBlade,
            _ => true,
        };
    }

    /// <summary>Ms until a mob that spawned in our view takes skills (0 = now): observed, skills at a mob that has just
    /// spawned are refused 0x0FCD ("Skill has not been finished normally.") for about 2 s - learned per mob from the
    /// refused and accepted casts (the value over all mobs for one never fought; nothing known = try).</summary>
    public static long SpawnGuardLeftMs(AgentContext ctx, int slot)
    {
        var at = ctx.World.Entities.SpawnedAt(slot);
        if (at < 0) return 0;
        var mob = ctx.World.Entities.MobId(slot);
        var g = ctx.Knowledge.Mob(mob, MobFact.SpawnRefused);
        if (g.Samples == 0) g = ctx.Knowledge.Mob(-1, MobFact.SpawnRefused);
        if (g.Samples == 0 || g.Value <= 0) return 0;
        // refused at least as late as casts were taken: the evidence contradicts itself, no guard to wait out
        if (TakenBound(ctx, mob) is var tb and >= 0 && g.Value >= tb) return 0;
        return Math.Max(0, (long)Math.Ceiling(g.Value) - (ctx.Now - at));
    }

    // the earliest age after a spawn a cast at this mob type (else at any) was taken; -1 never seen
    internal static double TakenBound(AgentContext ctx, int mob)
    {
        var t = ctx.Knowledge.Mob(mob, MobFact.SpawnTaken);
        if (t.Samples == 0) t = ctx.Knowledge.Mob(-1, MobFact.SpawnTaken);
        return t.Samples > 0 && t.Value > 0 ? t.Value : -1;
    }

    /// <summary>Ms until our casts are taken after our map entry (0 = now): observed, casts right after a map entry are
    /// refused 0x0FC1 ("Cannot use the skill right after logging in."); learned from the refused ones (nothing known = try).</summary>
    public static long LoginGuardLeftMs(AgentContext ctx)
    {
        var at = ctx.World.Self.SpawnedAt;
        if (at < 0) return 0;
        var g = ctx.Knowledge.Mob(-1, MobFact.LoginRefused);
        if (g.Samples == 0 || g.Value <= 0) return 0;
        return Math.Max(0, (long)Math.Ceiling(g.Value) - (ctx.Now - at));
    }

    /// <summary>EMPOWALLOC_ACK's 'done' (seen live: the skill list that followed showed the points placed).</summary>
    public const int EmpowAllocOk = 0x0881;

    /// <summary>Does an abnormal state on us forbid attacking and casting now (client data: its no-act action)?</summary>
    public static bool Stunned(AgentContext ctx)
    {
        if (ctx.Data is not ClientData cd) return false;
        var self = ctx.World.Self;
        for (var i = 0; i < self.AbstateCount; i++)
        {
            var (id, until) = self.AbstateAt(i);
            if (until > ctx.Now && cd.IsNoActState(id)) return true;
        }
        return false;
    }

    /// <summary>The abstate under which a soul finisher needs no souls: while it is up the game takes the finisher without
    /// them and the abstate is used up instead (abstate index 0x18A).</summary>
    public const int SoulsWaivedAbstate = 0x18A;

    /// <summary>The generic usability check behind Lua `canUse` (API_SPEC 2.5.1). Objective only: no policy.</summary>
    public static CanUseReason CanUse(AgentContext ctx, int skillId, int targetHandle)
    {
        var w = ctx.World; var self = w.Self;
        var sk = ctx.Data.Skill(skillId);
        if (sk is null || !w.Skills.Has(skillId)) return CanUseReason.NotLearned;
        if (ctx.Combat.Superseded(ctx, skillId)) return CanUseReason.Superseded;
        if (!WeaponMeets(ctx, sk.DemandType)) return CanUseReason.Weapon;
        if (self.Dead) return CanUseReason.Dead;
        if (w.Skills.ReadyInMs(skillId, sk.DelayGroup, ctx.Now) > 0) return CanUseReason.Cooldown;
        if (sk.Sp > self.Sp) return CanUseReason.Sp;
        if (sk.Hp > 0 && sk.Hp >= self.Hp) return CanUseReason.Hp;
        if (self.Mounted) return CanUseReason.Mounted;
        if (Stunned(ctx)) return CanUseReason.State;
        if (ctx.Combat.Casting(ctx.Now)) return CanUseReason.Casting;
        if (LoginGuardLeftMs(ctx) > 0) return CanUseReason.JustEntered;
        if (targetHandle == self.Handle) return CanUseReason.Ok;
        var s = w.Entities.SlotOf(targetHandle);
        if (s < 0 || w.Entities.IsDead(s)) return CanUseReason.Target;
        // neither a mob nor a character: an NPC, or a scripted object in its NPC phase (the job change's shadow copy of
        // us turns npc between its fights; every cast at it then drew 0x0FCD, 164 in 10 s - NextA 17:34)
        if ((w.Entities.Kind(s) & (EntityKind.Mob | EntityKind.Player)) == 0) return CanUseReason.Target;
        if (SpawnGuardLeftMs(ctx, s) > 0) return CanUseReason.Spawning;
        // a soul finisher needs our souls on this very target: the game refuses it with 0x0FD3 while DemandSoul exceeds the
        // souls we hold on the target, unless abstate 0x18A is up. L1Joker asked for skill 6661
        // 927 times in 51 s at a MiniPinky with no souls on it, every one refused, and never closed to bash it (RouVal01
        // 18:59:41-19:00:32)
        if (sk.DemandSoul > 0 && !self.HasAbstate(SoulsWaivedAbstate, ctx.Now) && (self.SoulTarget != targetHandle || self.Souls < sk.DemandSoul))
            return CanUseReason.Souls;
        var (tx, ty) = w.Entities.Pos(s, ctx.Now);
        var d = MoveController.Dist(self.Pos.X, self.Pos.Y, tx, ty);
        if (d >= Skillable(ctx, sk, s) + ClientSlack) return CanUseReason.Range;
        if (!LineOfFire(ctx.Nav.Layer(w.Map.MapName), self.Pos.X, self.Pos.Y, tx, ty)) return CanUseReason.LineOfFire;
        return CanUseReason.Ok;
    }
}

/// <summary>Learners turn observations into knowledge-store samples (server-only facts, client-legal).</summary>
public interface ILearner
{
    /// <summary>Observe one inbound event with the world as context.</summary>
    void Observe(in InboundEvent evt, AgentContext ctx);
}

/// <summary>Danger marks: where we died, or where a fight took most of our HP (the HP lost summed over the fight, stones
/// healing in between included), with the strongest attacker's level and how many were on us. The route search prices
/// walks through them (operator: learn from damage taken and deaths, deprioritise that leg, allow it back slowly).</summary>
public sealed class DangerLearner : ILearner
{
    /// <summary>A survived fight that took this share of our max HP (summed) marks its spot.</summary>
    public const double HeavyLoss = 0.6;
    private bool _fight;
    private double _lost, _lowHp, _lowX, _lowY, _lastHp = -1;
    private int _attackers, _mobLevel = -1;
    private readonly List<int> _mobTypes = new();
    private (int Map, int Cx, int Cy) _cell = (-1, 0, 0);
    private double _cellX, _cellY;
    private long _cellAt = -1;
    private bool _cellMarked;   // a mark (a death, a fight that took most of our HP) was left while we were in the cell

    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        var w = ctx.World; var self = w.Self;
        if (e.Kind is InboundKind.MapLink or InboundKind.MapLoginAck) { _fight = false; _lastHp = -1; _cell = (-1, 0, 0); return; }
        // the passes the marks are read against (WorldAtlas.AddPass): one for each pass cell we leave, alive and in the world,
        // that left no mark while we were in it - a mark (a death, a fight that took most of our HP) is the bad outcome, so
        // its pass is not also a safe one. Counted on entry, L1Joker's own loop through EldPri01's PriDn01 gate added passes
        // that diluted its own deaths there to 0.01 a pass (02:15-02:18). (Not 'no hit taken': a grind is fought in every
        // cell, almost no pass counted there, and its near-miss marks priced NextA's own Linkfield02 grind 1.31 deaths a
        // pass from 800 u off - 'nothing pays', a 0-exp hand-in taken instead, 02:50)
        if (self.InWorld && !self.Dead && w.Map.MapId >= 0)
        {
            var (px, py) = self.Pos;
            var cell = (w.Map.MapId, (int)Math.Floor(px / WorldAtlas.PassCell), (int)Math.Floor(py / WorldAtlas.PassCell));
            if (cell != _cell)
            {
                if (_cell.Map == cell.Item1 && _cellAt >= 0 && !_cellMarked)
                    ctx.Atlas.AddPass(_cell.Map, _cellX, _cellY, SystemClock.UnixMs(ctx.Now), self.Level);
                _cell = cell; _cellX = px; _cellY = py; _cellAt = ctx.Now; _cellMarked = false;
            }
        }
        if (e.Kind == InboundKind.DeadMenu)
        {
            if (_fight || _attackers > 0) Mark(ctx, true);
            _fight = false; _lastHp = -1;
            return;
        }
        var inCombat = self.InCombat(ctx.Now);
        if (inCombat && !_fight && !self.Dead)
        {
            _fight = true; _lost = 0; _attackers = 0; _mobLevel = -1; _mobTypes.Clear();
            _lowHp = self.Hp; (_lowX, _lowY) = self.Pos;
        }
        if (e.Kind == InboundKind.SelfHp)
        {
            if (_fight && _lastHp >= 0 && self.Hp < _lastHp) _lost += _lastHp - self.Hp;
            _lastHp = self.Hp;
            if (_fight)
            {
                if (self.Hp <= _lowHp) { _lowHp = self.Hp; (_lowX, _lowY) = self.Pos; }
                // who is on us now (the world forgets them at the death menu, so they are counted while it lasts)
                var s = ctx.Scratch(1024); var (px, py) = self.Pos;
                var n = w.Grid.Query(px, py, 1500, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
                int att = 0, lvl = -1;
                for (var i = 0; i < n; i++)
                    if ((w.KindOf(s[i], ctx.Now) & EntityKind.Aggro) != 0)
                    {
                        att++; lvl = Math.Max(lvl, w.Entities.Level(s[i]));
                        var mt = w.Entities.MobId(s[i]);
                        if (mt >= 0 && !_mobTypes.Contains(mt) && _mobTypes.Count < 8) _mobTypes.Add(mt);
                    }
                if (att > _attackers) _attackers = att;
                if (lvl > _mobLevel) _mobLevel = lvl;
            }
        }
        if (_fight && !inCombat && !self.Dead)
        {
            _fight = false;
            if (self.MaxHp > 0 && _lost / self.MaxHp >= HeavyLoss) Mark(ctx, false);
        }
    }

    private void Mark(AgentContext ctx, bool died)
    {
        var self = ctx.World.Self;
        var share = self.MaxHp > 0 ? _lost / self.MaxHp : 0;
        if (died) share = Math.Max(1, share);
        var (x, y) = died ? self.Pos : (_lowX, _lowY);
        _cellMarked = true;   // this cell's pass is the mark's bad outcome, not a safe one (Observe)
        var m = new DangerMark(ctx.World.Map.MapId, x, y, _mobLevel, Math.Max(1, _attackers), share, died, self.Level, self.MaxHp, SystemClock.UnixMs(ctx.Now), self.RunSpeed,
            _mobTypes.Count > 0 ? _mobTypes.ToArray() : null);
        ctx.Atlas.AddMark(m);
        var passes = ctx.Atlas.PassesNear(ctx.World.Map.MapId, x, y, WorldAtlas.MarkRadius, SystemClock.UnixMs(ctx.Now), self.Level);
        ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"DANGER MARK on {ctx.World.Map.MapName} at ({x:0},{y:0}): {passes:0.#} passes within {WorldAtlas.MarkRadius:0} u by bots at or below our level (faded)");
        ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"DANGER MARK on {ctx.World.Map.MapName} at ({x:0},{y:0}): {(died ? "died" : "survived")}, lost {share * 100:0} % of max HP to {Math.Max(1, _attackers)} mob(s), strongest lv {_mobLevel}, we lv {self.Level} at speed {self.RunSpeed:0}{(self.Mounted ? " (mounted)" : "")} - routes through it cost more until we outgrow it");
    }
}

/// <summary>Who disables us: a no-act state (stun, fear) landing on us is charged to the mob type whose hit on us arrives
/// in the same frame (the game sends the state with the swing or skill hit that brings it - before or after it), else, no
/// hit within <see cref="PairMs"/> either side, to every type on us. A LightingViVi's swing brought StaMob3Stun (6 s) on
/// NextA in one frame (EldPri01 02:53:21.881); spread over every type on us, the VampireBats beside it took the same share
/// and the ViVi's read low - the burst committed 5 s before the stun that killed NextA.</summary>
public sealed class StunLearner : ILearner
{
    /// <summary>How far apart a state and a hit may land and still be one (ms; a frame, bot behaviour).</summary>
    public const long PairMs = 100;
    private long _hitAt = -1;
    private int _hitMob = -1, _hitH = -1;
    private int _state = -1;
    private long _stateMs, _stateAt;
    private bool _fear, _root, _slow;

    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        var w = ctx.World; var me = w.Self.Handle; var now = ctx.Now;
        if (_state >= 0 && now - _stateAt > PairMs) { Spread(ctx); _state = -1; }
        if (e.Kind is InboundKind.Damage or InboundKind.SkillDamage && me >= 0 && e.Handle2 == me)
        {
            var s = w.Entities.SlotOf(e.Handle);
            if (s < 0 || w.Entities.Mob[s] < 0) return;
            _hitAt = now; _hitMob = w.Entities.Mob[s]; _hitH = e.Handle;
            if (_state >= 0) { Charge(ctx, _hitMob, _hitH, "the hit after it"); _state = -1; }
            return;
        }
        if (e.Kind != InboundKind.SelfAbstate || !(e.Handle < 0 || e.Handle == me || me < 0) || e.B != 1 || e.C <= 0) return;
        // (a no-move state - an entangle - is charged too, as a root: it voids the mount's outrun, not our actions)
        if (ctx.Data is not ClientData cd) return;
        var noAct = cd.IsNoActState((int)e.A);
        var root = !noAct && cd.IsRootState((int)e.A);
        // ... and a slow: a kite cannot run from what slows it (Burst.Kites) - charged to the hit it came with only, never spread
        // over every type on us (one area slow would mark a whole train unkitable)
        var slow = !noAct && !root && cd.IsSlowStateIndex((int)e.A);
        if (!noAct && !root && !slow) return;
        _state = (int)e.A; _stateMs = e.C; _stateAt = now; _fear = noAct && cd.IsFearState((int)e.A); _root = root; _slow = slow;
        if (_hitAt >= 0 && now - _hitAt <= PairMs && _hitMob >= 0) { Charge(ctx, _hitMob, _hitH, "the hit before it"); _state = -1; }
    }

    // a hold taken on a trip (a TRAVEL or a gate under way - the trip learner's own test): what a ride is priced by
    private static bool OnTrip(AgentContext ctx) => ctx.Actions.Pending(ActionKind.Travel).Value > 0 || ctx.Actions.Pending(ActionKind.Gate).Value > 0;

    private string StateName(AgentContext ctx) => (ctx.Data as ClientData)?.AbStateName(_state) ?? _state.ToString();

    private void Charge(AgentContext ctx, int mob, int h, string how)
    {
        var ec = ctx.World.Economy;
        if (_slow)
        {
            ec.Slowed(mob);
            ctx.Log.Log(LogCategory.Combat, LogLevel.Note,
                $"SLOW: {StateName(ctx)} ({_state}) for {_stateMs} ms came with {ctx.Data.Mob(mob)?.Name ?? mob.ToString()}'s hit ({h}, {how}) - " +
                $"its type has slowed us {ec.Mob(mob).Slows} time(s); it is not kited");
            return;
        }
        if (_root)
        {
            ec.Rooted(mob, OnTrip(ctx));
            ctx.Log.Log(LogCategory.Combat, LogLevel.Note,
                $"ROOT: {StateName(ctx)} ({_state}) for {_stateMs} ms came with {ctx.Data.Mob(mob)?.Name ?? mob.ToString()}'s hit ({h}, {how}) - " +
                $"its type has held us {ec.Mob(mob).Roots} time(s); rides through its areas among stronger mobs cost more");
            return;
        }
        ec.Disabled(mob, _stateMs, _fear);
        ctx.Log.Log(LogCategory.Combat, LogLevel.Note,
            $"STUN: {StateName(ctx)} ({_state}) for {_stateMs} ms came with {ctx.Data.Mob(mob)?.Name ?? mob.ToString()}'s hit ({h}, {how}) - " +
            $"its type keeps us disabled {ec.Mob(mob).DisabledShare * 100:0} % of a fight now");
    }

    private void Spread(AgentContext ctx)
    {
        if (_slow) return;   // (a slow is charged to the hit it came with only)
        var w = ctx.World; var now = ctx.Now;
        Span<int> seen = stackalloc int[16]; var ns = 0;
        for (var i = 0; i < w.Entities.Count && ns < seen.Length; i++)
        {
            var sl = w.Entities.LiveSlot(i);
            if ((w.KindOf(sl, now) & EntityKind.Aggro) == 0) continue;
            var mt = w.Entities.Mob[sl]; if (mt < 0) continue;
            var dup = false; for (var k = 0; k < ns; k++) if (seen[k] == mt) { dup = true; break; }
            if (dup) continue;
            seen[ns++] = mt;
            if (_root) w.Economy.Rooted(mt, OnTrip(ctx)); else w.Economy.Disabled(mt, _stateMs, _fear);
        }
        ctx.Log.Log(LogCategory.Combat, LogLevel.Note,
            $"{(_root ? "ROOT" : "STUN")}: {StateName(ctx)} ({_state}) for {_stateMs} ms came with no hit on us - charged to every type on us ({ns})");
    }
}

/// <summary>Logs each heal our skills are measured to restore (CombatStats.Heal: the burst counts them).</summary>
public sealed class HealLog : ILearner
{
    private long _said = -1;
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind != InboundKind.SelfHp) return;
        var f = ctx.World.Fight; var (sk, hp, at) = f.LastHeal;
        if (sk < 0 || at == _said) return;
        _said = at;
        var (mean, _, n) = f.Heal(sk);
        ctx.Log.Log(LogCategory.Combat, LogLevel.Info,
            $"HEAL: {ctx.Data.Skill(sk)?.Name ?? sk.ToString()} restored {hp:0} HP (measured {n} casts, mean {mean:0})");
    }
}

/// <summary>Logs each quest kill the game credits (NC_QUEST_NOTIFY_MOB_KILL_CMD) with the count it now stands at, or that
/// none of our kill objectives names that mob - a credited kill that does not count was invisible (quest 83, 2026-11-30).</summary>
/// <summary>Logs the answer to a quest give-up (QUEST_GIVE_UP_ACK {quest, code}): 0x0B41 dropped, anything else refused
/// (0x0B49 seen a moment after an NPC talk; the client shows one 'cannot give up' text for every refusal). L1Archer's board
/// prune logged 'giving up quest 118' while the drop was refused, and nothing said so (2026-12-03 01:14:53).</summary>
public sealed class QuestGiveUpLog : ILearner
{
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind != InboundKind.QuestAck || e.A != 0x4408) return;
        var q = (int)e.C;
        var name = ctx.Data.Quest(q)?.Name ?? "?";
        if (e.B == 0x0B41) ctx.Log.Log(LogCategory.Quest, LogLevel.Note, $"give-up: quest {q} ({name}) dropped from the log");
        else ctx.Log.Log(LogCategory.Quest, LogLevel.Note, $"give-up: quest {q} ({name}) REFUSED (code 0x{e.B:X4}) - still in the log");
    }
}

public sealed class QuestKillLog : ILearner
{
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind != InboundKind.QuestMobKill || !ctx.Log.IsEnabled(LogCategory.Quest, LogLevel.Info)) return;
        var qd = ctx.Data.Quest((int)e.A);
        var counter = -1; var need = 0;
        if (qd is not null)
            for (var i = 0; i < qd.Objectives.Count && counter < 0; i++)
                if (qd.Objectives[i].Kind == QuestObjectiveKind.Kill && qd.Objectives[i].MobId == e.B) { counter = qd.CounterOf(i); need = qd.Objectives[i].Need; }
        var mob = ctx.Data.Mob((int)e.B)?.Name ?? e.B.ToString();
        if (counter >= 1) ctx.Log.Log(LogCategory.Quest, LogLevel.Info, $"quest {e.A}: {mob} kill counted ({ctx.World.Quests.Have((int)e.A, counter)}/{need})");
        else ctx.Log.Log(LogCategory.Quest, LogLevel.Info, $"quest {e.A}: {mob} kill credited by the game, but no kill objective of ours names mob {e.B}");
    }
}

/// <summary>What fights cost a trip, per mob type, for the route search (operator: Sand Hill's HobB fights made the route
/// to the Graveyard slow when Eld > EldCem01 > CemDn01 fights less). On a trip (a TRAVEL or GATE pending) every
/// <see cref="SampleMs"/>: the distance walked is added to each mob type whose spawn area (plus the route's margin) we are
/// in, and the time we stood fighting (in combat, not riding on) is shared among the types that hit us in the combat
/// window. <see cref="TravelProcedure"/> prices a walk through a type's areas by that rate.</summary>
public sealed class TripFightLearner
{
    /// <summary>Sampling period (bot behaviour).</summary>
    public const int SampleMs = 250;
    /// <summary>The margin round a spawn area that counts as inside it: the route search's own.</summary>
    public const double AreaMargin = 300;
    private long _at = -1; private int _map = -1; private double _x, _y;
    private bool _fighting; private long _foughtMs; private bool _fleeing;
    private readonly HashSet<int> _types = new();
    // the types that hit us on a trip in the last sample, and whether we were alive on one: a death that follows is a trip
    // death of each (Economy.TripDied - routes price a walk through their areas by it). L1Sentinel died 3,745 u short of its
    // quest spot under six lv-61 MiniJewelKeepers in EldPriDn01's corridor; the route priced its fights in seconds only
    private readonly HashSet<int> _lastHit = new();
    private bool _onTripAlive;

    /// <summary>Per tick.</summary>
    public void Tick(AgentContext ctx, long now)
    {
        if (_at >= 0 && now - _at < SampleMs) return;
        var w = ctx.World; var (x, y) = w.Self.Pos;
        var dt = _at < 0 ? 0 : Math.Min(1000, now - _at);
        var moved = _map == w.Map.MapId && _at >= 0 ? Math.Min(1000, Math.Sqrt((x - _x) * (x - _x) + (y - _y) * (y - _y))) : 0;
        _at = now; _map = w.Map.MapId; _x = x; _y = y;
        var trip = ctx.Actions.Pending(ActionKind.Travel).Value > 0 || ctx.Actions.Pending(ActionKind.Gate).Value > 0;
        var travelling = trip;
        // the mobs chasing us (as threat.onUs counts them): the train a flight off the trip sheds
        var chase = ctx.Scratch(256);
        var nChase = w.Grid.Query(x, y, TrainRadius, EntityKind.Mob | EntityKind.Aggro | EntityKind.Alive, w, now, chase);
        if (w.Self.Dead)
        {
            if (_onTripAlive && _lastHit.Count > 0)
            {
                foreach (var t in _lastHit) w.Economy.TripDied(t);
                ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"trip: died on the way on {w.Map.MapName} - a trip death for {_lastHit.Count} type(s) that hit us; routes through their areas cost more");
            }
            _onTripAlive = false; _lastHit.Clear();
            EndFight(ctx); return;
        }
        // ... and a fight or flight that began on a trip stays the trip's until it is over: the flight cancels the TRAVEL to
        // shed the train, and a death at its end was no trip death - L1Archer's 84 deaths left every type at 0 trip deaths,
        // routes through lv-58 areas priced '0.00 deaths per pass' and it died on them twice (Urg 16:55:25, EldPri01 17:25:31)
        // (... or chased: a train the saddle outruns hits nothing and the flight shedding it is still the trip's)
        trip = trip || (_onTripAlive && (w.Self.InCombat(now) || nChase > 0));
        _onTripAlive = trip;
        if (!trip) { _lastHit.Clear(); EndFight(ctx); return; }
        if (moved > 0)
        {
            _types.Clear();
            foreach (var a in ctx.Atlas.SpawnsOn(w.Map.MapId))
            {
                var r = Math.Max(a.HalfW, a.HalfH) + AreaMargin;
                if ((a.X - x) * (a.X - x) + (a.Y - y) * (a.Y - y) <= r * r && _types.Add(a.MobId)) w.Economy.TripWalked(a.MobId, moved);
            }
        }
        // who is hitting us, riding or not (a death that follows is theirs)
        _lastHit.Clear();
        if (w.Self.InCombat(now))
            for (var i = 0; i < w.Entities.Count; i++)
            {
                var sl = w.Entities.LiveSlot(i); var at = w.Entities.HitUsAt[sl];
                if (at >= 0 && now - at < WorldState.CombatWindowMs && w.Entities.Mob[sl] >= 0) _lastHit.Add(w.Entities.Mob[sl]);
            }
        // standing to fight (riding on past a mob costs the trip nothing)
        if (dt > 0 && w.Self.InCombat(now) && !(w.Self.Mounted && ctx.Move.Moving))
        {
            _types.Clear();
            for (var i = 0; i < w.Entities.Count; i++)
            {
                var sl = w.Entities.LiveSlot(i); var at = w.Entities.HitUsAt[sl];
                if (at >= 0 && now - at < WorldState.CombatWindowMs && w.Entities.Mob[sl] >= 0) _types.Add(w.Entities.Mob[sl]);
            }
            if (_types.Count > 0)
            {
                var share = dt / _types.Count;
                foreach (var t in _types) w.Economy.TripFought(t, share);
                _fighting = true; _foughtMs += dt;
                return;
            }
        }
        // ... and a flight that left the trip (its TRAVEL cancelled) to shed what chases us: the trip loses that time too, to
        // the types chasing us. Riding on past them was free, so a corridor that gathers a train read as free: L1Cleric rode
        // into CemDn01 for quest 2533, gathered trains of 5, 7, 14, 5 and 8 D_ mobs and needed 4.5 min to get out
        // (18:35:35-18:40:13) on a route priced '0.00 deaths per pass', and picked the same hunt again 19 min later
        if (dt > 0 && !travelling && nChase > 0)
        {
            _types.Clear();
            for (var i = 0; i < nChase; i++) { var m = w.Entities.Mob[chase[i]]; if (m >= 0) _types.Add(m); }
            if (_types.Count > 0)
            {
                var share = dt / _types.Count;
                foreach (var t in _types) w.Economy.TripFought(t, share);
                // ... and the flight itself, once, to each type chasing as it began (Economy.TripFlights)
                if (!_fleeing)
                {
                    _fleeing = true;
                    foreach (var t in _types) w.Economy.TripFled(t);
                }
                _fighting = true; _foughtMs += dt;
                return;
            }
        }
        EndFight(ctx);
    }
    /// <summary>How far the chasers of a train are looked for (as threat.onUs; bot behaviour).</summary>
    public const double TrainRadius = 2500;

    private void EndFight(AgentContext ctx)
    {
        _fleeing = false;
        if (!_fighting) return;
        _fighting = false;
        if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Info))
            ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"trip: lost {_foughtMs / 1000.0:0.0} s to a fight or a flight on {ctx.World.Map.MapName} - the route search prices the spawn areas of who fought or chased us by it");
        _foughtMs = 0;
    }
}

/// <summary>Detect radius: when a mob that never touched us starts running at us, the distance is a lower bound of its
/// detect radius.</summary>
public sealed class AggroLearner : ILearner
{
    /// <summary>A run this soon after the mob came into view is the leg it was on as it came in (bot behaviour: the
    /// appearance and its move arrive together).</summary>
    public const long AppearedRunMs = 1000;
    /// <summary>How far past its learned attack reach a caster's first stop may end and still be one aimed at us (bot
    /// behaviour: a step's rounding).</summary>
    public const double CasterStopMargin = 50;
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind != InboundKind.EntityMoved || e.Handle2 != 1) return;
        var w = ctx.World;
        // first contact only (the world marked it a new chaser this event): a mob already chasing runs its next leg from
        // anywhere, and a pack mate answering an assist while we fight runs from its family's call - neither is its sight
        // (a MasicStaff 'detected' us from 1175 u after a revive, and its circle covered half of RouTemDn02)
        if (w.NewChaser != e.Handle || w.Self.InCombat(ctx.Now)) return;
        // ... and not a mob that was running already (chasing, or running home): a Zombie kept chasing NextA after its
        // revive and 'saw' it from 1604 u (EldCem01 06:19)
        if (w.NewChaserRan) return;
        var s = w.Entities.SlotOf(e.Handle);
        if (s < 0 || w.Entities.MobId(s) < 0 || w.Entities.LastHitUsAt(s) >= 0 || w.Entities.DamageByUs[s] > 0) return;
        // ... and not one that was on us when we died: death and revive forget its hits and target, yet it still wants us -
        // the MasicStaff that killed NextA ran at it from 1449 u 10 s after the revive (EldCem01 21:08:15), and four such
        // runs made the type's sight 1144 u (Zombies of the same field measure ~260): every spot near a MasicStaff read 'held'
        if (w.Entities.HadUs[s]) return;
        // ... and not one that came into view running: its leg began before we saw it (out of our view, often at its very
        // edge - the 'sightings' from ~1600 u, 1136-1149 after the sight factor, piled up over a dozen types), so where it
        // started says nothing of where it saw us
        if (ctx.Now - w.Entities.AppearedAt[s] < AppearedRunMs) return;
        var (px, py) = w.Self.Pos;
        double d0 = MoveController.Dist(e.A, e.B, px, py), d1 = MoveController.Dist(e.X, e.Y, px, py);
        // the sight circle sits 0.4 r ahead of the mob: one that saw us from d has r >= d / 1.4 (its facing then unknown)
        // ... and a caster's first contact too: it stops within its own attack reach of us (learned Reach / SpellReach) and
        // casts, it does not run in. Counted only for runs that end within 200 u, GoblinMages kept a sight of 45 u from
        // one sample while they noticed us from ~250 u again and again - the pulls and the ring walks read them nearly
        // blind, and L1Joker walked into one's 259 u, which brought three GoblinCaptains (EldGbl01 05:08:54, dead at 05:09:02)
        var mob = w.Entities.MobId(s);
        var atkReach = Math.Max(ctx.Fact(mob, MobFact.Reach) is { Samples: > 0 } rr ? rr.Value : 0,
            ctx.Fact(mob, MobFact.SpellReach) is { Samples: > 0 } sr ? sr.Value : 0);
        var caster = atkReach > 200 && d1 <= d0 + 1 && d1 <= atkReach + CasterStopMargin;
        if ((d1 < d0 - 50 && d1 < 200) || caster)
        {
            var r = d0 / (1 + MobSight.SightAhead);
            ctx.Knowledge.ObserveAtLeast(w.Entities.MobId(s), MobFact.DetectRadius, r);
            ctx.Knowledge.ObserveAtLeast(MobSight.PooledMob, MobFact.DetectRadius, r);
        }
    }
}

/// <summary>Chase distance: a mob chasing us that starts a leg heading away from us and back toward where it was first
/// seen has given up the chase; how far it got from where the chase began is a sample of its chase distance (Note
/// 'LEASH: ...'). A faster rider sheds a chaser only by staying ahead until that distance runs out: NextM fled mounted
/// from spot to spot inside RouVal02's Marlone camp, each stop let the chasers catch up, and died under 9 (09:20:45-09:21:04).</summary>
/// <summary>The incoming pace (CombatStats.IncomingPace): on a kill we did nearly all the damage to (a fight, not a flight),
/// the damage that mob really dealt us between its first and last hit plus one attack interval, over its type's model (its
/// mean hit at its attack interval) over that time - at least <see cref="MinHits"/> hits (misses included, as in the
/// model's mean).</summary>
public sealed class IncomingLearner : ILearner
{
    /// <summary>Hits on us (misses included) a kill needs to be sampled (bot behaviour).</summary>
    public const int MinHits = 3;
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind != InboundKind.EntityDied) return;
        var w = ctx.World; var en = w.Entities;
        var s = en.SlotOf(e.Handle);
        if (s < 0 || en.HitsOnUs[s] < MinHits || en.FirstHitUsAt[s] < 0) return;
        var mob = en.MobId(s);
        if (mob < 0) return;
        var maxHp = en.MaxHpV[s] > 0 ? en.MaxHpV[s] : ctx.Data.Mob(mob)?.MaxHp ?? 0;
        if (maxHp <= 0 || en.DamageByUs[s] < 0.9 * maxHp) return;
        var hit = ctx.Hits.Of(ctx, mob); var iv = ctx.Fact(mob, MobFact.AttackInterval);
        if (hit.Samples <= 0 || hit.Value <= 0 || iv.Samples <= 0 || iv.Value <= 0) return;
        var dur = (en.HitUsAt[s] - en.FirstHitUsAt[s] + iv.Value) / 1000.0;
        if (dur <= 0) return;
        w.Fight.IncomingPaceSample(en.DmgToUs[s] / dur / (hit.Value / (iv.Value / 1000.0)));
    }
}

/// <summary>Whether the joiners the burst predicts join (Knowledge MobFact.JoinRate, per type, shared): a predicted joiner
/// that turns on us within <see cref="WindowMs"/> joined (1); one that did not while we fought on within its sight of where we
/// were joined nothing (0); a prediction whose fight moved away or ended is no evidence. The burst weights a joiner's damage
/// by its type's rate: every joiner counted in full read packs as lost that were not, and the on-foot flee counted none -
/// L1Cleric stayed under a GiantElvenTree and two ElvenTrees 'joining' and died (EldFor01 17:34, 17:40).</summary>
public sealed class JoinWatch
{
    /// <summary>A predicted joiner that has not turned on us within this has not joined (bot behaviour).</summary>
    public const long WindowMs = 15000;
    /// <summary>Checked this often (bot behaviour).</summary>
    public const long SampleMs = 250;
    private long _at = -1;
    /// <summary>Per tick.</summary>
    public void Tick(AgentContext ctx, long now)
    {
        if (_at >= 0 && now - _at < SampleMs) return;
        _at = now;
        var w = ctx.World; var en = w.Entities;
        for (var s = 0; s < EntityTable.Cap; s++)
        {
            var at = en.PredJoinAt[s];
            if (at < 0) continue;
            var mob = en.MobId(s);
            if (mob < 0 || en.IsDead(s) || w.Self.Dead) { en.PredJoinAt[s] = -1; continue; }
            if ((w.KindOf(s, now) & EntityKind.Aggro) != 0 && (en.HitUsAt[s] >= at || en.TargetAt[s] >= at))
            {
                ctx.Knowledge.Sample(mob, MobFact.JoinRate, 1);
                en.PredJoinAt[s] = -1;
                continue;
            }
            if (now - at < WindowMs) continue;
            // the window is over: evidence only when we fought on within its sight
            var (mx, my) = en.Pos(s, now); var (px, py) = w.Self.Pos;
            if (w.Self.InCombat(now) && MoveController.Dist(mx, my, px, py) <= MobSight.Detect(ctx, mob))
                ctx.Knowledge.Sample(mob, MobFact.JoinRate, 0);
            en.PredJoinAt[s] = -1;
        }
    }
}

public sealed class LeashLearner : ILearner
{
    /// <inheritdoc/>
    public void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind != InboundKind.EntityMoved) return;
        var w = ctx.World; var en = w.Entities;
        var s = en.SlotOf(e.Handle);
        if (s < 0 || en.MobId(s) < 0 || en.IsDead(s) || w.Self.Dead) return;
        var chasing = en.ChaseFromX[s] >= 0;
        if (!chasing && en.TargetH[s] != w.Self.Handle) return;
        var (px, py) = w.Self.Pos;
        double lx = e.X - e.A, ly = e.Y - e.B;
        // heading away from us ...
        if (lx * (px - e.A) + ly * (py - e.B) >= 0) return;
        // ... out of sight of us where the leg ENDS: a mob still on us steps about (a leg round us, toward home by chance) -
        // those read as 15-71 u 'chases' of Bats and Spiders that were still fighting NextM (EldCem01 09:35-09:51). Judged by
        // where it began, a Fox 260 u off running 1,800 u home was 'still on us' (L1Mage, EldCem01 13:14:21)
        var mob = en.MobId(s);
        if (MoveController.Dist(e.X, e.Y, px, py) < MobSight.Detect(ctx, mob)) return;
        // it gave up on us: no longer on us (WorldState.KindOf), whatever its last hit or chase leg says. Not only on a run
        // toward where it was first seen: a D_BoneImp that left view and came back mid-chase had its 'first seen' on the
        // chase, its run home read as no leash, and it stayed 'on us' - L1Cleric got off its mount and walked 20 s after it
        // into its pack, 561 -> 710 u, no cast, and died (GblDn01 23:37:20-23:38:02)
        en.GaveUpAt[s] = ctx.Now;
        if (!chasing) return;
        // ... and toward where it was first seen: a sample of its chase distance (a run elsewhere is not a leash)
        var (hx, hy) = en.SpawnPos(s);
        if (MoveController.Dist(e.X, e.Y, hx, hy) >= MoveController.Dist(e.A, e.B, hx, hy)) return;
        // how far it got from its chase anchor (where it was last hit, else its home - EntityTable.ChaseAnchor), not from
        // where the chase began: hits along a chase move the anchor on, and chase starts read KingCalls at 2051 u that
        // turned home after 673 u (L1Joker, EldPri01 11:37)
        var (ax, ay) = en.ChaseAnchor(s);
        var range = MoveController.Dist(ax, ay, e.A, e.B);
        var chased = MoveController.Dist(en.ChaseFromX[s], en.ChaseFromY[s], e.A, e.B);
        en.ChaseFromX[s] = -1; en.ChaseFromY[s] = -1;
        // its run home ends at its home: the anchor of its next chase until something hits it
        en.AnchorX[s] = e.X; en.AnchorY[s] = e.Y;
        // it got at least this far: a lower bound (the largest one that is not an outlier is the chase range), for the type
        // and pooled over all mobs (a type never shaken off yet chases like the others)
        ctx.Knowledge.ObserveAtLeast(mob, MobFact.ChaseRange, range);
        ctx.Knowledge.ObserveAtLeast(MobSight.PooledMob, MobFact.ChaseRange, range);
        ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"LEASH: {en.NameOf(s) ?? "?"} ({e.Handle}) turned back {range:0} u from its anchor ({ax:0},{ay:0}) after chasing {chased:0} u (its chase range now {ctx.Knowledge.Mob(mob, MobFact.ChaseRange).Value:0} u over {ctx.Knowledge.Mob(mob, MobFact.ChaseRange).Samples})");
    }
}

/// <summary>Mob reach and swing interval are sampled in WorldState's damage handling (same events, no second pass).</summary>
public sealed class MobAttackLearner : ILearner
{
    /// <inheritdoc/>
    public void Observe(in InboundEvent evt, AgentContext ctx) { }
}

/// <summary>Family assist radius: not learned yet (open item).</summary>
public sealed class AssistLearner : ILearner
{
    /// <inheritdoc/>
    public void Observe(in InboundEvent evt, AgentContext ctx) { }
}

/// <summary>Weapon range / armour fit: not learned yet (open item; the damage formula port is pending).</summary>
public sealed class DamageFitter : ILearner
{
    /// <inheritdoc/>
    public void Observe(in InboundEvent evt, AgentContext ctx) { }
}
