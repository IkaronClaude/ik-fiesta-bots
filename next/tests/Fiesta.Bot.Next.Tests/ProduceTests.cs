using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Production: the frames of a captured Elrue [1] production and the cast's result.</summary>
public class ProduceTests
{
    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    [Fact]
    public void Production_frames_from_a_capture_are_decoded()
    {
        var t = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016));
        var sink = new Sink();
        t.Dispatch(0x4823, new byte[] { 0xAD, 0x71, 0x01, 0x0B }, 0, sink);         // field 29101 chosen
        t.Dispatch(0x481D, new byte[] { 0x20, 0x4E, 0x02, 0, 0, 0 }, 0, sink);      // recipe 20000 mastery 2
        t.Dispatch(0x203B, new byte[] { 0x40, 0x1F, 0x01, 0x0B }, 0, sink);         // made item 8000
        Assert.Equal((InboundKind.ProduceField, 29101L, 0x0B01L), (sink.E[0].Kind, sink.E[0].A, sink.E[0].B));
        Assert.Equal((InboundKind.SkillExp, 20000L, 2L), (sink.E[1].Kind, sink.E[1].A, sink.E[1].B));
        Assert.Equal((InboundKind.ProduceMade, 8000L, 0x0B01L), (sink.E[2].Kind, sink.E[2].A, sink.E[2].B));
    }

    [Fact]
    public void A_production_cast_resolves_on_the_make_and_records_mastery()
    {
        using var t = new TestBot();
        t.Tick(2);
        var a = t.Ctx.Actions.Issue(ActionKind.Produce, 1, 20000, 0, [IntentEncoder.Raw(IntentEncoder.OpProduceCast, [0x20, 0x4E], -1)]);
        t.Tick();
        Assert.Contains(IntentEncoder.OpProduceCast, t.Sent);
        t.Ev(InboundKind.SkillExp, a: 20000, b: 4);
        t.Ev(InboundKind.ProduceMade, a: 8000, b: 0x0B01);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
        Assert.Equal(4, t.Ctx.World.Skills.Mastery[20000]);
        var b = t.Ctx.Actions.Issue(ActionKind.Produce, 1, 20000, 0, [IntentEncoder.Raw(IntentEncoder.OpProduceCast, [0x20, 0x4E], -1)]);
        t.Tick();
        t.Ev(InboundKind.ProduceFail, a: 0x0B05);
        t.Tick();
        Assert.Equal((ActionState.Refused, (ushort)0x0B05), (t.Ctx.Actions.Get(b).State, t.Ctx.Actions.Get(b).Code));
    }

    [Fact]
    public void A_call_to_a_missing_function_of_any_api_module_fails_the_lint()
    {
        var mods = typeof(Fiesta.Bot.Api.ProduceModule).Assembly.GetTypes()
            .Select(t => t.GetCustomAttributes(false).FirstOrDefault(a => a.GetType().Name == "LuaModuleAttribute"))
            .Where(a => a is not null).Select(a => (string)a!.GetType().GetProperties().First(p => p.PropertyType == typeof(string)).GetValue(a)!).ToList();
        Assert.Contains("produce", mods);
        var src = "local M = {}\nfunction M.t()\n" + string.Concat(mods.Select(m => $"  {m}.zzNope()\n")) + "end\nreturn M\n";
        const string yaml = """
brain: x
api: 3
modules: [brain/x/m]
layers:
  - name: l
    priority: 1
    machine:
      initial: s
      states:
        s:
          tick: m.t
          terminal: true
""";
        var lint = Fiesta.Bot.Brain.BrainLinter.Lint(Fiesta.Bot.Brain.BrainLoader.Parse(yaml), new Dictionary<string, string> { ["brain/x/m"] = src });
        foreach (var m in mods) Assert.Contains(lint, l => l.Code == "API_NAME" && l.Message.Contains($"{m}.zzNope"));
    }

    [Fact]
    public void A_removed_agent_is_not_ticked_once_RemoveAndWait_returns()
    {
        using var t = new TestBot();
        var ticks = new Fiesta.Bot.Fleet.TickScheduler(2, TimeSpan.FromMilliseconds(5));
        ticks.Start();
        try
        {
            ticks.Add(t.Agent);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (t.Ctx.Tick < 3 && DateTime.UtcNow < until) Thread.Sleep(5);
            Assert.True(t.Ctx.Tick >= 3);
            Assert.True(ticks.RemoveAndWait(t.Agent, TimeSpan.FromSeconds(5)));
            var after = t.Ctx.Tick;
            Thread.Sleep(100);
            Assert.Equal(after, t.Ctx.Tick);
        }
        finally { ticks.Dispose(); }
    }

    [Fact]
    public void A_skill_learned_from_a_book_is_in_the_skill_book_at_once()
    {
        // captured: ITEM_USE_ACK 0x0700 for Fire Bolt [02], then SKILL_LEARNSUC {0x1799, 0}
        var sink = new Sink();
        DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016)).Dispatch(0x4804, new byte[] { 0x99, 0x17, 0x00 }, 0, sink);
        Assert.Equal((InboundKind.SkillLearned, 6041L), (sink.E[0].Kind, sink.E[0].A));
        using var t = new TestBot();
        t.Tick(2);
        t.In.TryWrite(sink.E[0]);
        t.Tick();
        Assert.True(t.Ctx.World.Skills.Has(6041));
    }

    [Fact]
    public void A_quest_the_npc_will_not_start_fails_the_talk_with_the_servers_code()
    {
        // captured at Nina (Eld): QUEST_SELECT_START_REQ {27, 20028} -> QUEST_SELECT_START_ACK {27, 20028, 0x0B47}
        var sink = new Sink();
        DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016)).Dispatch(0x4410, new byte[] { 0x1B, 0x00, 0x3C, 0x4E, 0x47, 0x0B }, 0, sink);
        Assert.Equal((InboundKind.QuestAck, 0x4410L, 0x0B47L, 20028L), (sink.E[0].Kind, sink.E[0].A, sink.E[0].B, sink.E[0].C));
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: 21624, a: (long)EntityKind.Npc, b: 27, x: 5020, y: 5000);
        t.Tick();
        var a = t.Ctx.Procedures.Start(new QuestDialogueProcedure(21624, 20028, -1), ActionKind.Talk, 1, t.Ctx);
        t.Ev(InboundKind.NpcMenu, a: 27);
        t.Tick();
        Assert.Contains(IntentEncoder.OpQuestSelectStart, t.Sent);
        t.In.TryWrite(sink.E[0]);
        t.Tick(100);   // 5 s: no page follows
        var r = t.Ctx.Procedures.Recent.Last();
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(a).State);
        Assert.Contains("not offered by the NPC", r.P.FailReason);
        Assert.Contains("0x0B47", r.P.FailReason);
        // the action carries the game's code, so the brain reads why (it saw only 'failed: ok' and travelled back to the
        // quest every 30 min: L1Mage, 65481, 00:19 / 00:49)
        Assert.Equal(0x0B47, t.Ctx.Actions.Get(a).Code);
        Assert.Contains("not offered by the NPC", ErrorCodes.Describe(t.Ctx.Actions.Get(a).Code));
    }

    /// <summary>A fight left with the mob alive (we fled, it left view, we changed map) counts its time toward the type's
    /// kill time: only kills added fight time, so a type we keep failing to finish was priced as cheap as one we kill.</summary>
    [Fact]
    public void A_fight_left_with_the_mob_alive_counts_toward_its_kill_time()
    {
        using var t = new TestBot();
        t.Tick(5);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5000); t.Tick();
        t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 10, b: 90); t.Tick();
        t.Clock.NowMs += 3000;
        t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 10, b: 80); t.Tick();
        t.Clock.NowMs += 5000;
        t.Ev(InboundKind.EntityLeft, h: 2000); t.Tick();                              // fled: it leaves view alive
        var c = t.Ctx.World.Economy.Mob(1);
        Assert.Equal((1, 0), (c.Abandons, c.Kills));
        Assert.InRange(c.FightMs, 3000, 3100);                                        // first to last hit (a tick is 50 ms)
        // one of the type killed in 2 s: the kill time now carries the failed try
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5000); t.Tick();
        t.Ev(InboundKind.Damage, h: me, h2: 2001, a: 50, b: 50); t.Tick();
        t.Clock.NowMs += 2000;
        t.Ev(InboundKind.Damage, h: me, h2: 2001, a: 50, b: 0); t.Ev(InboundKind.EntityDied, h: 2001); t.Tick();
        c = t.Ctx.World.Economy.Mob(1);
        Assert.Equal(1, c.Kills);
        Assert.InRange(c.FightMs, 5000, 5200);
    }

    [Fact]
    public void The_ledger_learns_what_a_mob_type_costs_and_pays()
    {
        using var t = new TestBot();
        t.Tick(2);
        for (var k = 0; k < 2; k++)
        {
            var h = 2000 + k;
            t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Tick();
            t.Ev(InboundKind.Damage, h: 1000, h2: h, a: 50, b: 450);     // our first hit
            t.Ev(InboundKind.Damage, h: h, h2: 1000, a: 10, b: 80);      // it hits back: in combat
            t.Tick(20);                                                   // 1 s
            t.Ev(InboundKind.StoneUse, a: 0);                             // a stone in the fight
            t.Tick(20);                                                   // 1 s
            t.Ev(InboundKind.EntityDied, h: h, h2: 1000);
            t.Ev(InboundKind.SelfExp, h: h, a: 40);                        // EXPGAIN names the mob
            t.Tick();
        }
        t.Ev(InboundKind.SelfExp, h: -1, a: 300);                         // a quest reward: no mob
        t.Tick();
        var c = t.Ctx.World.Economy.Mob(1);
        Assert.Equal(2, c.Kills);
        Assert.Equal(80, c.Exp);
        Assert.Equal(2, c.Stones);
        Assert.InRange(c.FightMs / c.Kills, 1500, 3000);
        Assert.Equal(300, t.Ctx.World.Economy.QuestExp);
    }

    [Fact]
    public void A_production_field_we_work_is_known_from_the_login_skill_list()
    {
        // live 21:31: NextM knows Stone Production (29101) from the login skill list but asked to choose it again every
        // minute (refused 0x0B13): fields were only learned from a choice ack
        using var t = new TestBot();
        t.Tick(2);
        var p = new Fiesta.Bot.Api.ProduceModule(t.Ctx);
        Assert.False(p.HasField(29101));
        t.Ev(InboundKind.SkillLearned, a: 29101);
        t.Tick();
        Assert.True(p.HasField(29101));
    }

    [Fact]
    public void The_item_upgrade_request_matches_the_real_client_and_its_answer_resolves_it()
    {
        // real client (GearEnchantment capture): item in bag slot 2, Elrue in 7, red safety in 6, none right, gold in 10
        var i = IntentEncoder.Upgrade(2, 7, 6, 0xFF, 10, -1);
        Assert.Equal((ushort)0x3017, i.Opcode);
        Assert.Equal(new byte[] { 0x02, 0x07, 0x06, 0xFF, 0, 0, 0, 0, 0x0A }, i.Payload.ToArray());
        var sink = new Sink();
        var table = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016));
        table.Dispatch(0x3018, new byte[] { 0xC3, 0x08 }, 0, sink);   // success
        table.Dispatch(0x3018, new byte[] { 0xC9, 0x08 }, 0, sink);   // refused, nothing consumed
        Assert.Equal((InboundKind.UpgradeAck, 0x08C3L), (sink.E[0].Kind, sink.E[0].A));
        using var t = new TestBot();
        t.Tick(2);
        var act = new Fiesta.Bot.Api.ActModule(t.Ctx);
        var a = act.Upgrade(2, 7);
        t.Tick();
        Assert.Contains(IntentEncoder.OpUpgrade, t.Sent);
        t.In.TryWrite(sink.E[0]);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(new ActionId(a)).State);
        Assert.Equal(0x08C3, t.Ctx.Actions.Get(new ActionId(a)).Code);
        var b = act.Upgrade(2, 7);
        t.Tick();
        t.In.TryWrite(sink.E[1]);
        t.Tick();
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(new ActionId(b)).State);
    }

    [Fact]
    public void An_upgrade_at_a_smith_leaves_its_menu_open_as_the_client_does()
    {
        // real client: NPCCLICK -> NPCMENUOPEN_REQ (smith) -> no menu answer -> ITEM_UPGRADE_REQ -> ACK -> END_OF_TRADE
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 28, x: 5050, y: 5000);
        t.Tick();
        t.Sent.Clear();
        var npc = new Fiesta.Bot.Api.NpcModule(t.Ctx);
        var a = npc.UpgradeAt(3000, 19, 21);
        t.Tick();
        Assert.Contains(IntentEncoder.OpNpcClick, t.Sent);
        t.Ev(InboundKind.NpcMenu, h: 3000, a: 28);
        t.Tick();
        Assert.Contains(IntentEncoder.OpUpgrade, t.Sent);
        Assert.DoesNotContain(IntentEncoder.OpNpcMenuAck, t.Sent);
        t.Ev(InboundKind.UpgradeAck, a: 0x08C3);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(new ActionId(a)).State);
        Assert.Equal(0x08C3, t.Ctx.World.Bag.LastUpgradeCode);
    }

    [Fact]
    public void A_death_exp_loss_is_decoded_applied_and_measured_but_never_below_the_level_start()
    {
        // BAT_EXPLOST 0x2411 {explost u32} on a death above the level's start
        var sink = new Sink();
        DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016)).Dispatch(0x2411, new byte[] { 0x72, 0x00, 0x00, 0x00 }, 0, sink);
        Assert.Equal((InboundKind.ExpLost, 114L), (sink.E[0].Kind, sink.E[0].A));
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.SelfExpBand, a: 10000, b: 21400);
        t.Ev(InboundKind.SelfExp, a: 10500);       // 500 into the level
        t.Tick();
        t.In.TryWrite(sink.E[0]);
        t.Tick();
        Assert.Equal(10386, t.Ctx.World.Self.Exp);
        Assert.Equal((114L, 1), t.Ctx.World.Economy.ExpLost);
        var econ = new Fiesta.Bot.Api.EconModule(t.Ctx);
        Assert.Equal((114.0, 1), econ.ExpLost());
        t.Ev(InboundKind.ExpLost, a: 5000);           // more than is into the level: it stops at the level's start
        t.Tick();
        Assert.Equal(10000, t.Ctx.World.Self.Exp);
    }

    [Fact]
    public void A_death_is_never_learned_to_be_free()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.SelfExpBand, a: 10000, b: 20000);
        t.Ev(InboundKind.SelfExp, a: 15000);
        t.Tick();
        var e = t.Ctx.World.Economy;
        Assert.Equal(-1, e.LossFraction(10));             // nothing measured: the brain uses its prior
        // a death revived with no loss frame (a Blessing of Teva, or a frame we missed) teaches nothing: still the prior
        t.Ev(InboundKind.DeadMenu, a: 180); t.Tick();
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 1, x: 5000, y: 5000); t.Tick();
        Assert.Equal(-1, e.LossFraction(10));
        t.Ev(InboundKind.SelfLevel, a: 21); t.Tick();
        t.Ev(InboundKind.ExpLost, a: 100); t.Tick();        // 1 % of the 10000 span at 21 (the frame before the dead menu)
        t.Ev(InboundKind.DeadMenu, a: 180); t.Tick();
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 1, x: 5000, y: 5000); t.Tick();
        Assert.Equal(0.01, e.LossFraction(21), 6);
        Assert.Equal(0.01, e.LossFraction(25), 6);         // the nearest measured level below
        Assert.Equal(0.01, e.LossFraction(10), 6);         // below every measured level: the nearest above, never 0
    }

    [Fact]
    public void The_rest_tent_is_pitched_and_folded_with_its_acks()
    {
        // PITCHTENT_REQ 0x2027 -> PITCHTENT_ACK {0x0A81}; FOLDTENT_REQ 0x202A -> FOLDTENT_ACK {0x0A81}; a refusal carries why
        var sink = new Sink();
        var table = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016));
        table.Dispatch(0x2028, new byte[] { 0x81, 0x0A }, 0, sink);
        table.Dispatch(0x2028, new byte[] { 0x83, 0x0A }, 0, sink);
        table.Dispatch(0x202B, new byte[] { 0x81, 0x0A }, 0, sink);
        Assert.Equal((InboundKind.Tent, 1L, 0x0A81L), (sink.E[0].Kind, sink.E[0].A, sink.E[0].B));
        Assert.Equal(0x0A83L, sink.E[1].B);
        Assert.Equal(0L, sink.E[2].A);
        using var t = new TestBot();
        t.Tick(2);
        var act = new Fiesta.Bot.Api.ActModule(t.Ctx);
        var refused = act.PitchTent();
        t.Tick();
        Assert.Contains(IntentEncoder.OpPitchTent, t.Sent);
        t.In.TryWrite(sink.E[1]);
        t.Tick();
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(new ActionId(refused)).State);
        var a = act.PitchTent();
        t.Tick();
        t.In.TryWrite(sink.E[0]);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(new ActionId(a)).State);
        Assert.True(t.Ctx.World.Self.TentPitched);
        act.FoldTent();
        t.Tick();
        t.In.TryWrite(sink.E[2]);
        t.Tick();
        Assert.False(t.Ctx.World.Self.TentPitched);
    }

    [Fact]
    public void The_economy_ledger_survives_a_restart()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Tick();
        t.Ev(InboundKind.Damage, h: 1000, h2: 2000, a: 50, b: 450);
        t.Tick(40);
        t.Ev(InboundKind.EntityDied, h: 2000, h2: 1000);
        t.Ev(InboundKind.SelfExp, h: 2000, a: 70);
        t.Tick();
        var now = t.Clock.NowMs;
        var saved = t.Ctx.World.Economy.Export(now, 1_800_000_000_000 + now);
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        // a new process: another clock origin, ten minutes later on the wall clock
        var back = System.Text.Json.JsonSerializer.Deserialize<Fiesta.Bot.Agent.Economy.Saved>(json)!;
        var e = new Fiesta.Bot.Agent.Economy();
        e.Import(back, 5_000, 1_800_000_000_000 + now + 600_000);
        Assert.Equal(1, e.Mob(1).Kills);
        Assert.Equal(70, e.Mob(1).Exp);
        Assert.True(e.Rates(30, 5_000).ExpH > 0);
        // the restored ledger began before this process (a negative local time): rates are over its real age (10+ min),
        // not over a minute (70 exp in ~11 min is ~380/h, never thousands)
        Assert.InRange(e.Rates(30, 5_000).ExpH, 1, 1000);
    }

    [Fact]
    public void Battle_mode_follows_the_server()
    {
        // live 22:58-23:12: NextM believed it was in battle mode and cast into 0x0FC0 every 10 s for 15 minutes
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.World.Self.GetType().GetProperty("BattleMode")!.SetValue(t.Ctx.World.Self, true);
        t.Ev(InboundKind.CastFail, a: 0x0FC0);
        t.Tick();
        Assert.False(t.Ctx.World.Self.BattleMode);
        t.Ev(InboundKind.EntityMode, h: 1000, a: 2);
        t.Tick();
        Assert.True(t.Ctx.World.Self.BattleMode);
        t.Ev(InboundKind.EntityMode, h: 1000, a: 1);
        t.Tick();
        Assert.False(t.Ctx.World.Self.BattleMode);
        // the tent leaves battle mode without a broadcast: a fold ack clears it, so the next attack asks again
        t.Ev(InboundKind.EntityMode, h: 1000, a: 2);
        t.Tick();
        t.Ev(InboundKind.Tent, a: 0, b: 0x0A81);
        t.Tick();
        Assert.False(t.Ctx.World.Self.BattleMode);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5060, y: 5000);
        t.Tick();
        t.Sent.Clear();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        Assert.Contains(IntentEncoder.OpChangeMode, t.Sent);
    }

    [Fact]
    public void A_cast_refused_as_another_cast_in_progress_holds_every_cast_600_ms()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.CastFail, a: 0x0FC4);
        t.Tick();
        Assert.True(t.Ctx.Combat.Casting(t.Clock.NowMs));
        t.Tick(15);   // 750 ms
        Assert.False(t.Ctx.Combat.Casting(t.Clock.NowMs));
    }

    /// <summary>A move does not lift the hold after a refused cast (it cancels a cast in progress, not the hold): wiped by
    /// each approach step, L1Sentinel re-sent its cast every ~100 ms - 115 refusals 0x0FC4 in 10 s (EldGbl01 15:12:14).</summary>
    [Fact]
    public void A_move_does_not_lift_the_hold_after_a_refused_cast()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.CastFail, a: 0x0FC4);
        t.Tick();
        t.Ctx.Combat.OnMoved(t.Ctx);
        Assert.True(t.Ctx.Combat.Casting(t.Clock.NowMs), "the move lifted the refusal hold");
    }
}
