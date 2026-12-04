using System.Text.Json;
using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Server;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Abnormal states on us and on the entities in view, and the aggro marks a death clears.</summary>
public class AbstateTests
{
    private const int Mob = 2000;

    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    private static (TestBot Bot, GameStream Stream, List<JsonElement> Got) Setup()
    {
        var t = new TestBot();
        var tap = new GameTap();
        t.Agent.Game = tap;
        var got = new List<JsonElement>();
        var s = new GameStream("t", tap);
        s.Add(new GameViewer(m => { got.Add(JsonDocument.Parse(m).RootElement.Clone()); return true; }));
        return (t, s, got);
    }

    private static IEnumerable<JsonElement> Ops(List<JsonElement> got) =>
        got.Where(m => m.GetProperty("t").GetString() == "d").SelectMany(m => m.GetProperty("ops").EnumerateArray());

    [Fact]
    public void Decodes_the_states_an_entity_brings_into_view_and_our_handleless_inform()
    {
        var d = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016));
        var sink = new Sink();
        // NextA 09:44:03: 0x1C19 6219 01 23010000 88130000 01000000 = handle 0x1962, state 291 for 5000 ms
        d.Dispatch(0x1C19, Convert.FromHexString("621901230100008813000001000000"), 0, sink);
        var e = Assert.Single(sink.E);
        Assert.Equal(InboundKind.SelfAbstate, e.Kind);
        Assert.Equal((0x1962, 291L, 1L, 5000L), (e.Handle, e.A, e.B, e.C));

        // NextA 09:44:40: 0x242A 6F000000 B0240300 = state 111 on us for 206 s, no handle
        sink.E.Clear();
        d.Dispatch(0x242A, Convert.FromHexString("6F000000B0240300"), 0, sink);
        e = Assert.Single(sink.E);
        Assert.Equal((-1, 111L, 1L, 206000L), (e.Handle, e.A, e.B, e.C));
    }

    [Fact]
    public void Entity_states_reach_the_game_stream_and_leave_it()
    {
        var (t, s, got) = Setup();
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: 5100, y: 5000);
        t.Tick(3); s.Pump(0, null);

        t.Ev(InboundKind.SelfAbstate, h: Mob, a: 291, b: 1, c: 5000);
        t.Tick(3); s.Pump(0, null);
        var ea = Ops(got).Last(o => o[0].GetString() == "ea");
        Assert.Equal(Mob, ea[1].GetInt32());
        Assert.Equal(291, ea[2][0][0].GetInt32());
        Assert.True(ea[2][0][1].GetInt64() > 0);   // an end time

        t.Ev(InboundKind.SelfAbstate, h: Mob, a: 291, b: 0);
        t.Tick(3); s.Pump(0, null);
        ea = Ops(got).Last(o => o[0].GetString() == "ea");
        Assert.Equal(0, ea[2].GetArrayLength());
        Assert.False(t.Ctx.World.Self.HasAbstate(291, t.Clock.NowMs));   // never put on us
    }

    /// <summary>The game takes our abstates off ~0.85 s after their stated end (NextA: 813-889 ms on every reset): the
    /// lateness is learned from the resets and an abstate counts as on until then - read as over at the stated end, a stun
    /// let 21 refused casts through in 10 s (03:40).</summary>
    [Fact]
    public void Our_abstates_count_as_on_for_the_lateness_learned_from_their_resets()
    {
        using var t = new TestBot();
        t.Tick(2);
        var self = t.Ctx.World.Self;
        t.Ev(InboundKind.SelfAbstate, h: -1, a: 157, b: 1, c: 5000); t.Tick();
        Assert.Equal(0, self.AbstateLateMs);                 // nothing learned yet: the stated end
        t.Clock.NowMs += 5850; t.Tick();
        t.Ev(InboundKind.SelfAbstate, h: -1, a: 157, b: 0); t.Tick();
        Assert.False(self.HasAbstate(157, t.Clock.NowMs));
        Assert.InRange(self.AbstateLateMs, 850, 1000);      // reset 850 ms past the stated end (+ the ticks)
        // the next stun: past its stated end, before the learned lateness ran out, it is still on
        t.Ev(InboundKind.SelfAbstate, h: -1, a: 157, b: 1, c: 5000); t.Tick();
        t.Clock.NowMs += 5400; t.Tick();
        Assert.True(self.AbstateLeftMs(157, t.Clock.NowMs) > 0);
        // a reset before the stated end (a dispel) teaches nothing
        t.Ev(InboundKind.SelfAbstate, h: -1, a: 166, b: 1, c: 6000); t.Tick();
        t.Clock.NowMs += 1000; t.Tick();
        var late = self.AbstateLateMs;
        t.Ev(InboundKind.SelfAbstate, h: -1, a: 166, b: 0); t.Tick();
        Assert.Equal(late, self.AbstateLateMs);
    }

    [Fact]
    public void A_corpse_shows_no_states()
    {
        var (t, s, got) = Setup();
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: 5100, y: 5000);
        t.Ev(InboundKind.SelfAbstate, h: Mob, a: 307, b: 1, c: 5000);
        t.Tick(3); s.Pump(0, null);

        t.Ev(InboundKind.EntityDied, h: Mob);
        t.Tick(3); s.Pump(0, null);
        Assert.Equal(0, Ops(got).Last(o => o[0].GetString() == "ea")[2].GetArrayLength());

        // the server keeps sending states for the corpse (NextA: mob 6541 got states 1 and 0 after it died): ignored
        t.Ev(InboundKind.SelfAbstate, h: Mob, a: 1, b: 1, c: 5000);
        t.Tick(3); s.Pump(0, null);
        Assert.Equal(0, Ops(got).Last(o => o[0].GetString() == "ea")[2].GetArrayLength());
    }

    [Fact]
    public void A_handleless_state_is_ours()
    {
        var (t, s, got) = Setup();
        t.Tick(3); s.Pump(0, null);
        t.Ev(InboundKind.SelfAbstate, a: 111, b: 1, c: 206000);
        t.Tick(3); s.Pump(0, null);
        Assert.Contains(Ops(got), o => o[0].GetString() == "ab" && o[1].GetInt32() == 111);
    }

    /// <summary>An HP update that lands after the death menu does not revive us: only the revive (a respawn) does
    /// (L1Mage read itself alive 44 ms after its death and sat out the 180 s menu, RouVal02 09:29:48).</summary>
    [Fact]
    public void An_hp_update_after_the_death_menu_is_not_a_revive()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Tick();
        Assert.True(t.Ctx.World.Self.Dead);
        t.Ev(InboundKind.SelfHp, a: 300);
        t.Tick();
        Assert.True(t.Ctx.World.Self.Dead, "a stale HP update revived us with the death menu up");
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 1, x: 100, y: 100);
        t.Tick();
        Assert.False(t.Ctx.World.Self.Dead);
    }

    /// <summary>A revive request the game leaves unanswered while our HP is above 0: the game holds us alive - up again
    /// where we stand (L1Joker sat 'dead' at 31 HP for 5 min, ValDn01 11:02-11:07).</summary>
    [Fact]
    public void An_unanswered_revive_with_hp_above_zero_is_alive()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Tick();
        t.Ev(InboundKind.SelfHp, a: 31);
        t.Tick();
        Assert.True(t.Ctx.World.Self.Dead);
        t.Ctx.Procedures.Start(new ReviveProcedure(), ActionKind.Revive, 0, t.Ctx, 30000);
        t.Tick(600, 50);   // 30 s: past the procedure's wait for the answer
        Assert.False(t.Ctx.World.Self.Dead, "no revive answer and HP 31: still read dead");
    }

    /// <summary>A swing started on us before our death lands after an instant revive (NextA, GblDn01 14:59:51): the revive
    /// waits until every started swing is due.</summary>
    [Fact]
    public void The_revive_waits_for_the_swings_started_on_us()
    {
        using var t = new TestBot();
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Ev(InboundKind.SwingStart, h: Mob, h2: me, a: 1500);
        t.Tick();
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Tick();
        t.Ctx.Procedures.Start(new ReviveProcedure(), ActionKind.Revive, 0, t.Ctx, 30000);
        t.Tick(10, 50);   // 0.5 s in: the swing is still due
        Assert.DoesNotContain(IntentEncoder.OpRevive, t.Sent);
        t.Tick(30, 50);   // 2 s in: it has landed
        Assert.Contains(IntentEncoder.OpRevive, t.Sent);
    }

    /// <summary>The state the game puts on us with a revive is its stasis (NextA: 291 for 5000 ms, 54 ms after it).</summary>
    [Fact]
    public void The_revive_stasis_is_the_state_put_on_us_with_the_revive()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.SelfAbstate, a: 77, b: 1, c: 9000);   // before the revive: not it
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Tick();
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 1, x: 100, y: 100);
        t.Tick();
        t.Ev(InboundKind.SelfAbstate, a: 291, b: 1, c: 5000);
        t.Tick();
        Assert.Equal(291, t.Ctx.World.Self.ReviveGuardState);
        Assert.True(t.Ctx.World.Self.AbstateLeftMs(291, t.Clock.NowMs) > 4000);
    }

    /// <summary>A mob fighting another player is not ours to hunt until it is done with them (L1Cleric chased L1Joker's
    /// skeletons, RouTemDn01 16:04); one that turns on us is ours again.</summary>
    [Fact]
    public void A_mob_fighting_another_player_is_not_huntable()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: 5300, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 4321, a: (long)EntityKind.Player, b: 0, x: 5600, y: 5000);
        t.Tick(2);
        var w = t.Ctx.World;
        var slot = w.Entities.SlotOf(Mob);
        Assert.True((w.KindOf(slot, t.Clock.NowMs) & EntityKind.Huntable) != 0);
        t.Ev(InboundKind.SwingStart, h: Mob, h2: 4321, a: 1500);       // it swings at them
        t.Tick();
        var k = w.KindOf(slot, t.Clock.NowMs);
        Assert.True((k & EntityKind.Engaged) != 0);
        Assert.Equal(0, (int)(k & EntityKind.Huntable));
        // the other way round counts too, and the engagement wears off
        t.Tick(1, (int)EntityTable.AggroWindowMs + 50);
        Assert.True((w.KindOf(slot, t.Clock.NowMs) & EntityKind.Huntable) != 0);
        t.Ev(InboundKind.SwingStart, h: 4321, h2: Mob, a: 1500);
        t.Tick();
        Assert.Equal(0, (int)(w.KindOf(slot, t.Clock.NowMs) & EntityKind.Huntable));
        // it turns on us: ours
        var me = w.Self.Handle >= 0 ? w.Self.Handle : 1000;
        t.Ev(InboundKind.SwingStart, h: Mob, h2: me, a: 1500);
        t.Tick();
        Assert.True((w.KindOf(slot, t.Clock.NowMs) & EntityKind.Huntable) != 0);
    }

    /// <summary>A loss frame the game's own exp contradicts (the next login still holds the exp) is no death's cost: taken
    /// back (L1Cleric's gate into EldGbl02: a 96 % 'loss' priced every level-28 death at the whole level, 16:41).</summary>
    [Fact]
    public void A_loss_frame_the_game_did_not_take_is_taken_back()
    {
        using var t = new TestBot();
        t.Tick(2);
        var econ = t.Ctx.World.Economy;
        var lv = t.Ctx.World.Self.Level;
        var before = econ.LossFraction(lv);
        var lostBefore = econ.ExpLost;
        t.Ev(InboundKind.SelfBase, a: lv, b: 5000, c: 100, text: TestData.MapRow.MapName);
        t.Tick();
        t.Ev(InboundKind.ExpLost, a: 4000);
        t.Tick();
        Assert.Equal(1000, t.Ctx.World.Self.Exp);
        // the zone's login: the exp is all there
        t.Ev(InboundKind.SelfBase, a: lv, b: 5000, c: 100, text: TestData.MapRow.MapName);
        t.Tick();
        Assert.Equal(before, econ.LossFraction(lv));
        Assert.Equal(lostBefore, econ.ExpLost);                 // the 4000 is not counted
        Assert.Equal(5000, t.Ctx.World.Self.Exp);
        // a real loss stays: the login shows it taken
        t.Ev(InboundKind.ExpLost, a: 50);
        t.Tick();
        t.Ev(InboundKind.SelfBase, a: lv, b: 4950, c: 100, text: TestData.MapRow.MapName);
        t.Tick();
        Assert.Equal(4950, t.Ctx.World.Self.Exp);
        Assert.Equal((lostBefore.Sum + 50, lostBefore.Count + 1), econ.ExpLost);
    }

    /// <summary>A mob on a move that ends farther from us is moving away; standing, or walking toward us, it is not.</summary>
    [Fact]
    public void A_mob_walking_off_is_moving_away()
    {
        using var t = new TestBot();
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 500), y: (uint)py);
        t.Tick();
        var ents = new Fiesta.Bot.Api.EntsModule(t.Ctx);
        Assert.False(ents.MovingAway(Mob));                                          // standing
        t.Ev(InboundKind.EntityMoved, h: Mob, h2: 0, a: (long)(px + 500), b: (long)py, x: (uint)(px + 1500), y: (uint)py, c: 100);   // off, away from us
        t.Tick();
        Assert.True(ents.MovingAway(Mob));
        t.Ev(InboundKind.EntityMoved, h: Mob, h2: 0, a: (long)(px + 500), b: (long)py, x: (uint)(px + 100), y: (uint)py, c: 100);    // back toward us
        t.Tick();
        Assert.False(ents.MovingAway(Mob));
    }

    [Fact]
    public void A_mob_that_stopped_attacking_is_no_longer_on_us()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Ev(InboundKind.Damage, h: Mob, h2: t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000, a: 5, b: 50);
        t.Tick(2);
        var w = t.Ctx.World;
        var slot = w.Entities.SlotOf(Mob);
        Assert.True((w.KindOf(slot, t.Clock.NowMs) & EntityKind.Aggro) != 0);

        // no hit and no swing at us for longer than the window (it leashed home): its last target is still us, but it
        // is not on us any more
        t.Tick(1, (int)EntityTable.AggroWindowMs + 50);
        Assert.Equal(0, (int)(w.KindOf(slot, t.Clock.NowMs) & EntityKind.Aggro));
    }

    [Fact]
    public void Dying_clears_who_is_on_us()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Ev(InboundKind.Damage, h: Mob, h2: t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000, a: 5, b: 50);
        t.Tick(2);
        var w = t.Ctx.World;
        var slot = w.Entities.SlotOf(Mob);
        Assert.True((w.KindOf(slot, t.Clock.NowMs) & EntityKind.Aggro) != 0);

        t.Ev(InboundKind.DeadMenu);
        t.Tick(2);
        Assert.Equal(0, (int)(w.KindOf(slot, t.Clock.NowMs) & EntityKind.Aggro));
    }

    [Fact]
    public void A_deaths_cost_is_measured_from_the_death_to_the_next_exp_a_second_death_included()
    {
        // NextA in CemDn01: died, revived at the entry point, died again 50 ms later, rode back; the constant said 40 s
        using var t = new TestBot();
        t.Tick(2);
        Assert.Equal(-1, t.Ctx.World.Economy.DeathCostS());
        var t0 = t.Clock.NowMs;
        t.Ev(InboundKind.DeadMenu);
        t.Tick(1, 200);
        t.Ev(InboundKind.DeadMenu);                                   // again at the revive point: part of the same cost
        t.Tick(1, 1000);
        t.Clock.NowMs = t0 + 180_000;
        t.Ev(InboundKind.SelfExp, a: 400);
        t.Tick(1);
        Assert.InRange(t.Ctx.World.Economy.DeathCostS(), 179, 182);
    }

    [Fact]
    public void A_death_counts_against_every_mob_type_that_hit_us_in_the_fight()
    {
        // a boss fought with its adds: the add's swing lands last, the boss must still learn it killed us
        using var t = new TestBot();
        var self = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: Mob, a: (long)EntityKind.Mob, b: 7, x: 5050, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: Mob + 1, a: (long)EntityKind.Mob, b: 8, x: 5040, y: 5000);
        t.Ev(InboundKind.Damage, h: Mob, h2: self, a: 5, b: 500);
        t.Tick(2, 1000);
        t.Ev(InboundKind.Damage, h: Mob + 1, h2: self, a: 5, b: 50);
        t.Tick(2);
        t.Ev(InboundKind.DeadMenu);
        t.Tick(2);
        Assert.Equal(1, t.Ctx.World.Economy.Mob(7).Deaths);
        Assert.Equal(1, t.Ctx.World.Economy.Mob(8).Deaths);
        // the target we died hunting is counted once too, the types that hit us not twice
        Assert.True(t.Ctx.World.Economy.CreditDeath(4012));
        Assert.False(t.Ctx.World.Economy.CreditDeath(4012));
        Assert.False(t.Ctx.World.Economy.CreditDeath(7));
        Assert.Equal(1, t.Ctx.World.Economy.Mob(4012).Deaths);
        Assert.Equal(1, t.Ctx.World.Economy.Mob(7).Deaths);
    }

    /// <summary>The work prices a pack death by each type's share of the mobs on us, and a death on the way not at all; the
    /// whole counts stay the strength record. Counted whole for each type, L1Joker's flights past EldPri01's gate boss with
    /// five more priced its whole level band a loss (2026-12-04).</summary>
    [Fact]
    public void A_pack_death_is_shared_for_the_works_price_and_one_on_the_way_taken_back()
    {
        using var t = new TestBot();
        var self = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        for (var i = 0; i < 3; i++)
            t.Ev(InboundKind.EntityAppeared, h: Mob + i, a: (long)EntityKind.Mob, b: 7, x: 5050u + (uint)i, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: Mob + 3, a: (long)EntityKind.Mob, b: 8, x: 5040, y: 5000);
        for (var i = 0; i < 4; i++) t.Ev(InboundKind.Damage, h: Mob + i, h2: self, a: 5, b: 500 - i);
        t.Tick(2);
        t.Ev(InboundKind.DeadMenu);
        t.Tick(2);
        var e = t.Ctx.World.Economy;
        Assert.Equal(1, e.Mob(7).Deaths);
        Assert.Equal(1, e.Mob(8).Deaths);
        Assert.Equal(0.75, e.Mob(7).DeathShare, 6);
        Assert.Equal(0.25, e.Mob(8).DeathShare, 6);
        Assert.Equal(0.75, e.Mob(7).LvDeathShare, 6);
        // on the way to a work: its shares come off the work's price, once; the whole counts stay
        Assert.True(e.DeathNotAtWork());
        Assert.False(e.DeathNotAtWork());
        Assert.Equal(0, e.Mob(7).DeathShare, 6);
        Assert.Equal(0, e.Mob(8).LvDeathShare, 6);
        Assert.Equal(1, e.Mob(7).Deaths);
        Assert.Equal(1, e.Mob(7).LvDeaths);
    }

    [Fact]
    public void A_loss_that_comes_before_the_dead_menu_is_not_a_free_death()
    {
        using var t = new TestBot();
        t.Tick(2);
        // the order on the wire (NextA 18:07): EXPLOST, then the dead menu, then the revive
        t.Ev(InboundKind.ExpLost, a: 312);
        t.Ev(InboundKind.DeadMenu);
        t.Tick(2);
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 1, x: 5000, y: 5000);
        t.Tick(2);
        Assert.True(t.Ctx.World.Economy.LossFraction(t.Ctx.World.Self.Level) != 0);
    }
}

