using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A walk under way is re-planned round a mob that came into view with its sight on the path ahead (operator:
/// the travel ran straight through a swarm with a clean path right next to it - the plan only knew the mobs in view
/// when the walk began).</summary>
public class ReplanTests
{
    [Fact]
    public void A_mob_seen_on_the_path_ahead_bends_the_walk_round_it()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Ctx.Log.SetLevel(Fiesta.Bot.Services.Logging.LogCategory.Nav, Fiesta.Bot.Services.Logging.LogLevel.Debug, null);
        t.Tick(30);
        var (sx, sy) = t.Ctx.World.Self.Pos;
        t.Ctx.Move.Order(new MoveOrder(sx + 6000, sy, true, 10, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        Assert.Equal(0, t.Ctx.Move.Replans);
        // a mob comes into view 2000 u ahead, right on the line
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(sx + 2000), y: (uint)sy);
        t.TickUntil(() => t.Ctx.Move.Replans > 0, 60);
        Assert.Equal(1, t.Ctx.Move.Replans);
        // the walk now passes outside its sight circle
        t.TickUntil(() => !t.Ctx.Move.Replanning, 400);
        var c = MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2000));
        Assert.NotNull(c);
        var (cx, cy, cr) = (c!.Value.X, c.Value.Y, c.Value.R);
        double best = double.MaxValue; var (ax, ay) = t.Ctx.World.Self.Pos;
        var path = t.Ctx.Move.Path; var pts = new List<string>();
        for (var k = Math.Max(0, t.Ctx.Move.Leg); k < path.Count; k++)
        {
            var (bx, by) = path[k];
            pts.Add($"({bx},{by})");
            double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
            var u = l2 <= 0 ? 0 : Math.Clamp(((cx - ax) * dx + (cy - ay) * dy) / l2, 0, 1);
            best = Math.Min(best, Math.Sqrt(Math.Pow(cx - (ax + u * dx), 2) + Math.Pow(cy - (ay + u * dy), 2)));
            ax = bx; ay = by;
        }
        var buf = new Fiesta.Bot.Services.Logging.LogEntry[256];
        var n = t.Ctx.Log.Ring.Read(Fiesta.Bot.Services.Logging.LogLevel.Trace, Fiesta.Bot.Services.Logging.LogCategory.Nav, 0, long.MaxValue, buf);
        var nav = string.Join(" / ", buf.Take(n).Select(e => Fiesta.Bot.Services.Logging.LogRenderer.Render(e)));
        Assert.True(best >= cr, $"the re-planned walk passes {best:0} u from a circle of {cr:0} at ({cx:0},{cy:0}); from ({t.Ctx.World.Self.Pos.X:0},{t.Ctx.World.Self.Pos.Y:0}) via {string.Join(" ", pts)}; nav log: {nav}");
        // the same mob does not re-plan again
        t.Tick(60);
        Assert.Equal(1, t.Ctx.Move.Replans);
    }

    /// <summary>A walk that comes within its arrival radius before its last waypoint resolves its action (the stop on the
    /// way forgot it: NextA stood 76 s at a portal 93 u away until 'walk to the portal timed out', EldGbl02 22:36-22:37).</summary>
    [Fact]
    public void A_walk_ending_early_within_its_radius_resolves_its_action()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (sx, sy) = t.Ctx.World.Self.Pos;
        // a mob on the straight line: the path bends round it, so it has more than one waypoint
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(sx + 1500), y: (uint)sy);
        t.Tick();
        var a = t.Ctx.Move.Order(new MoveOrder(sx + 3000, sy, true, 1600, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        Assert.True(t.Ctx.Move.Path.Count >= 2, $"path {t.Ctx.Move.Path.Count} waypoint(s)");
        t.TickUntil(() => !t.Ctx.Move.Moving && t.Ctx.Move.Current.Value <= 0, 3000);
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
    }

    /// <summary>A bash from a lower layer does not stop a higher layer's walk (a flee): it is refused and the walk goes on
    /// (L1Archer: a RUN and a STOP ten times a second for 45 s, neither fleeing nor fighting, RouCos03 22:36:40-22:37:25).</summary>
    [Fact]
    public void A_bash_does_not_stop_a_higher_layers_walk()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (sx, sy) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(sx + 20), y: (uint)sy);
        t.Tick();
        t.Ctx.Actions.SetClaims(0, Resource.Movement);                                          // the flee state claims the legs
        t.Ctx.Move.Order(new MoveOrder(sx - 2000, sy, true, 10, ActionId.None), t.Ctx, 0);   // the flee (layer 0: highest)
        t.TickUntil(() => t.Ctx.Move.Moving);
        var a = t.Ctx.Combat.Bash(2000, 1, t.Ctx);                                              // the fight (a lower layer)
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(a).State);
        Assert.True(t.Ctx.Move.Moving, "the flee's walk was stopped");
    }

    /// <summary>The flee steps away from what threatens us over walkable ground, from where WE stand (kiteStep placed its
    /// point at a gap from one mob and fed a flee unwalkable goals by a wall: NextA circled until a SkelKnight caught it).</summary>
    [Fact]
    public void A_flee_step_leads_away_from_mobs_on_walkable_ground()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 200), y: (uint)py);
        t.Tick();
        var (x, y) = new Fiesta.Bot.Api.NavModule(t.Ctx).FleeStep(600);
        Assert.True(x >= 0, "no flee step on open ground");
        Assert.True(Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py)) > 500, "the step is from us, its full length");
        Assert.True(x < px, $"the step ({x:0},{y:0}) leads toward the mob at ({px + 200:0},{py:0})");
    }

    /// <summary>The flee step never runs back through a mob on us because its end lies past it: chasers ahead and behind
    /// and beside, the step goes round, not through (L1Cleric shuttled north-south through its chasers until it died,
    /// ValDn01 07:51).</summary>
    [Fact]
    public void A_flee_step_does_not_run_through_a_mob_on_us()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        // on us: one close to the east, one 600 west, two 700 north and south - every end point but east's is near one
        var on = new (int H, double X, double Y)[] { (2001, px + 150, py), (2002, px - 600, py), (2003, px, py - 700), (2004, px, py + 700) };
        foreach (var (h, x0, y0) in on)
        {
            t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)x0, y: (uint)y0);
            t.Ev(InboundKind.Damage, h: h, h2: me, a: 5, b: 1);
        }
        t.Tick(2);
        foreach (var (h, _, _) in on)
            Assert.True((t.Ctx.World.KindOf(t.Ctx.World.Entities.SlotOf(h), t.Ctx.Now) & EntityKind.Aggro) != 0, $"mob {h} not on us");
        var (x, y) = new Fiesta.Bot.Api.NavModule(t.Ctx).FleeStep(670);
        Assert.True(x >= 0, "no flee step on open ground");
        var pass = Fiesta.Bot.Api.NavModule.PassDistance(px, py, x, y, px + 150, py);
        Assert.True(pass > 75, $"the step ({x - px:0},{y - py:0}) runs through the mob on us 150 u east (passes at {pass:0} u)");
    }

    /// <summary>A map's nearest way out by walking is found from the gates the atlas knows, whether or not one is in view (a
    /// flight in the saddle rides out through it: L1Cleric's steps stayed inside ~1,000 u of PriDn01 among nine mobs, 05:57).
    /// An avoided map is not a way out.</summary>
    [Fact]
    public void The_nearest_known_way_out_of_a_map_is_found()
    {
        var a = Fiesta.Bot.Services.WorldAtlas.CreateEmpty();
        Assert.Null(a.ExitHop(1, 500, 500));
        a.LearnGate(1, 100, 100, 2);
        a.LearnGate(1, 3000, 3000, 3);
        var near = a.ExitHop(1, 2600, 2600);
        Assert.NotNull(near);
        Assert.Equal(3, near!.Value.To);
        Assert.Equal(3000, near.Value.X);
        var other = a.ExitHop(1, 2600, 2600, m => m == 3);
        Assert.Equal(2, other!.Value.To);
    }

    /// <summary>A walk along a clear straight line goes out at once - the path search would return that line - with no job to
    /// wait for; one through a wall still waits for its path (L1Cleric's flight sent no move for 8 s while its step's path
    /// waited in the job queue, PriDn01 16:16:51-59).</summary>
    [Fact]
    public void A_clear_straight_walk_needs_no_path_job_and_a_blocked_one_does()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        // a wall 300 u west of us, 600 u long
        int wx = (int)((px - 300) / 6.25), wy0 = (int)((py - 300) / 6.25), wy1 = (int)((py + 300) / 6.25);
        var layer = Fiesta.Bot.Services.BlockLayer.FromBits(t.Ctx.World.Map.MapName, 3200, 3200, (x, y) => x >= wx - 2 && x <= wx + 2 && y >= wy0 && y <= wy1);
        ((Fiesta.Bot.Services.NavService)t.Ctx.Nav).Use(t.Ctx.World.Map.MapName, layer);
        var east = t.Ctx.Move.Order(new MoveOrder(px + 400, py, true, 10, ActionId.None), t.Ctx, 1);
        Assert.True(east.Value > 0);
        Assert.False(t.Ctx.Move.Planning, "a clear line waited for a path job");
        t.Tick();
        Assert.True(t.Ctx.Move.Moving, "the clear line did not go out at once");
        var west = t.Ctx.Move.Order(new MoveOrder(px - 500, py, true, 10, ActionId.None), t.Ctx, 1);
        Assert.True(west.Value > 0);
        Assert.False(MoveController.StraightClear(layer, t.Ctx.World.Self.Pos.X, t.Ctx.World.Self.Pos.Y, px - 500, py));
        Assert.True(t.Ctx.Move.Planning, "a line through the wall did not ask for a path");
    }

    /// <summary>A flee step does not run into a dead end: straight away from the chaser a wall stands just past the step,
    /// and the next step would turn back through it (L1Sentinel3 ran up an EldPriDn01 corridor and was turned back into its
    /// chasers, 05:09:18-24). A direction that stays open past the step wins.</summary>
    [Fact]
    public void A_flee_step_does_not_run_into_a_dead_end()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        // a wall 300-425 u west of us, 600 u long (tiles of 6.25 u; the move check lets thin walls through): straight west the
        // step ends 60 u short of it
        int wx = (int)((px - 300) / 6.25), wy0 = (int)((py - 300) / 6.25), wy1 = (int)((py + 300) / 6.25);
        var layer = Fiesta.Bot.Services.BlockLayer.FromBits(t.Ctx.World.Map.MapName, 3200, 3200, (x, y) => x >= wx - 20 && x <= wx && y >= wy0 && y <= wy1);
        ((Fiesta.Bot.Services.NavService)t.Ctx.Nav).Use(t.Ctx.World.Map.MapName, layer);
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 150), y: (uint)py);   // on us, east
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 5, b: 1);
        t.Tick(2);
        var nav = new Fiesta.Bot.Api.NavModule(t.Ctx);
        var (x1, y1) = nav.FleeStep(240);
        Assert.True(x1 >= 0, "no step");
        Assert.True(Math.Abs(y1 - py) > 50, $"the step ({x1 - px:0},{y1 - py:0}) runs straight west into the dead end");
    }

    /// <summary>A flee step looks for open ground as far as the chasers can still chase: straight away from the chaser a
    /// pocket is open for ~800 u where its chase range has 1500 u left - the wall would turn the flight back through it
    /// (L1Sentinel3 and three Stonies, EldFor01 11:47:03). A direction open the whole way wins.</summary>
    [Fact]
    public void A_flee_step_looks_for_open_ground_as_far_as_the_chase_goes()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        // a wall 800-925 u west of us, 4000 u long
        int wx = (int)((px - 800) / 6.25), wy0 = (int)((py - 2000) / 6.25), wy1 = (int)((py + 2000) / 6.25);
        var layer = Fiesta.Bot.Services.BlockLayer.FromBits(t.Ctx.World.Map.MapName, 3200, 3200, (x, y) => x >= wx - 20 && x <= wx && y >= wy0 && y <= wy1);
        ((Fiesta.Bot.Services.NavService)t.Ctx.Nav).Use(t.Ctx.World.Map.MapName, layer);
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ctx.Knowledge.ObserveAtLeast(1, MobFact.ChaseRange, 1500);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 150), y: (uint)py);   // on us, east
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 5, b: 1);
        t.Tick(2);
        var (x1, y1) = new Fiesta.Bot.Api.NavModule(t.Ctx).FleeStep(240);
        Assert.True(x1 >= 0, "no step");
        Assert.True(Math.Abs(y1 - py) > 100, $"the step ({x1 - px:0},{y1 - py:0}) runs west into the 800 u pocket");
    }

    /// <summary>A flight holds its heading: the next step a moment later does not run back the way it came for nothing (each
    /// re-aim started from nothing: L1Sentinel3 ran 240 u south, north, north under KaraTemplers and died, EldPri01 04:05:48).
    /// With the chaser gone from view, every direction scores alike and the first one (east) is a reversal.</summary>
    [Fact]
    public void A_flee_step_holds_the_flights_heading()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 150), y: (uint)py);   // on us, east
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 5, b: 1);
        t.Tick(2);
        var nav = new Fiesta.Bot.Api.NavModule(t.Ctx);
        var (x1, _) = nav.FleeStep(240);
        Assert.True(x1 < px, "the first step leads away from the chaser east");
        t.Ev(InboundKind.EntityLeft, h: 2001);
        t.Clock.NowMs += 1000; t.Tick();
        var (x2, y2) = nav.FleeStep(240);
        Assert.True(x2 >= 0, "no step");
        Assert.True(x2 - px <= 0, $"the next step ({x2 - px:0},{y2 - py:0}) runs back east the way it came");
    }

    /// <summary>A flee step that would cross the sight of a mob not on us yet is priced by that crossing, not only by where it
    /// ends: a step ending outside two KingSpiders' sight ran through it, they joined, 4 on L1Sentinel3 became 6, dead
    /// (EldPriDn01 03:51:35-03:52:15).</summary>
    [Fact]
    public void A_flee_step_does_not_cross_the_sight_of_a_mob_not_on_us()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px - 150), y: (uint)py);   // on us, west
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 5, b: 1);
        t.Ev(InboundKind.EntityAppeared, h: 2003, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 3000), y: (uint)py);  // a probe: its sight
        t.Tick(2);
        var c0 = MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2003));
        Assert.NotNull(c0);
        var r = c0!.Value.R;
        Assert.InRange(r, 1, 680);
        // an idle one of the same type above the middle of the straight run east: the run crosses its sight, its end lies outside
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 300), y: (uint)(py + 0.9 * r));
        t.Tick();
        var c1 = MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2002))!.Value;
        Assert.True(Math.Sqrt((px + 600 - c1.X) * (px + 600 - c1.X) + (py - c1.Y) * (py - c1.Y)) > c1.R, "the straight run's end lies in its sight");
        var (x, y) = new Fiesta.Bot.Api.NavModule(t.Ctx).FleeStep(600);
        Assert.True(x >= 0, "no flee step on open ground");
        var pass = Fiesta.Bot.Api.NavModule.PassDistance(px, py, x, y, c1.X, c1.Y);
        Assert.True(pass >= c1.R, $"the step ({x - px:0},{y - py:0}) crosses the idle mob's sight (passes {pass:0} u from its centre, radius {c1.R:0})");
    }

    /// <summary>A mob whose sight already covers us counts as on us for the flight: every step crosses its circle, so its sight
    /// told the directions nothing, and the straight run away from the chaser passed a caster at its feet - L1Cleric ran past a
    /// HeartTrumpy 39 u off (a spell reach of ~500) and died 2 s later from 73 % (EldFor01 18:26:26-28). The step does not
    /// pass it closer than we stand.</summary>
    [Fact]
    public void A_flee_step_does_not_pass_a_mob_that_already_sees_us()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ctx.Knowledge.ObserveAtLeast(1, MobFact.SpellReach, 500);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 150), y: (uint)py);   // on us, east
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 5, b: 1);
        t.Ev(InboundKind.EntityAppeared, h: 2003, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 3000), y: (uint)py);  // a probe: its sight
        t.Tick(2);
        var r = MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2003))!.Value.R;
        // an idle one west of us, inside whose sight we stand: straight away from the chaser runs past it
        double cx = px - 0.5 * r, cy = py + 0.1 * r;
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)cx, y: (uint)cy);
        t.Tick();
        Assert.NotNull(MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2002)));
        var (x, y) = new Fiesta.Bot.Api.NavModule(t.Ctx).FleeStep(240);
        Assert.True(x >= 0, "no flee step on open ground");
        var now = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
        var pass = Fiesta.Bot.Api.NavModule.PassDistance(px, py, x, y, cx, cy);
        Assert.True(pass >= now - 1, $"the step ({x - px:0},{y - py:0}) passes the mob that sees us at {pass:0} u (we stand {now:0} u off)");
    }

    /// <summary>The flee step gains ground out of the chase: a chaser beside us whose chase began 600 u west - the step
    /// leads away from that start (it gives up at its chase distance from there), not merely away from where the chaser
    /// stands this moment, which re-aimed every step as it followed (L1Mage in a 400 u box until it died, EldCem01 12:20).</summary>
    [Fact]
    public void A_flee_step_gains_ground_out_of_the_chase()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px - 600), y: (uint)py);
        t.Tick();
        // it runs at us from 600 u west and ends beside us to the north
        t.Ev(InboundKind.EntityMoved, h: 3000, h2: 1, a: (long)(px - 600), b: (long)py, x: (uint)px, y: (uint)(py - 20), c: 138);
        t.Tick();
        var sl = t.Ctx.World.Entities.SlotOf(3000);
        Assert.True((t.Ctx.World.KindOf(sl, t.Ctx.Now) & EntityKind.Aggro) != 0, "the chaser is not on us");
        var (x, y) = new Fiesta.Bot.Api.NavModule(t.Ctx).FleeStep(240);
        Assert.True(x >= 0, "no flee step on open ground");
        var gained = Math.Sqrt((x - px + 600) * (x - px + 600) + (y - py) * (y - py)) - 600;
        Assert.True(gained > 120, $"the step ({x - px:0},{y - py:0}) gains {gained:0} u on the chase that began 600 u west");
        Assert.True(Fiesta.Bot.Api.NavModule.PassDistance(px, py, x, y, px, py - 20) >= 20, "the step runs into the chaser");
    }

    /// <summary>A 0x0FC8 ('Cannot use the skill yet.') for a skill we thought ready - a cooldown a relog forgot - holds it,
    /// doubling per refusal up to its own cooldown (re-asked every tick it drew 12 refusals in 10 s: L1Joker 01:02).</summary>
    [Fact]
    public void A_cooldown_refusal_holds_the_skill_with_a_doubling_wait()
    {
        using var t = new TestBot();
        t.Tick(5);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5000);
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));
        t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Ev(InboundKind.CastFail, a: 0x0FC8); t.Tick();
        Assert.Equal(CanUseReason.Cooldown, GameRules.CanUse(t.Ctx, 0, 2000));       // held 600 ms
        t.Clock.NowMs += 700; t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));
        t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Ev(InboundKind.CastFail, a: 0x0FC8); t.Tick();
        t.Clock.NowMs += 700; t.Tick();
        Assert.Equal(CanUseReason.Cooldown, GameRules.CanUse(t.Ctx, 0, 2000));       // doubled, capped at its 1000 ms
        t.Clock.NowMs += 400; t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));
    }

    /// <summary>A revive that takes us to a town on another zone server comes as a map link and a fresh zone entry, never as
    /// REVIVE: entering the world alive after a death is the revive (L1Sentinel's 'dead' state waited 7 min for it, Eld
    /// 00:45-00:52, while its upkeep trip stood still).</summary>
    [Fact]
    public void Entering_the_world_alive_after_a_death_is_a_revive()
    {
        using var t = new TestBot();
        t.Tick(5);
        t.Ev(InboundKind.DeadMenu); t.Tick();
        Assert.True(t.Ctx.World.Self.Dead);
        var before = t.Ctx.Events.Count(EventKind.Revived, 60_000, t.Clock.NowMs);
        t.Clock.NowMs += 200;
        t.Ev(InboundKind.MapLoginAck, h: 1001, x: 6000, y: 6000, a: 100, b: 50); t.Tick();
        Assert.False(t.Ctx.World.Self.Dead);
        Assert.Equal(before + 1, t.Ctx.Events.Count(EventKind.Revived, 60_000, t.Clock.NowMs));
        // an entry without a death before it is no revive
        t.Ev(InboundKind.MapLoginAck, h: 1002, x: 6000, y: 6000, a: 100, b: 50); t.Tick();
        Assert.Equal(before + 1, t.Ctx.Events.Count(EventKind.Revived, 60_000, t.Clock.NowMs));
    }

    /// <summary>A 0x0FCD long after a spawn, later than casts at spawned mobs have been taken, is not the spawn guard: a
    /// 163 s 'guard' learned that way kept L1Mage's spells off every fresh MaraSailor for 20 s at a time.</summary>
    [Fact]
    public void A_refusal_later_than_casts_were_taken_is_no_spawn_guard()
    {
        using var t = new TestBot();
        t.Tick(30);
        const long spawning = (long)EntityKind.Mob | EntityDecoder.KSpawning;
        // taken 100 ms after a spawn
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: spawning, b: 1, x: 5080, y: 5000);
        t.Tick();
        t.Clock.NowMs += 100;
        t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Ev(InboundKind.SkillCastStart, a: 0, h2: 2000, b: 1);
        t.Tick();
        // refused 30 s after another one's spawn: not learned
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: spawning, b: 1, x: 5080, y: 5010);
        t.Tick();
        t.Clock.NowMs += 30000; t.Tick();
        t.Ctx.Combat.Cast(0, 2001, 1, t.Ctx);
        t.Tick();
        t.Ev(InboundKind.CastFail, a: 0x0FCD);
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: spawning, b: 1, x: 5080, y: 5020);
        t.Tick();
        Assert.Equal(0, GameRules.SpawnGuardLeftMs(t.Ctx, t.Ctx.World.Entities.SlotOf(2002)));
        // held like any other refusal (re-sent every tick it drew 17 refusals in 0.8 s, NextA 03:40), then free
        Assert.Equal(CanUseReason.Casting, GameRules.CanUse(t.Ctx, 0, 2002));
        t.Clock.NowMs += CombatController.RefusedCastHoldMs; t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2002));
    }
}