/// <summary>A stun is charged to the type whose hit came with it (same frame), not spread over every type on us: a
/// LightingViVi's swing brought StaMob3Stun on NextA beside two VampireBats (EldPri01 02:53:21). Client data is BYO:
/// skipped without it.</summary>
public class StunLearnerTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";
    private const int ViVi = 322, Bat = 54, MobStun = 158;

    [Fact]
    public void A_stun_goes_to_the_type_whose_hit_came_with_it()
    {
        if (!Directory.Exists(Res)) return;
        var d = new Fiesta.Bot.Services.ClientData(Res);
        if (!d.IsNoActState(MobStun)) return;
        using var t = new TestBot(d);
        t.Ctx.Learners.Add(new StunLearner());
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: ViVi, x: 5050, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: Bat, x: 5060, y: 5000);
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 50);
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 100);
        t.Tick();
        t.Clock.NowMs += 1000;
        // the state first, the ViVi's swing in the same frame (the order the game sent them)
        t.Ev(InboundKind.SelfAbstate, a: MobStun, b: 1, c: 6000);
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 300, b: (long)t.Ctx.World.Self.Hp - 300);
        t.Tick();
        t.Clock.NowMs += 1000; t.Tick();
        Assert.Equal(6000, t.Ctx.World.Economy.Mob(ViVi).DisabledMs);
        Assert.Equal(0, t.Ctx.World.Economy.Mob(Bat).DisabledMs);
        // mounted, a walk threads past the Bat inside its sight (it cannot catch us), not past the ViVi: its stun stops the
        // ride with one hit (L1Mage, RouTemDn02 06:43:18)
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.MountSpeed, h: 9000, a: 38, b: 355);
        // fresh ones of each type, not on us (those on us are run from, not walked round)
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: ViVi, x: 7000, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2003, a: (long)EntityKind.Mob, b: Bat, x: 7000, y: 6000);
        t.Tick();
        var vivi = MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2002));
        var bat = MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2003));
        var full = MobSight.Circle(t.Ctx, t.Ctx.World.Entities.SlotOf(2002), anyFacing: true).R;
        Assert.NotNull(vivi);
        Assert.Equal(full, vivi!.Value.R, 6);
        if (bat is { } bb && MobSight.CatchRadius(t.Ctx, t.Ctx.World.Entities.SlotOf(2003), full) < full) Assert.True(bb.R < full);
    }

    /// <summary>Disabled time saved by the old spreading model is dropped on load; time saved by the new one is kept.</summary>
    [Fact]
    public void Disabled_time_from_the_old_model_is_dropped_on_load()
    {
        var saved = new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [ViVi] = [0, 10000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6000] },
            DisabledV: Economy.DisabledModelV);
        var b = new Economy();
        Assert.Equal(0, b.Import(saved, 1000, 1_000_000_000_000));
        Assert.Equal(6000, b.Mob(ViVi).DisabledMs);
        var c = new Economy();
        Assert.Equal(1, c.Import(saved with { DisabledV = 0 }, 1000, 1_000_000_000_000));
        Assert.Equal(0, c.Mob(ViVi).DisabledMs);
    }

    /// <summary>A type's kill time is its recent kills' once there are a few (kept across restarts), else the lifetime's:
    /// L1Joker's Hobs read 17.1 s from its lower-level kills while it killed them in ~7 s at level 40 (2026-12-03 00:47).</summary>
    [Fact]
    public void A_types_kill_time_is_its_recent_kills_once_there_are_a_few()
    {
        // 100 kills over 1,700 s lifetime (17 s each), the recent ones at 7 s
        var recent = new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> {
            [ViVi] = [100, 1_700_000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 7_000, 20, 0] });
        var e = new Economy();
        e.Import(recent, 1000, 1_000_000_000_000);
        Assert.Equal(7000, e.Mob(ViVi).KillMs, 3);
        // an older record without the recent fields: the lifetime's
        var old = new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> {
            [ViVi] = [100, 1_700_000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0] });
        var o = new Economy();
        o.Import(old, 1000, 1_000_000_000_000);
        Assert.Equal(17000, o.Mob(ViVi).KillMs, 3);
    }

    [Fact]
    public void A_stun_with_no_hit_is_spread_over_every_type_on_us()
    {
        if (!Directory.Exists(Res)) return;
        var d = new Fiesta.Bot.Services.ClientData(Res);
        if (!d.IsNoActState(MobStun)) return;
        using var t = new TestBot(d);
        t.Ctx.Learners.Add(new StunLearner());
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: ViVi, x: 5050, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: Bat, x: 5060, y: 5000);
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 50);
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 100);
        t.Tick();
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.SelfAbstate, a: MobStun, b: 1, c: 6000);
        t.Tick();
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 10, b: (long)t.Ctx.World.Self.Hp - 10);   // a hit well after it
        t.Tick();
        Assert.Equal(6000, t.Ctx.World.Economy.Mob(ViVi).DisabledMs);
        Assert.Equal(6000, t.Ctx.World.Economy.Mob(Bat).DisabledMs);
    }

    /// <summary>A slow is charged to the type whose hit came with it (a kite cannot run from it: Burst.Kites), and never spread
    /// over every type on us - one area slow would mark a whole train unkitable.</summary>
    [Fact]
    public void A_slow_goes_to_the_hit_it_came_with_and_is_never_spread()
    {
        if (!Directory.Exists(Res)) return;
        var d = new Fiesta.Bot.Services.ClientData(Res);
        var slow = -1;
        for (var i = 0; i < 2000 && slow < 0; i++)
            if (d.IsSlowStateIndex(i) && !d.IsNoActState(i) && !d.IsRootState(i)) slow = i;
        Assert.True(slow >= 0, "no slow state in the client data");
        using var t = new TestBot(d);
        t.Ctx.Learners.Add(new StunLearner());
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: ViVi, x: 5050, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: Bat, x: 5060, y: 5000);
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 50);
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 100);
        t.Tick();
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.SelfAbstate, a: slow, b: 1, c: 4000);
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 30, b: (long)t.Ctx.World.Self.Hp - 30);
        t.Tick();
        t.Clock.NowMs += 1000; t.Tick();
        Assert.Equal(1, t.Ctx.World.Economy.Mob(ViVi).Slows);
        Assert.Equal(0, t.Ctx.World.Economy.Mob(Bat).Slows);
        // ... one with no hit beside it is charged to nobody
        t.Clock.NowMs += 5000;
        t.Ev(InboundKind.SelfAbstate, a: slow, b: 1, c: 4000);
        t.Tick();
        t.Clock.NowMs += 1000; t.Tick();
        Assert.Equal(1, t.Ctx.World.Economy.Mob(ViVi).Slows);
        Assert.Equal(0, t.Ctx.World.Economy.Mob(Bat).Slows);
    }
}