[Collection("AttackLines")]
public class RefusedLineTests
{
    /// <summary>A 0x0FD1 at a cast on an object marks its line blocked (an attack block the client data does not show:
    /// L1Archer's Multi-Shot refused 470 times in 30 s on RouTemDn01); a line elsewhere stays open, and a cast the game
    /// starts over the same line clears it again.</summary>
    [Fact]
    public void A_refused_line_reads_blocked_until_a_cast_is_started_over_it()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ctx.Nav.Layer(t.Ctx.World.Map.MapName)!.ClearLearnedAttack();   // the layer is shared: start from nothing learned
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 80), y: (uint)py);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)px, y: (uint)(py + 80));
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));
        t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Tick();
        t.Ev(InboundKind.CastFail, a: 0x0FD1);
        t.Tick();
        t.Clock.NowMs += 2000; t.Tick();
        Assert.Equal(CanUseReason.LineOfFire, GameRules.CanUse(t.Ctx, 0, 2000));
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2001));
        // a cast the game starts over that line (another bot's, or ours after the block moved off it) clears it
        t.Ctx.Nav.Layer(t.Ctx.World.Map.MapName)!.LearnAttackLine(px, py, px + 80, py, refused: false);
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));
        t.Ctx.Nav.Layer(t.Ctx.World.Map.MapName)!.ClearLearnedAttack();
    }
}

/// <summary>The kite's loop round its work: a closed walkable track that bends in round a wall cutting into its circle,
/// and its steps follow the loop point by point without a dead end (operator 2026-12-04).</summary>
public class KiteLoopTests
{
    [Fact]
    public void The_kite_loop_closes_round_a_wall_and_is_followed()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var (px, py) = t.Ctx.World.Self.Pos;
        double cx = px - 800, cy = py;
        // a wall cutting the circle's north edge: tiles beyond cy + 700 blocked over 300 u of x round cx
        int wx0 = (int)((cx - 150) / 6.25), wx1 = (int)((cx + 150) / 6.25), wy = (int)((cy + 700) / 6.25);
        var layer = Fiesta.Bot.Services.BlockLayer.FromBits(t.Ctx.World.Map.MapName, 3200, 3200, (x, y) => x >= wx0 && x <= wx1 && y >= wy);
        ((Fiesta.Bot.Services.NavService)t.Ctx.Nav).Use(t.Ctx.World.Map.MapName, layer);
        var nav = new Fiesta.Bot.Api.NavModule(t.Ctx);
        var n = nav.KiteLoop(cx, cy, 800);
        Assert.True(n >= Fiesta.Bot.Api.NavModule.KiteLoopMinPoints, $"{n} points");
        // its steps stay on walkable ground and keep within the loop's band
        var steps = 0;
        for (var i = 0; i < 30; i++)
        {
            var (sx, sy) = nav.KiteLoopStep(250);
            if (sx < 0) break;
            Assert.True(nav.Walkable(sx, sy));
            t.Ev(InboundKind.SkillWarp, h: t.Ctx.World.Self.Handle, x: (uint)sx, y: (uint)sy);
            steps++;
        }
        Assert.True(steps >= 20, $"{steps} steps followed");
    }
}