/// <summary>A mob on the players' side (a town guard) is no danger to walk round: a lv-150 Town Guard bent NextA's walks round
/// its sight at weight 87 (Urg 15:33). Client data is BYO: skipped without it.</summary>
public class PlayerSideSightTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";
    private const int Guard = 9908, Hostile = 331;

    [Fact]
    public void A_town_guard_casts_no_sight_circle_to_walk_round()
    {
        if (!Directory.Exists(Res)) return;
        var d = new Fiesta.Bot.Services.ClientData(Res);
        if (d.Mob(Guard) is not { IsPlayerSide: true } || d.Mob(Hostile) is not { IsPlayerSide: false }) return;
        using var t = new TestBot(d);
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: Guard, x: 7000, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: Hostile, x: 7000, y: 6000);
        t.Tick(2);
        Assert.Null(MobSight.AvoidCircle(t.Ctx, t.Ctx.World.Entities.SlotOf(2000)));
        Assert.False(MobSight.Notices(t.Ctx, t.Ctx.World.Entities.SlotOf(2000)));
        Assert.True(MobSight.Notices(t.Ctx, t.Ctx.World.Entities.SlotOf(2001)) == t.Ctx.World.Entities.Level(t.Ctx.World.Entities.SlotOf(2001)) + GameRules.MobIgnoresLevelGap >= t.Ctx.World.Self.Level);
    }
}

/// <summary>A rider whose leg leads away from a slower mob rides away from it, whatever its reach: the trip goes on (L1Cleric's
/// trip out of EldPriDn01 gave way to flee hops with an Incubus behind it, 15:45:58-15:49:19). A mob ahead on the leg is not
/// ridden away from. Client data is BYO: skipped without it.</summary>
public class RidesAwayTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";
    private const int Incubus = 506;

    [Fact]
    public void A_mob_behind_the_leg_is_ridden_away_from_and_one_ahead_is_not()
    {
        if (!Directory.Exists(Res)) return;
        var d = new Fiesta.Bot.Services.ClientData(Res);
        Assert.True(d.Mob(Incubus) is { RunSpeed: > 0 and < 300 }, "an Incubus runs slower than a mount");
        using var t = new TestBot(d);
        t.Tick(30);
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.MountSpeed, h: 9000, a: 38, b: 355);
        t.Tick();
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: Incubus, x: (uint)(px - 250), y: (uint)py);   // behind
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: Incubus, x: (uint)(px + 250), y: (uint)py);   // ahead
        t.Ctx.Move.Order(new MoveOrder(px + 2000, py, false, 10, ActionId.None), t.Ctx, 1);   // east
        t.TickUntil(() => t.Ctx.Move.Moving, 2000);
        var c = new Fiesta.Bot.Api.CombatModule(t.Ctx);
        Assert.True(c.Faster(2000), "mounted, faster than an Incubus");
        // ... and the kite's question in the saddle is asked at our foot speed (the train arrives once we get off)
        var onFoot = d.Mob(Incubus)!.RunSpeed / t.Ctx.World.Self.FootRunSpeed < Fiesta.Bot.Agent.MobSight.OutrunRatio;
        Assert.Equal(onFoot, c.FasterOnFoot(2000));
        Assert.True(t.Ctx.World.Self.RunSpeed > t.Ctx.World.Self.FootRunSpeed, "the mount is faster than our feet");
        Assert.True(c.RidesAway(2000), "behind the leg: ridden away from");
        Assert.False(c.RidesAway(2001), "ahead on the leg: not ridden away from");
    }
}

/// <summary>A ride keeps out of a rooting type's full sight, as of a stunner's: a root stops the ride (L1Cleric, Nox entangle
/// in the saddle with 10 behind it, EldPriDn01 22:07:13-17).</summary>
public class RooterRideTests
{
    [Fact]
    public void A_rooting_type_is_not_outrun_by_a_ride()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.MountSpeed, h: 9000, a: 38, b: 355);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: (uint)(px + 2000), y: (uint)py);
        t.Tick();
        var sl = t.Ctx.World.Entities.SlotOf(2001);
        var full = MobSight.Circle(t.Ctx, sl, anyFacing: true).R;
        var before = MobSight.AvoidCircle(t.Ctx, sl);
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [1, 10000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1] }), 0, 0);
        var after = MobSight.AvoidCircle(t.Ctx, sl);
        Assert.NotNull(after);
        Assert.Equal(full, after!.Value.R, 6);
        if (before is { } b) Assert.True(b.R <= after.Value.R);
    }
}
