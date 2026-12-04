using Fiesta.Bot.Agent;
using Fiesta.Bot.Api;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Client data with two instant damage skills (data damage 15 and 25, cooldowns 1 s and 3 s, 5 SP each).</summary>
public sealed class BurstData : IClientData
{
    private readonly TestData _t = new();
    public static readonly ActiveSkillRow S1 = new(1, "TestBolt01", "Test Bolt", 1, 300, 0, 1, 0, 3000, 0, 0, 5, 0, false, 0, 2, 0, 0, 0, 0, 0, 20, 30, "TestBolt", "-", "-", "-", "-");
    private readonly ActiveSkillRow _s1 = S1;
    public BurstData() { }
    /// <summary>With another skill 1 (a heal, ...).</summary>
    public BurstData(ActiveSkillRow s1) { _s1 = s1; }
    public MobInfoRow? Mob(int id) => _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => id == 1 ? _s1 : _t.Skill(id);
    public ItemInfoRow? Item(int id) => _t.Item(id);
    public MapInfoRow? Map(int id) => _t.Map(id);
    public MapInfoRow? Map(string mapName) => _t.Map(mapName);
    public QuestDef? Quest(int id) => _t.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>The test data with a second mob type (id 2) like the first.</summary>
public sealed class TwoMobData : IClientData
{
    private readonly TestData _t = new();
    public MobInfoRow? Mob(int id) => id == 2 ? TestData.M with { Id = 2, InxName = "TestMob2" } : _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => _t.Skill(id);
    public ItemInfoRow? Item(int id) => _t.Item(id);
    public MapInfoRow? Map(int id) => _t.Map(id);
    public MapInfoRow? Map(string mapName) => _t.Map(mapName);
    public QuestDef? Quest(int id) => _t.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary><see cref="BurstData"/> and a weak area stun (skill 2: 10 targets within 200, a stun longer than any fight).</summary>
public sealed class StunBurstData : IClientData
{
    private readonly BurstData _b = new();
    public static readonly ActiveSkillRow Stun = BurstData.S1 with { Id = 2, InxName = "TestStun01", Name = "Test Stun", Area = 200, TargetNumber = 10, MinMa = 1, MaxMa = 2, DelayMs = 20000, StunKeepMs = 600000, StunChance = 1 };
    public MobInfoRow? Mob(int id) => _b.Mob(id);
    public ActiveSkillRow? Skill(int id) => id == 2 ? Stun : _b.Skill(id);
    public ItemInfoRow? Item(int id) => _b.Item(id);
    public MapInfoRow? Map(int id) => _b.Map(id);
    public MapInfoRow? Map(string mapName) => _b.Map(mapName);
    public QuestDef? Quest(int id) => _b.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>The burst decision: time to kill from the soonest-available cast queue against time to die from what is on
/// us, both on the pessimistic side of their measured spread.</summary>
public class BurstTests
{
    private static TestBot Fight(int mobHp, int[] attackers)
    {
        var t = new TestBot(new BurstData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Tick(2);
        var h = 2000;
        foreach (var a in attackers)
        {
            t.Ev(InboundKind.EntityAppeared, h: a, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Ev(InboundKind.EntityHp, h: a, a: a == h ? mobHp : 500, b: 500);
        }
        t.Tick();
        // the mob type is measured: 20 a hit every 1 s (every attacker is this type)
        for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
        return t;
    }

    /// <summary>The Lua burst is decided once per target and form per tick (the brain asks it of the same mobs several
    /// times a tick; L1Cleric's combat layer overran its budget in a pack and halted, 04:22) - and never served stale:
    /// the next tick decides again on the world as it is then.</summary>
    [Fact]
    public void The_lua_burst_is_decided_once_a_tick_and_fresh_the_next()
    {
        using var t = Fight(mobHp: 90, attackers: [2000]);
        var combat = new CombatModule(t.Ctx);
        var a = combat.Burst(2000);
        Assert.Equal(a, combat.Burst(2000));                  // the same tick: the same answer
        Assert.True(a.Commit, $"ttk {a.Ttk} ttd {a.Ttd}");
        t.Ev(InboundKind.SelfHp, a: 15);                      // the world changes ...
        t.Tick();                                             // ... and the next tick sees it
        var b = combat.Burst(2000);
        Assert.True(b.Ttd < a.Ttd, $"before {a.Ttd} after {b.Ttd}");
        Assert.False(b.Commit);
    }

    [Fact]
    public void A_two_hit_mob_with_both_skills_ready_commits_in_a_fraction_of_a_second()
    {
        using var t = Fight(mobHp: 35, attackers: [2000]);   // 15 + 25 = 40 >= 35: two casts, both instant and ready
        var p = Burst.Decide(t.Ctx, 2000, swings: false);
        Assert.True(p.Commit, p.Why);
        Assert.True(p.TtkS < 0.5, $"ttk {p.TtkS}");
        Assert.Equal(2, p.Steps);
        Assert.True(p.TtdS > p.TtkS);
    }

    [Fact]
    public void The_same_mob_with_skills_on_cooldown_and_low_hp_backs_off()
    {
        using var t = Fight(mobHp: 35, attackers: [2000]);
        // both skills just used: 1 s and 3 s to wait; 15 HP left against 20 a second
        t.Ev(InboundKind.SkillCastStart, a: 0, b: 1); t.Ev(InboundKind.SkillCastStart, a: 1, b: 2);
        t.Ev(InboundKind.SelfHp, a: 15);
        t.Tick();
        var p = Burst.Decide(t.Ctx, 2000, swings: false);
        Assert.False(p.Commit, $"{p.Why} ttk {p.TtkS} ttd {p.TtdS}");
        Assert.True(p.TtdS < 1.0);
    }

    [Fact]
    public void Every_attacker_on_us_shortens_the_time_to_die()
    {
        using var one = Fight(mobHp: 90, attackers: [2000]);
        using var three = Fight(mobHp: 90, attackers: [2000, 2001, 2002]);
        foreach (var t in new[] { three })
            foreach (var h in new[] { 2001, 2002 })
                t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        three.Tick();
        var p1 = Burst.Decide(one.Ctx, 2000, swings: false);
        var p3 = Burst.Decide(three.Ctx, 2000, swings: false);
        Assert.True(p3.TtdS < p1.TtdS / 2, $"one {p1.TtdS} three {p3.TtdS}");
        // 90 HP takes the queue ~3 s (15 every 1 s + 25 every 3 s) against 5 s to die under one attacker, ~1.7 s under three
        Assert.True(p1.Commit, $"one: {p1.Why} ttk {p1.TtkS} ttd {p1.TtdS}");
        Assert.False(p3.Commit, $"three: {p3.Why} ttk {p3.TtkS} ttd {p3.TtdS}");
    }

    /// <summary>A measured attacker's hits land as hits on its interval, not as a rate: one that just hit us strikes again
    /// one interval later, one that has not struck yet strikes at once (NextA lost 811 HP in 0.5 s to the opening hits of
    /// a ~300 dps pack read as 'ttd 9.9 s', EldGbl01 07:15:37-41).</summary>
    [Fact]
    public void Hits_land_on_the_attackers_interval_from_its_last_hit_or_at_once()
    {
        double Ttd(bool justHit)
        {
            using var t = new TestBot(new BurstData());
            t.Ev(InboundKind.SkillLearned, a: 1);
            t.Tick(2);
            t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Ev(InboundKind.EntityHp, h: 2000, a: 500, b: 500);
            t.Tick();
            // 250 a hit every 3 s (~83 dps); 400 HP: two hits kill us
            for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 250); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 3000); }
            if (justHit) t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 250, b: 400);
            t.Ev(InboundKind.SelfHp, a: 400);
            t.Tick();
            return Burst.Decide(t.Ctx, 2000, swings: false).TtdS;
        }
        var fresh = Ttd(justHit: false);   // hits at 0 and 3 s: dead at the second
        var after = Ttd(justHit: true);    // hits at 3 and 6 s
        Assert.InRange(fresh, 2.8, 3.1);
        Assert.InRange(after, 5.8, 6.1);   // as a rate: 400 / 83 = 4.8 s for both
    }

    /// <summary>The fight is won when everything on us is dead, not the target alone: a quick target with two strong
    /// mobs on us is a back-off, the same target with two weak ones a commit.</summary>
    [Fact]
    public void The_pack_left_after_the_target_decides_the_fight()
    {
        Burst.Plan Decide(int packHp)
        {
            using var t = Fight(mobHp: 35, attackers: [2000, 2001, 2002]);   // 15 + 25 = 40 >= 35: the target dies at once
            foreach (var h in new[] { 2001, 2002 })
            {
                t.Ev(InboundKind.EntityHp, h: h, a: packHp, b: 500);
                t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
            }
            t.Tick();
            return Burst.Decide(t.Ctx, 2000, swings: false);
        }
        var strong = Decide(500);
        var weak = Decide(10);
        Assert.True(strong.TtkS < 1, $"the target alone dies at once: ttk {strong.TtkS}");
        Assert.False(strong.Commit, $"two 500-HP mobs stay on us: {strong.Why} ttk {strong.TtkS} ttd {strong.TtdS}");
        Assert.Equal("the rest of the pack kills us", strong.Why);
        Assert.True(weak.Commit, $"two 10-HP mobs die with it: {weak.Why} ttk {weak.TtkS} ttd {weak.TtdS}");
    }

    /// <summary>A certain area stun in the plan silences the pack on us for its time: the same strong pack that is a
    /// back-off without it is a commit when the stun outlasts the fight (Devastate on Goblin Camp's packs, NextA 16:14).</summary>
    [Fact]
    public void An_area_stun_in_the_plan_silences_the_pack_it_lands_on()
    {
        Burst.Plan Decide(bool stun)
        {
            using var t = new TestBot(new StunBurstData());
            t.Ev(InboundKind.SkillLearned, a: 1);
            if (stun) t.Ev(InboundKind.SkillLearned, a: 2);
            t.Tick(2);
            foreach (var h in new[] { 2000, 2001, 2002 })
            {
                t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
                t.Ev(InboundKind.EntityHp, h: h, a: h == 2000 ? 35 : 500, b: 500);
            }
            t.Tick();
            for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
            foreach (var h in new[] { 2001, 2002 })
                t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
            t.Tick();
            return Burst.Decide(t.Ctx, 2000, swings: false);
        }
        var without = Decide(false);
        var with = Decide(true);
        Assert.False(without.Commit, $"two 500-HP mobs on us: {without.Why} ttk {without.TtkS} ttd {without.TtdS}");
        Assert.False(double.IsPositiveInfinity(without.TtdS));
        // silenced for longer than the plan runs: what is on us never brings us down
        Assert.True(double.IsPositiveInfinity(with.TtdS), $"stunned for the whole fight: {with.Why} ttk {with.TtkS} ttd {with.TtdS}");
    }

    /// <summary>An area damage skill lands on the rest of the pack on us too: killed one at a time, L1Mage (lv 44) backed off
    /// lv-34-38 packs it clears with Magic Burst and found no grind it would fight (EldCem02 11:31).</summary>
    [Fact]
    public void An_area_damage_skill_hits_the_rest_of_the_pack_on_us()
    {
        Burst.Plan Decide(bool area)
        {
            var sk = BurstData.S1 with { Area = area ? 300 : 0, TargetNumber = area ? 10 : 1, DelayMs = 3000 };
            using var t = new TestBot(new BurstData(sk));
            t.Ev(InboundKind.SkillLearned, a: 1);
            t.Tick(2);
            // the skill's hit measured (40) on a mob far from this fight
            var me = t.Ctx.World.Self.Handle;
            t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Mob, b: 1, x: 9000, y: 9000);
            for (var k = 0; k < 6; k++)
            {
                t.Ev(InboundKind.SkillCastStart, h2: 3000, a: 1, b: 100 + k);
                t.Ev(InboundKind.SkillDamage, h: me, h2: 3000, a: 40, b: 1000, c: 100 + k);
            }
            t.Ev(InboundKind.EntityLeft, h: 3000);
            t.Tick();
            foreach (var h in new[] { 2000, 2001, 2002 })
            {
                t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
                t.Ev(InboundKind.EntityHp, h: h, a: 100, b: 100);
            }
            t.Tick();
            for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
            foreach (var h in new[] { 2001, 2002 })
                t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
            t.Ev(InboundKind.SelfHp, a: 1000000);   // (the pack's clearing time is what is judged, not who wins)
            t.Tick();
            return Burst.Decide(t.Ctx, 2000, swings: false);
        }
        var single = Decide(false);
        var area = Decide(true);
        // the same skill landing on all three clears the pack the SP pays for; one at a time it runs dry first
        Assert.True(area.AllDeadS < single.AllDeadS, $"area {area.AllDeadS} vs single {single.AllDeadS}");
    }

    /// <summary>The swing margin is the fight's: a measured 48.7 +- 27.4 a hit every 0.83 +- 1.55 s read per swing as 21
    /// every 2.4 s (~9 dps of the ~58 dealt), and L1Joker fled one fight in three (EldCem01 21:00-00:47). Over the ~30
    /// swings a 1500-HP mob takes, the kill must come near the mean rate's 26 s, not its 2.4 s-a-swing 170 s.</summary>
    [Fact]
    public void The_swing_margin_is_the_fights_not_each_swings()
    {
        using var t = Fight(mobHp: 1500, attackers: [2000]);
        t.Ev(InboundKind.SelfHp, a: 100000);   // (the fight's length is what is judged, not who wins it)
        t.Tick();
        var f = t.Ctx.World.Fight;
        var rnd = new Random(7);
        for (var i = 0; i < 400; i++)
        {
            f.Swing.Add(Math.Max(1, 48.7 + 27.4 * (rnd.NextDouble() * 2 - 1) * 1.73));
            f.SwingInterval.Add(rnd.NextDouble() < 0.85 ? 600 : 2200 + 3000 * rnd.NextDouble());
        }
        var mean = 1500 / (f.Swing.Mean / (f.SwingInterval.Mean / 1000.0));
        var p = Burst.Decide(t.Ctx, 2000, swings: true);
        Assert.True(f.SwingInterval.Sd > f.SwingInterval.Mean * 0.9, $"the interval sample is heavy-tailed: {f.SwingInterval.Mean} +- {f.SwingInterval.Sd}");
        Assert.True(p.TtkS < mean * 1.6, $"ttk {p.TtkS} s against {mean:0.0} s at the mean rate");
        // near the mean rate: the damage keeps its margin (sd / root n), the interval none (its mean holds the pauses), and the
        // first swing lands at once - N hits take N - 1 intervals
        Assert.True(p.TtkS > mean * 0.85, $"near the mean rate: ttk {p.TtkS} s against {mean:0.0} s");
    }

    /// <summary>The swing interval is taken at its mean: its spread is the pauses (casts, walks), which the mean already holds.
    /// L1Joker's 852 +- 1874 ms read as 1.16 s a swing against ~0.8 s on the wire; its plan said 'ttk 19.7 s' for a Hob it
    /// killed in 13 s (17:46:11). A 1851-HP mob at its 48.9 +- 23.8 a hit comes near the mean rate's time.</summary>
    [Fact]
    public void The_swing_interval_is_taken_at_its_mean()
    {
        using var t = Fight(mobHp: 1851, attackers: [2000]);
        t.Ev(InboundKind.SelfHp, a: 100000);
        t.Tick();
        var f = t.Ctx.World.Fight;
        var rnd = new Random(11);
        for (var i = 0; i < 400; i++)
        {
            f.Swing.Add(Math.Max(1, 48.9 + 23.8 * (rnd.NextDouble() * 2 - 1) * 1.73));
            f.SwingInterval.Add(rnd.NextDouble() < 0.9 ? 450 : 2500 + 6000 * rnd.NextDouble());
        }
        var mean = 1851 / (f.Swing.Mean / (f.SwingInterval.Mean / 1000.0));
        var p = Burst.Decide(t.Ctx, 2000, swings: true);
        Assert.True(f.SwingInterval.Sd > f.SwingInterval.Mean * 1.5, $"the interval sample is heavy-tailed: {f.SwingInterval.Mean} +- {f.SwingInterval.Sd}");
        Assert.True(p.TtkS < mean * 1.15, $"ttk {p.TtkS} s against {mean:0.0} s at the mean rate");
    }

    /// <summary>The pack's time to die is the FIRST time the damage reaches our HP: stones landing later take steps off the
    /// curve, and bisected over the whole span it read 'ttd 485.1 s' on a fight the simulation saw lost at 28 s (L1Joker,
    /// EldCem01 00:40:01). Three on us at 60 dps against 100 HP die in seconds whatever 200 big stones heal later.</summary>
    [Fact]
    public void The_pack_time_to_die_is_the_first_crossing()
    {
        using var t = Fight(mobHp: 500, attackers: [2000, 2001, 2002]);
        foreach (var h in new[] { 2001, 2002 })
            t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Ev(InboundKind.SelfHp, a: 100);
        t.Ev(InboundKind.StoneReserve, a: 0, b: 200);
        for (var i = 0; i < 4; i++) t.Ctx.World.Fight.StoneHeal.Add(5000);
        t.Ev(InboundKind.StoneUse, a: 0);   // an HP stone just used: the next lands a cooldown from now
        t.Tick();
        var gap = Fiesta.Bot.Agent.GameRules.SoulStoneCooldownMs / 1000.0;
        var p = Burst.Decide(t.Ctx, 2000, swings: false);
        Assert.False(p.Commit, $"{p.Why} ttk {p.TtkS} ttd {p.TtdS}");
        Assert.True(p.TtdS <= gap + 0.01, $"dead before the next stone lands ({gap} s): ttd {p.TtdS}");
    }

    /// <summary>A committed kill teaches the plan's pace: our real time from the first hit to the kill over the plan's
    /// prediction (solo committed wins ran 0.47-0.76 of the plans, and the bots backed off fights they win - 12:30-14:48).</summary>
    [Fact]
    public void A_committed_kill_teaches_the_plans_pace_and_the_pace_scales_the_plan()
    {
        double Ttk(double pace, int samples)
        {
            using var t = Fight(mobHp: 90, attackers: [2000]);
            for (var i = 0; i < samples; i++) t.Ctx.World.Fight.KillPaceSample(pace);
            return Burst.Decide(t.Ctx, 2000, swings: false).TtkS;
        }
        var plain = Ttk(1, 0);
        var paced = Ttk(0.5, CombatStats.KillPaceMin);
        Assert.True(paced < plain * 0.75, $"paced {paced} vs plain {plain}");

        using var b = Fight(mobHp: 90, attackers: [2000]);
        var p = Burst.Decide(b.Ctx, 2000, swings: false);
        Assert.True(p.Commit, p.Why);
        var me = b.Ctx.World.Self.Handle;
        b.Ev(InboundKind.Damage, h: me, h2: 2000, a: 250, b: 250);   // our first hit
        b.Tick();
        b.Clock.NowMs += 4000;
        b.Ev(InboundKind.Damage, h: me, h2: 2000, a: 250, b: 0);
        b.Ev(InboundKind.EntityDied, h: 2000, h2: me);
        b.Tick();
        Assert.Equal(1, b.Ctx.World.Fight.KillPace.N);
        Assert.True(b.Ctx.World.Fight.KillPace.Mean > 0, $"pace {b.Ctx.World.Fight.KillPace.Mean}");
    }

    /// <summary>A predicted joiner is checked against what it did: one that turns on us joined (the type's join rate learns
    /// it), and a type measured never to join counts nothing in the plan - every joiner counted in full read packs lost that
    /// were not, and the on-foot flee counted none (L1Cleric died under a GiantElvenTree and two ElvenTrees 'joining', EldFor01
    /// 17:34, 17:40).</summary>
    [Fact]
    public void A_predicted_joiner_is_checked_and_its_types_rate_weights_it()
    {
        using var t = Fight(mobHp: 500, attackers: [2000, 2001]);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);   // the target on us; 2001 not
        t.Tick();
        var plan = Burst.Decide(t.Ctx, 2000, swings: false);
        Assert.Contains("joins", new CombatModule(t.Ctx).BurstText(2000));
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);   // ... and it joined
        t.Tick(); t.Clock.NowMs += 300; t.Tick();
        var jr = t.Ctx.Fact(1, MobFact.JoinRate);
        Assert.Equal(1, jr.Samples);
        Assert.Equal(1.0, jr.Value, 3);

        double Ttd(double rate)
        {
            using var b = Fight(mobHp: 500, attackers: [2000, 2001]);
            b.Ev(InboundKind.Damage, h: 2000, h2: b.Ctx.World.Self.Handle, a: 20, b: (long)b.Ctx.World.Self.Hp - 20);
            b.Tick();
            for (var i = 0; i < Burst.JoinMinSamples; i++) b.Ctx.Knowledge.Sample(1, MobFact.JoinRate, rate);
            return Burst.Decide(b.Ctx, 2000, swings: false).TtdS;
        }
        var never = Ttd(0); var always = Ttd(1);
        Assert.True(never > always, $"a type that never joins counts nothing: ttd {always} -> {never}");
    }

    /// <summary>The damage the mobs we kill really deal us teaches the incoming pace, and the pace scales the plan's damage
    /// taken: on committed fights NextA and L1Joker lost ~0.55 of the HP the plan predicted, and L1Joker backed off three
    /// Q_SandRatmen 8 levels below it (EldPri02 16:30:16).</summary>
    [Fact]
    public void The_damage_mobs_really_deal_teaches_the_incoming_pace_and_it_scales_the_plan()
    {
        using var t = Fight(mobHp: 500, attackers: [2000]);
        t.Ctx.Learners.Add(new IncomingLearner());
        var me = t.Ctx.World.Self.Handle;
        var hp = (long)t.Ctx.World.Self.Hp;
        for (var i = 0; i < 4; i++)
        {
            hp -= 5;
            t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 5, b: hp);   // a weak hitter: 5 a hit where the model says 20
            t.Tick();
            t.Clock.NowMs += 1000;
        }
        t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 250, b: 250);
        t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 250, b: 0);
        t.Ev(InboundKind.EntityDied, h: 2000, h2: me);
        t.Tick();
        Assert.Equal(1, t.Ctx.World.Fight.IncomingPace.N);
        Assert.True(t.Ctx.World.Fight.IncomingPace.Mean < 0.9, $"pace {t.Ctx.World.Fight.IncomingPace.Mean}");

        using var a1 = Fight(mobHp: 500, attackers: [2000, 2001, 2002]);
        var plain = Burst.Decide(a1.Ctx, 2000, swings: false).TtdS;
        using var a2 = Fight(mobHp: 500, attackers: [2000, 2001, 2002]);
        for (var i = 0; i < CombatStats.KillPaceMin; i++) a2.Ctx.World.Fight.IncomingPaceSample(0.5);
        var paced = Burst.Decide(a2.Ctx, 2000, swings: false).TtdS;
        Assert.True(double.IsPositiveInfinity(paced) || paced > plain * 1.5, $"ttd {plain} -> {paced}");
    }

    /// <summary>A plan that backs off still records its predicted kill: a fight backed off and won anyway teaches the pace
    /// (L1Joker committed once in 19 decisions; a KingCall predicted at 7.2 s died in 3 s, EldPri02 14:55:22).</summary>
    [Fact]
    public void A_backed_off_fight_won_anyway_teaches_the_pace_too()
    {
        using var b = Fight(mobHp: 90, attackers: [2000]);
        var plan = Burst.Decide(b.Ctx, 2000, swings: false);
        Assert.False(double.IsPositiveInfinity(plan.TtkS), plan.Why);
        var me = b.Ctx.World.Self.Handle;
        b.Ev(InboundKind.Damage, h: me, h2: 2000, a: 250, b: 250);
        b.Tick();
        b.Clock.NowMs += 3000;
        b.Ev(InboundKind.Damage, h: me, h2: 2000, a: 250, b: 0);
        b.Ev(InboundKind.EntityDied, h: 2000, h2: me);
        b.Tick();
        Assert.Equal(1, b.Ctx.World.Fight.KillPace.N);
    }

    /// <summary>A packmate of the target that its run to our fight spot passes joins: judged at the target's own spot only,
    /// L1Joker got off for a KaraTempler whose partner the chase then ran past - it joined and L1Joker died (EldPri01
    /// 14:04:10-16).</summary>
    [Fact]
    public void A_packmate_the_targets_run_to_us_passes_joins()
    {
        using var t = Fight(mobHp: 500, attackers: []);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ctx.Knowledge.ObserveAtLeast(1, MobFact.DetectRadius, 150);
        // the target 600 u east, its packmate beside the line between it and us, 316 u from the target
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 600), y: (uint)py);
        t.Ev(InboundKind.EntityHp, h: 2000, a: 500, b: 500);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 300), y: (uint)(py + 100));
        t.Ev(InboundKind.EntityHp, h: 2001, a: 500, b: 500);
        t.Tick();
        var on = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: on, fightX: px, fightY: py);
        Assert.Contains("joins", on.ToString());
    }

    /// <summary>No commit when we die before the pack does: the damage reaching our HP before a later stone lands is death
    /// whatever that stone heals after (an invariant over stone timings, hit sizes and pack HP; asked after L1Cleric read
    /// 'COMMIT (we kill first): ttk 7.1 s vs ttd 8.8 s' on a Nox with four joining and fell to 2 %, Urg 12:28:45-53).</summary>
    [Fact]
    public void No_commit_when_we_die_before_the_pack_does()
    {
        // three mobs on us, 100 HP, a big stone landing at some moment of the fight: whenever the damage reaches our HP before
        // the pack is dead, no stone after it makes the fight ours
        var bad = new System.Text.StringBuilder();
        foreach (var mobHp in new[] { 20, 45, 70 })
        foreach (var hit in new[] { 20, 35, 50 })
        for (var stoneMs = 200; stoneMs <= 6000; stoneMs += 200)
        {
            using var t = Fight(mobHp: mobHp, attackers: [2000, 2001, 2002]);
            for (var i = 0; i < 12; i++) t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, hit);
            t.Ev(InboundKind.SelfHp, a: 100);
            t.Ev(InboundKind.StoneReserve, a: 0, b: 200);
            for (var i = 0; i < 4; i++) t.Ctx.World.Fight.StoneHeal.Add(5000);
            t.Ev(InboundKind.StoneUse, a: 0);   // an HP stone used: the next is ready a cooldown on
            t.Clock.NowMs += Fiesta.Bot.Agent.GameRules.SoulStoneCooldownMs - stoneMs;
            foreach (var h in new[] { 2000, 2001, 2002 })
            {
                t.Ev(InboundKind.EntityHp, h: h, a: mobHp, b: 500);
                t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: 100);
            }
            t.Ev(InboundKind.SelfHp, a: 100);
            t.Tick();
            var p = Burst.Decide(t.Ctx, 2000, swings: false);
            if (p.Commit && p.TtdS < p.AllDeadS) bad.Append($"[mob {mobHp} hit {hit} stone {stoneMs} ms: ttd {p.TtdS:0.00} all dead {p.AllDeadS:0.00}] ");
        }
        Assert.True(bad.Length == 0, "COMMIT while dead before the pack: " + bad);
    }

    /// <summary>A stone heals only what is missing: the ready one at full HP adds nothing on top of the bar (the bot uses it
    /// now under a pack that kills it within a cooldown, and the next one comes a cooldown later). Counted on top of a full
    /// bar, L1Sentinel3 read 'COMMIT ... ttd inf' under three Greenkys and a Lips, got off for it, and 1.7 s and one stone
    /// later read 'ttd 2.9 s' - dead in the flight (EldFor01 05:19:24-38). With room in the bar it still heals in full.</summary>
    [Fact]
    public void A_ready_stone_at_full_hp_adds_nothing_on_top_of_the_bar()
    {
        using var t = Fight(mobHp: 5000, attackers: [2000, 2001, 2002]);   // three on us, 20 a hit every 1 s each
        foreach (var h in new[] { 2000, 2001, 2002 })
            t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Ev(InboundKind.SelfMaxHpSp, a: 100);
        t.Ev(InboundKind.SelfHp, a: 100);
        t.Ev(InboundKind.StoneReserve, a: 0, b: 50);
        for (var i = 0; i < 4; i++) t.Ctx.World.Fight.StoneHeal.Add(70);   // a stone heals 70 (the cooldown: 7 s)
        t.Tick();
        var full = Burst.Decide(t.Ctx, 2000, swings: false);
        // 60 a second (they just struck: the next volleys at 1 s and 2 s) against 100 HP: the second ends it, the next stone
        // 7 s away (on top of the bar, 170 HP: the third, at 3 s)
        Assert.True(full.TtdS < 2.5, $"at full HP the ready stone heals nothing now: ttd {full.TtdS} s");
        t.Ev(InboundKind.SelfHp, a: 30);
        t.Tick();
        var low = Burst.Decide(t.Ctx, 2000, swings: false);
        // at 30 HP the bar has room for the whole stone: 30 + 70 = 100 holds through the first volley (without it: dead at 1 s)
        Assert.True(low.TtdS > 1.5, $"with room in the bar the stone heals in full: ttd {low.TtdS} s");
    }

    /// <summary>A fight must outlast one stun of the longest a stunner of the pack has held us: through it no heal cast, potion
    /// or damage of ours lands - the stones still do (operator 2026-12-03). One on us at 20 dps against a measured heal of 80
    /// every cooldown holds for good - with a 6 s stun the casts stop and it is lost (L1Cleric among LightingViVis, EldPri01
    /// 07:43).</summary>
    [Fact]
    public void A_stunner_in_the_pack_must_be_outlasted_through_one_stun()
    {
        using var t = Fight(mobHp: 50000, attackers: [2000]);
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Tick();
        // our skill 1 cast on ourselves, then HP up by 80: its heal measured
        var me = t.Ctx.World.Self.Handle;
        for (var i = 0; i < 4; i++)   // (recast at its cooldown: the cadence measured, as the brain heals in a fight)
        {
            var hp = (long)t.Ctx.World.Self.Hp;
            t.Ev(InboundKind.SkillCastStart, h2: me, a: 1, b: 100 + i);
            t.Tick();
            t.Clock.NowMs += 300;
            t.Ev(InboundKind.SelfHp, a: Math.Min(hp + 80, (long)t.Ctx.World.Self.MaxHp - 1));
            t.Tick();
            t.Clock.NowMs += 2_800;
            t.Ev(InboundKind.SelfHp, a: hp);
            t.Tick();
        }
        Assert.True(t.Ctx.World.Fight.Heal(1).N > 0, "the heal was measured");
        var free = Burst.Decide(t.Ctx, 2000, swings: false);
        // the type (mob 1) has stunned us for 6 s before
        var mobs = new Dictionary<int, long[]> { [1] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6000, 0, 0, 0, 0, 0, 0, 0, 0, 6000] };
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), mobs, DisabledV: Economy.DisabledModelV), t.Ctx.Now, 1_000_000_000_000);
        Assert.Equal(6000, t.Ctx.World.Economy.Mob(1).MaxDisableMs);
        var stunned = Burst.Decide(t.Ctx, 2000, swings: false);
        Assert.True(stunned.TtdS < free.TtdS, $"a 6 s stun with no heal cast ends it sooner: ttd {stunned.TtdS} s (free {free.TtdS} s)");
    }

    /// <summary>A heal skill of ours, measured by what it restored, heals through the fight as the stones do: L1Cleric fled
    /// a lone ZombieKnight of its level it was healing through with Heal [06] (EldCem01 04:04).</summary>
    [Fact]
    public void A_measured_heal_skill_heals_through_the_fight()
    {
        using var t = Fight(mobHp: 500, attackers: [2000]);
        foreach (var h in new[] { 2000 })
            t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Tick();
        var none = Burst.Decide(t.Ctx, 2000, swings: false).TtdS;
        // our skill 1 cast on ourselves, then HP up by 80: its heal measured
        var me = t.Ctx.World.Self.Handle;
        for (var i = 0; i < 4; i++)   // (recast at its cooldown: the cadence measured, as the brain heals in a fight)
        {
            var hp = (long)t.Ctx.World.Self.Hp;
            t.Ev(InboundKind.SkillCastStart, h2: me, a: 1, b: 100 + i);
            t.Tick();
            t.Clock.NowMs += 300;
            t.Ev(InboundKind.SelfHp, a: Math.Min(hp + 80, (long)t.Ctx.World.Self.MaxHp - 1));
            t.Tick();
            t.Clock.NowMs += 2_800;
            t.Ev(InboundKind.SelfHp, a: hp);
            t.Tick();
        }
        Assert.True(t.Ctx.World.Fight.Heal(1).N > 0, "the heal was measured");
        var with = Burst.Decide(t.Ctx, 2000, swings: false).TtdS;
        Assert.False(double.IsPositiveInfinity(none));
        Assert.True(with > none, $"the heal skill holds us longer: ttd {none} -> {with}");
    }

    /// <summary>The one-on-one judgement takes our heal skills as a rested fight starts - full SP, every heal ready - not the
    /// moment's: read mid-fight with the heal on cooldown, L1Sentinel3's quest-440 spot priced 1.00 deaths, 0.47 three
    /// minutes later (2026-12-04 02:59:52 / 03:02:46).</summary>
    [Fact]
    public void The_one_on_one_heals_are_a_rested_fights()
    {
        using var t = Fight(mobHp: 500, attackers: [2000]);
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Tick();
        var me = t.Ctx.World.Self.Handle;
        for (var i = 0; i < 3; i++)
        {
            var hp = (long)t.Ctx.World.Self.Hp;
            t.Ev(InboundKind.SkillCastStart, h2: me, a: 1, b: 100 + i);
            t.Tick();
            t.Clock.NowMs += 300;
            t.Ev(InboundKind.SelfHp, a: Math.Min(hp + 80, (long)t.Ctx.World.Self.MaxHp - 1));
            t.Tick();
            t.Clock.NowMs += 30_000;
            t.Ev(InboundKind.SelfHp, a: hp);
            t.Tick();
        }
        Assert.True(t.Ctx.World.Fight.Heal(1).N > 0, "the heal was measured");
        var rested = Burst.HealSkills(t.Ctx, rested: true);
        Assert.Single(rested);
        Assert.Equal(0, rested[0].Ready, 6);
        // the heal just cast: on cooldown now, ready at once when rested
        t.Ev(InboundKind.SkillCastStart, h2: me, a: 1, b: 200);
        t.Tick();
        var cooling = Burst.HealSkills(t.Ctx);
        Assert.True(cooling.Length == 0 || cooling[0].Ready > 0, "the moment's list sees the cooldown");
        Assert.Equal(0, Burst.HealSkills(t.Ctx, rested: true)[0].Ready, 6);
    }

    /// <summary>A heal counts at the cadence we really cast it, not every cooldown: the brain heals below its heal line, and
    /// L1Cleric cast Heal [11] (3 s cooldown) 10 s or more apart three times in four, committed at 38 % HP under ~500 dps on
    /// 'ttd inf' and died 6 s later with no heal cast (EldFor01 16:20:43-49).</summary>
    [Fact]
    public void A_heal_counts_at_the_cadence_we_cast_it()
    {
        using var t = Fight(mobHp: 500, attackers: [2000]);
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Tick();
        var me = t.Ctx.World.Self.Handle;
        for (var i = 0; i < 5; i++)
        {
            var hp = (long)t.Ctx.World.Self.Hp;
            t.Ev(InboundKind.SkillCastStart, h2: me, a: 1, b: 100 + i);
            t.Tick();
            t.Clock.NowMs += 300;
            t.Ev(InboundKind.SelfHp, a: Math.Min(hp + 80, (long)t.Ctx.World.Self.MaxHp - 1));
            t.Tick();
            t.Clock.NowMs += 11_700;
            t.Ev(InboundKind.SelfHp, a: hp);
            t.Tick();
        }
        Assert.InRange(t.Ctx.World.Fight.SelfCastGapS(1), 11.9, 12.5);   // (the ticks add their moments)
        var heals = Burst.HealSkills(t.Ctx, rested: true);
        Assert.Single(heals);
        Assert.True(heals[0].Cd >= 11.9, $"credited every {heals[0].Cd} s");
    }

    /// <summary>A heal skill is counted only once measured: its client-data amount at every cooldown out-healed packs on paper
    /// and L1Cleric died under four it read 'ttd inf' against (EldCem01 05:19).</summary>
    [Fact]
    public void A_heal_skill_counts_only_once_measured_and_as_far_as_our_sp_pays()
    {
        var row = new ActiveSkillRow(1, "Heal", "Heal", 1, 600, 0, 1, 0, 3000, 0, 0, 50, 0, true, 180, 0, 0, Burst.HealEffectType, 0, 0, 0, 0, 0,
            "", "-", "-", "-", "-") { SpecialIndexA = Burst.SpecialHealAmount, SpecialValueA = 200 };
        using var t = new TestBot(new BurstData(row));
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Ev(InboundKind.SelfSp, a: 100);   // two casts' worth
        t.Tick(2);
        Assert.Empty(Burst.HealSkills(t.Ctx));   // never measured: not counted (the data amount at every cooldown out-healed packs)
    }

    /// <summary>A bag of soul stones heals through a long pack fight, one a cooldown, as the one-on-one judgement counts
    /// it: only the ready stone counted, NextA backed off a GoblinMage with one WereBear joining at 'ttd 28.6 s' with 200+
    /// stones (EldGbl01 16:36:36).</summary>
    [Fact]
    public void Stones_in_the_bag_heal_through_a_pack_fight()
    {
        double Ttd(int stones)
        {
            using var t = Fight(mobHp: 35, attackers: [2000, 2001, 2002]);
            foreach (var h in new[] { 2001, 2002 })
            {
                t.Ev(InboundKind.EntityHp, h: h, a: 500, b: 500);
                t.Ev(InboundKind.Damage, h: h, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
            }
            t.Ev(InboundKind.StoneReserve, a: 0, b: stones);
            for (var i = 0; i < 4; i++) t.Ctx.World.Fight.StoneHeal.Add(60);
            t.Tick();
            return Burst.Decide(t.Ctx, 2000, swings: false).TtdS;
        }
        var none = Ttd(0);
        var many = Ttd(200);
        Assert.False(double.IsPositiveInfinity(none));
        Assert.True(many > none * 1.2, $"stones heal through the fight: ttd {none} -> {many}");
    }

    /// <summary>A mob whose sight does not cover the fight spot now joins when its current walk carries its sight over the
    /// spot within the leg and the fight's own length (our seconds per HP times the target's HP); standing, walking away, or
    /// arriving after the fight, it does not (NextA's GoblinCaptain pull, two WereBears and two GoblinMages walked in,
    /// EldGbl01 18:19:39; a standing Prock 'walking in' to Robo's minutes-long fight, EldCem02 18:48).</summary>
    [Fact]
    public void A_mob_whose_walk_brings_it_into_sight_within_the_fight_joins()
    {
        string Attackers(double beyond, double legTo)
        {
            using var t = new TestBot();
            t.Tick(2);
            // our kills of type 1: 100 s over 10 kills of 500 HP = 0.02 s per HP -> a 500-HP target takes ~10 s
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 100000, 0, 500, 0] }), 0, 0);
            var r = (1 + MobSight.SightAhead) * MobSight.Detect(t.Ctx, 1);   // its sight round it (facing unknown)
            t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Ev(InboundKind.EntityHp, h: 2000, a: 500, b: 500);
            var mx = 5050 + r + beyond;
            t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)mx, y: 5000);
            if (!double.IsNaN(legTo))
                t.Ev(InboundKind.EntityMoved, h: 2001, h2: 0, a: (long)mx, b: 5000, x: (uint)(mx + legTo), y: 5000, c: 30);
            t.Tick();
            var sb = new System.Text.StringBuilder();
            Burst.Decide(t.Ctx, 2000, swings: false, attackers: sb);
            return sb.ToString();
        }
        Assert.Contains("walks in", Attackers(150, -400));           // walking at us: in sight after ~5 s of a ~10 s fight
        Assert.DoesNotContain("walks in", Attackers(150, double.NaN)); // standing: not assumed to come
        Assert.DoesNotContain("walks in", Attackers(150, +400));       // walking off
        Assert.DoesNotContain("walks in", Attackers(150, -100));       // its walk ends before its sight reaches the spot
        Assert.DoesNotContain("walks in", Attackers(900, -1200));      // 30 s of walk: the fight is over by then
    }

    /// <summary>The fight lasts until everything on us is down, not the target alone: a walker that arrives after the target
    /// would die joins when another mob on us keeps the fight going (L1Archer got off for a SparkDog priced at its 1.9 s with
    /// a 4,299-HP ElfKnightSoul on it too; two more walked in during the 12 s and killed it, EldPriDn01 22:42:59-22:43:19).</summary>
    [Fact]
    public void A_walker_joins_while_the_rest_on_us_keeps_the_fight_going()
    {
        string Attackers(bool bigOnUs)
        {
            using var t = new TestBot();
            t.Tick(2);
            // our kills of type 1: 0.02 s per HP -> the 500-HP target takes ~10 s
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 100000, 0, 500, 0] }), 0, 0);
            var r = (1 + MobSight.SightAhead) * MobSight.Detect(t.Ctx, 1);
            t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Ev(InboundKind.EntityHp, h: 2000, a: 500, b: 500);
            if (bigOnUs)
            {
                // a 1,500-HP mob hitting us: 30 s more of fight
                t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: 1, x: 4950, y: 5000);
                t.Ev(InboundKind.EntityHp, h: 2002, a: 1500, b: 1500);
                t.Ev(InboundKind.Damage, h: 2002, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
            }
            // a walker whose sight reaches the spot after ~20 s of its walk at us: after the target, within the pack
            var mx = 5050 + r + 600;
            t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)mx, y: 5000);
            t.Ev(InboundKind.EntityMoved, h: 2001, h2: 0, a: (long)mx, b: 5000, x: (uint)(mx - 1200), y: 5000, c: 30);
            t.Tick();
            var sb = new System.Text.StringBuilder();
            Burst.Decide(t.Ctx, 2000, swings: false, attackers: sb);
            return sb.ToString();
        }
        Assert.DoesNotContain("walks in", Attackers(bigOnUs: false));   // the target alone is down by then
        Assert.Contains("walks in", Attackers(bigOnUs: true));          // the other on us is not
    }

    /// <summary>A mob that beats us one on one joins when its walk speed could bring its sight over the spot within the
    /// fight, whichever way its leg points now: a roamer comes back (L1Archer's WereBearFighter, EldGbl01 06:50:21-42). A
    /// mob that does not beat us keeps the walk-we-see rule.</summary>
    [Fact]
    public void A_roamer_that_beats_us_joins_from_walking_range_whichever_way_it_walks()
    {
        string Attackers(bool strong, double beyond)
        {
            using var t = new TestBot();
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 10);   // its level: it notices us
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            // our kills of type 1: 0.02 s per HP -> a 500-HP target takes ~10 s; the type walks 30 u/s (300 u in it)
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 100000, 0, 500, 0] }), 0, 0);
            for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
            for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", strong ? 600 : 5);
            var r = (1 + MobSight.SightAhead) * MobSight.Detect(t.Ctx, 1);
            t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Ev(InboundKind.EntityHp, h: 2000, a: 500, b: 500);
            var mx = 5050 + r + beyond;
            t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)mx, y: 5000);
            t.Ev(InboundKind.EntityMoved, h: 2001, h2: 0, a: (long)mx, b: 5000, x: (uint)(mx + 400), y: 5000, c: 30);   // walking off
            t.Tick();
            Assert.Equal(strong, Burst.OneOnOne(t.Ctx, 1).Stronger);
            var sb = new System.Text.StringBuilder();
            Burst.Decide(t.Ctx, 2000, swings: false, attackers: sb);
            return sb.ToString();
        }
        Assert.Contains("walks in", Attackers(strong: true, beyond: 150));         // 5 s of walk back in a ~10 s fight
        Assert.DoesNotContain("walks in", Attackers(strong: false, beyond: 150));  // a weaker one walking off stays off
        Assert.DoesNotContain("walks in", Attackers(strong: true, beyond: 900));   // 30 s of walk: the fight is over by then
    }

    /// <summary>Joiners are judged at the spot we fight from: a caster at its skill range is not seen by a mob standing
    /// beyond its target (L1Archer pulled nothing for 8 min with every target 'joined' by its neighbours, RouCos03 22:17-25).</summary>
    [Fact]
    public void A_mob_beyond_the_target_does_not_join_a_fight_from_range()
    {
        // mob 2: another kind (its packmates are judged where the target stands; other kinds where we fight from)
        using var t = new TestBot(new TwoKindsData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 600), y: (uint)py);   // the target
        // another kind beyond it: 400 u from the target (its sight, 420 u unmeasured, covers the target's spot) but 550 u
        // from where we stand to cast (the shortest damage skill's reach, 150 u from the target)
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 2, x: (uint)(px + 1000), y: (uint)py);
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: 2, x: (uint)(px + 150), y: (uint)py);   // beside us
        // the target's own kind beyond it, out of our fight spot's sight: a packmate - it comes to help the one we hit
        t.Ev(InboundKind.EntityAppeared, h: 2003, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 600), y: (uint)(py + 400));
        t.Tick();
        for (var k = 1; k <= 2; k++)
            for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(k, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(k, MobFact.AttackInterval, 1000); }
        var on = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: on);
        var text = on.ToString();
        Assert.True(System.Text.RegularExpressions.Regex.Matches(text, "Test Mob 2 joins").Count == 1, text);   // beside us only
        Assert.True(System.Text.RegularExpressions.Regex.Matches(text, "Test Mob joins").Count == 1, text);     // the packmate
    }

    private sealed class TwoKindsData : IClientData
    {
        private readonly BurstData _b = new();
        public MobInfoRow? Mob(int id) => id == 2 && _b.Mob(1) is { } m ? m with { Id = 2, InxName = "TestMob2", Name = "Test Mob 2" } : _b.Mob(id);
        public ActiveSkillRow? Skill(int id) => _b.Skill(id);
        public ItemInfoRow? Item(int id) => _b.Item(id);
        public MapInfoRow? Map(int id) => _b.Map(id);
        public MapInfoRow? Map(string mapName) => _b.Map(mapName);
        public QuestDef? Quest(int id) => _b.Quest(id);
        public string? Dialog(int id) => null;
        public int ClassFamily(int classId) => 1;
        public string ClassName(int classId) => "";
        public IReadOnlyCollection<QuestDef> Quests => [];
        public string Dir => "";
    }

    /// <summary>A mob hits from when it can reach the spot we fight from: a slow one 300 u off gives a caster its run-in
    /// to cast, a fast one hardly any (L1Mage refused every lone Kebing from 400 u as if it stood on it, RouVal01 23:13).</summary>
    [Fact]
    public void A_far_mob_hits_only_once_it_has_run_in()
    {
        Burst.Plan With(int runSpeed)
        {
            using var t = new TestBot(new SpeedData(runSpeed));
            t.Ev(InboundKind.SkillLearned, a: 1);
            t.Tick(2);
            var (px, py) = t.Ctx.World.Self.Pos;
            t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 300), y: (uint)py);
            t.Ev(InboundKind.EntityHp, h: 2000, a: 120, b: 500);
            t.Tick();
            for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
            t.Ev(InboundKind.SelfHp, a: 70);
            t.Tick();
            return Burst.Decide(t.Ctx, 2000, swings: false);
        }
        var fast = With(1000);
        var slow = With(10);
        Assert.False(fast.Commit, $"on us at once: {fast.Why} ttk {fast.TtkS} ttd {fast.TtdS}");
        Assert.True(slow.Commit, $"it takes seconds to come: {slow.Why} ttk {slow.TtkS} ttd {slow.TtdS}");
    }

    /// <summary>A spot is held by what a roamer that beats us alone can walk into sight of while we fight there, not by
    /// its facing sight alone: quest 95's spot 900 u from a roaming WereBearFighter was free, L1Archer walked there and the
    /// bear walked in (EldGbl01 07:35:00-22). A weaker roamer holds only its sight.</summary>
    [Fact]
    public void A_roamer_that_beats_us_holds_the_spots_it_can_walk_to_during_a_kill()
    {
        bool Held(bool strong)
        {
            using var t = new TestBot(new TwoTypeData());
            t.Ev(InboundKind.SkillLearned, a: 1);
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 10);
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            // our kills of type 1 (500 HP): 0.04 s per HP -> 20 s on a spot per kill; type 2 walks 30 u/s (600 u in it)
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 200000, 0, 500, 0] }), 0, 0);
            for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(2, MobFact.AttackInterval, 1000);
            for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(2, "Knight", strong ? 600 : 5);
            var (px, py) = t.Ctx.World.Self.Pos;
            t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 2, x: (uint)(px + 1500), y: (uint)py);
            t.Tick();
            Assert.Equal(strong, Burst.OneOnOne(t.Ctx, 2).Stronger);
            // a spot 900 u from it: outside its sight (well under 900 u), inside sight + 600 u of walk
            return new ThreatModule(t.Ctx).SpotHeld(px + 600, py, 1, false);
        }
        Assert.True(Held(strong: true));
        Assert.False(Held(strong: false));
    }

    /// <summary>A pull judged from its pull point: a mob of another type beside the target joins a fight fought where we
    /// stand next to them, not one fought from a spot clear of its sight (L1Joker's SubFoxes, 'Fox joins, MasicStaff joins',
    /// none pulled though the edge of their sight lay clear, EldCem01 10:11-10:12).</summary>
    [Fact]
    public void A_pull_is_judged_from_the_spot_it_is_fought_at()
    {
        using var t = new TestBot(new TwoTypeData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        for (var i = 0; i < 4; i++)
            foreach (var id in new[] { 1, 2 }) { t.Ctx.Knowledge.Sample(id, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(id, MobFact.AttackInterval, 1000); }
        // the target 400 u ahead, a type-2 mob 150 u beside it (its sight covers the target's spot and the near side)
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 400), y: (uint)py);
        t.Ev(InboundKind.EntityHp, h: 2000, a: 500, b: 500);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 2, x: (uint)(px + 400), y: (uint)(py + 150));
        t.Tick();
        var here = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: here, atContact: true);
        var r = (1 + MobSight.SightAhead) * MobSight.Detect(t.Ctx, 2);
        var edge = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: edge, fightX: px + 400, fightY: py - r - 200);
        Assert.Contains("joins", here.ToString());
        Assert.DoesNotContain("joins", edge.ToString());
    }

    /// <summary>Two mob types: 1 (the test mob) and 2 (the same row as a second type).</summary>
    private sealed class TwoTypeData : IClientData
    {
        private readonly BurstData _b = new();
        public MobInfoRow? Mob(int id) => id == 2 && _b.Mob(1) is { } m ? m with { Id = 2, InxName = "TestRoamer" } : _b.Mob(id);
        public ActiveSkillRow? Skill(int id) => _b.Skill(id);
        public ItemInfoRow? Item(int id) => _b.Item(id);
        public MapInfoRow? Map(int id) => _b.Map(id);
        public MapInfoRow? Map(string mapName) => _b.Map(mapName);
        public QuestDef? Quest(int id) => _b.Quest(id);
        public string? Dialog(int id) => null;
        public int ClassFamily(int classId) => 1;
        public string ClassName(int classId) => "";
        public IReadOnlyCollection<QuestDef> Quests => [];
        public string Dir => "";
    }

    private sealed class SpeedData(int runSpeed) : IClientData
    {
        private readonly BurstData _b = new();
        public MobInfoRow? Mob(int id) => _b.Mob(id) is { } m ? m with { RunSpeed = runSpeed } : null;
        public ActiveSkillRow? Skill(int id) => _b.Skill(id);
        public ItemInfoRow? Item(int id) => _b.Item(id);
        public MapInfoRow? Map(int id) => _b.Map(id);
        public MapInfoRow? Map(string mapName) => _b.Map(mapName);
        public QuestDef? Quest(int id) => _b.Quest(id);
        public string? Dialog(int id) => null;
        public int ClassFamily(int classId) => 1;
        public string ClassName(int classId) => "";
        public IReadOnlyCollection<QuestDef> Quests => [];
        public string Dir => "";
    }

    /// <summary>The flee's question is the fight on us, not the pull's prediction: no joiner counted (a predicted Kebing made
    /// L1Archer flee at 100 % HP from a LittleLizardMan at 24 % that was on it, RouCos03 22:36:40).</summary>
    [Fact]
    public void The_fight_on_us_counts_no_predicted_joiner()
    {
        using var t = new TestBot(new BurstData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 100), y: (uint)py);
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 150), y: (uint)(py + 50));
        t.Tick();
        for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
        var pull = new System.Text.StringBuilder(); var onUs = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: pull);
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: onUs, joiners: false);
        Assert.Contains("joins", pull.ToString());
        Assert.DoesNotContain("joins", onUs.ToString());
    }

    /// <summary>A mob that ran at us once is not on us forever: its target lapses as the world's aggro does (a JokeKebing
    /// read 'on us' for 7 min without a hit and blocked every pull, RouCos03 22:18-22:25).</summary>
    [Fact]
    public void A_target_mark_with_no_hits_lapses()
    {
        using var t = Fight(mobHp: 35, attackers: [2000]);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2005, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 2000), y: (uint)py);
        t.Ev(InboundKind.EntityMoved, h: 2005, h2: 1, a: (uint)(px + 2000), b: (uint)py, x: (uint)(px + 4), y: (uint)py, c: 138);
        t.Tick();
        var fresh = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: fresh);
        Assert.True(System.Text.RegularExpressions.Regex.Matches(fresh.ToString(), "on us").Count == 2, fresh.ToString());   // the target and the runner
        // it never hits, and 30 s later it stands far off (out of the fight spot's sight): no attacker any more
        t.Clock.NowMs += 30000;
        t.Ev(InboundKind.EntityMoved, h: 2005, h2: 0, a: (uint)(px + 2400), b: (uint)py, x: (uint)(px + 2400), y: (uint)py, c: 40);
        t.Tick();
        var later = new System.Text.StringBuilder();
        Burst.Decide(t.Ctx, 2000, swings: false, attackers: later);
        Assert.True(System.Text.RegularExpressions.Regex.Matches(later.ToString(), "on us|joins").Count == 1, later.ToString());   // the target only
    }

    [Fact]
    public void Damage_reaches_hp_at_the_root_of_mean_plus_spread()
    {
        Assert.Equal(10, Burst.DamageReaches(100, 10, 0), 6);              // no spread: hp / dps
        var t = Burst.DamageReaches(100, 10, 10);                          // 10 t + 10 sqrt t = 100
        Assert.Equal(100, 10 * t + 10 * Math.Sqrt(t), 6);
        Assert.True(double.IsPositiveInfinity(Burst.DamageReaches(100, 0, 0)));
    }

    [Fact]
    public void A_mounted_bot_walks_in_at_its_foot_speed()
    {
        using var t = Fight(mobHp: 35, attackers: []);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5700, y: 5000);   // 600+ u off
        t.Ev(InboundKind.EntityHp, h: 2000, a: 35, b: 500);
        t.Tick();
        var foot = Burst.Decide(t.Ctx, 2000, swings: false).TtkS;
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.MountSpeed, h: 9000, a: 38, b: 355);
        t.Tick();
        Assert.True(t.Ctx.World.Self.RunSpeed > 300);
        var mounted = Burst.Decide(t.Ctx, 2000, swings: false).TtkS;
        Assert.True(foot > 2, $"on foot {foot}");
        Assert.Equal(foot, mounted, 1);
    }

    [Fact]
    public void A_spell_already_cast_at_us_is_a_hit_on_its_way()
    {
        using var t = Fight(mobHp: 5000, attackers: [2000]);
        var slot = t.Ctx.World.Entities.SlotOf(2000);
        var before = Burst.TimeToDie(t.Ctx, slot).Ttd;
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.OtherSkillStart, h: 2000, a: 9, h2: me, b: 1);
        t.Tick();
        var inAir = Burst.TimeToDie(t.Ctx, slot).Ttd;
        Assert.True(inAir < before, $"in the air {inAir} vs before {before}");
        // it lands: the HP drop is the hit, no longer a lump on top
        var hp = (long)t.Ctx.World.Self.Hp;
        t.Ev(InboundKind.SkillDamage, h: 2000, h2: me, a: 20, b: hp - 20, c: 1);
        t.Tick();
        var landed = Burst.TimeToDie(t.Ctx, slot).Ttd;
        Assert.Equal(inAir, landed, 1);
        // a cast older than one attack interval that never landed was broken off
        t.Ev(InboundKind.OtherSkillStart, h: 2000, a: 9, h2: me, b: 2);
        t.Tick(30);
        Assert.Equal(landed, Burst.TimeToDie(t.Ctx, slot).Ttd, 6);
    }

    [Fact]
    public void A_rare_big_hit_does_not_price_every_hit()
    {
        // NextA vs MasicStaff (13:19): mean 300, highest 700, a hit every 2.3 s against ~1000 HP read 'ttd 1.7 s' with
        // the highest on every hit; it took 12 s to kill it
        using var t = Fight(mobHp: 5000, attackers: [2000]);
        // the fixture's mob type hits 20 (x4); a spread around it now, and one crit far above
        foreach (var v in new double[] { 10, 30, 10, 30, 20, 20, 10, 30, 70 }) t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, v);
        var e = t.Ctx.Knowledge.Mob(1, MobFact.HitAvg);
        var hp = t.Ctx.World.Self.Hp;
        Assert.True(hp > 0 && e.Sd > 0 && e.High >= 70);
        var (ttd, _) = Burst.TimeToDie(t.Ctx, t.Ctx.World.Entities.SlotOf(2000));
        Assert.True(ttd > hp / (e.Value + e.Sd), $"ttd {ttd}: better than every hit at mean + sd ({hp / (e.Value + e.Sd)})");
        Assert.True(ttd > 2 * hp / e.High, $"ttd {ttd}: far from every hit at the highest ({hp / e.High})");
        Assert.True(ttd < hp / e.Value, $"ttd {ttd}: still short of the mean ({hp / e.Value})");
    }

    [Fact]
    public void Measured_damage_replaces_the_data_prior_and_its_spread_makes_the_plan_pessimistic()
    {
        using var t = Fight(mobHp: 35, attackers: [2000]);
        // our Test Hit measured at 8 / 12 (mean 10, sd ~2.8): the plan counts ~7 a hit, so 35 HP needs more casts
        t.Ev(InboundKind.SkillCastStart, a: 0, b: 7); t.Ev(InboundKind.SkillDamage, h: t.Ctx.World.Self.Handle, h2: 2000, a: 8, b: 27, c: 7);
        t.Ev(InboundKind.SkillCastStart, a: 0, b: 8); t.Ev(InboundKind.SkillDamage, h: t.Ctx.World.Self.Handle, h2: 2000, a: 12, b: 15, c: 8);
        t.Ev(InboundKind.EntityHp, h: 2000, a: 35, b: 500);
        t.Tick();
        var (mean, sd, n) = t.Ctx.World.Fight.Skill(0);
        Assert.Equal((10.0, 2), (mean, n));
        Assert.True(sd > 2);
        var p = Burst.Decide(t.Ctx, 2000, swings: false);
        Assert.True(p.Steps > 2);
    }

    /// <summary>A skill's margin is the fight's (sd / root of the hits a kill takes), as the swings': a whole sd off every cast
    /// made the plan's ttk 1.4-2.2x the fights won by every bot (first commit to the kill, 16:00-18:09). 245 +- 100 a cast
    /// against 1851 HP: the plan's casts drop by the margin's share (20 -> 13 here), not a whole sd off each.</summary>
    [Fact]
    public void A_skills_margin_is_the_fights_not_each_casts()
    {
        using var t = Fight(mobHp: 1851, attackers: [2000]);
        t.Ev(InboundKind.SelfHp, a: 100000);   // (the kill's length is judged, not who wins)
        t.Ev(InboundKind.SelfMaxHpSp, a: 100000, b: 100000);
        t.Ev(InboundKind.SelfSp, a: 100000);   // (nor our SP)
        for (var i = 0; i < 10; i++)
        {
            t.Ev(InboundKind.SkillCastStart, a: 1, b: 100 + i);
            t.Ev(InboundKind.SkillDamage, h: t.Ctx.World.Self.Handle, h2: 2000, a: i % 2 == 0 ? 145 : 345, b: 1851, c: 100 + i);
        }
        t.Ev(InboundKind.EntityHp, h: 2000, a: 1851, b: 1851);
        t.Tick();
        var (mean, sd, n) = t.Ctx.World.Fight.Skill(1);
        Assert.Equal((245.0, 10), (mean, n));
        var p = Burst.Decide(t.Ctx, 2000, swings: false);
        // (a whole sd off each cast planned 20 casts here; the fight's margin plans 13)
        Assert.True(p.Steps <= 15, $"{p.Steps} casts for 1851 HP at {mean:0} +- {sd:0} a cast");
    }

    /// <summary>A pack fight longer than the simulation's step cap is finished at the rate we dealt damage so far: cut off at
    /// the cap with the pack alive it read 'BACK OFF (the rest of the pack kills us): ttk 2.7 s vs ttd 103.6 s' and NextA
    /// fled a SeniorTorturer and three at 100 % HP (EldPri01 14:56:26). A pack that outlasts us still backs off.</summary>
    [Theory]
    [InlineData(1500, true)]
    [InlineData(6000, false)]
    public void A_pack_fight_past_the_step_cap_is_finished_at_our_rate(int packHp, bool commit)
    {
        using var t = new TestBot(new BurstData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Tick(2);
        foreach (var a in new[] { 2000, 2001 })
        {
            t.Ev(InboundKind.EntityAppeared, h: a, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Ev(InboundKind.EntityHp, h: a, a: a == 2000 ? 200 : packHp, b: 500);
        }
        t.Tick();
        for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 1); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
        // our swings measured on a mob far off (out of the fight): 5 a hit every 0.1 s - many actions a second
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2009, a: (long)EntityKind.Mob, b: 1, x: 9000, y: 9000); t.Tick();
        for (var i = 0; i < 8; i++) { t.Ev(InboundKind.Damage, h: me, h2: 2009, a: 5, b: 100000 - 5 * i); t.Clock.NowMs += 100; t.Tick(); }
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 1, b: (long)t.Ctx.World.Self.Hp - 1); t.Tick();
        var p = Burst.Decide(t.Ctx, 2000, swings: true);
        Assert.Equal(Burst.MaxSteps, p.Steps);
        Assert.True(p.Commit == commit, $"pack {packHp}: commit {p.Commit}, ttk {p.TtkS:0.0} ttd {p.TtdS:0.0}, {p.Why}");
    }

    /// <summary>A mob's attack interval is the time between its hits on us of any kind: a caster whose hits are spells, one
    /// every 4 s, learns 4 s - sampled from swing to swing alone, MasicStaff's spells (1,403 of its readings) were paired with
    /// 89 swing pairs at 2.49 s and read 84 dps on L1Joker, which fled it at 100 % HP (EldCem01 13:00:48).</summary>
    [Fact]
    public void A_casters_attack_interval_counts_its_spell_hits()
    {
        using var t = Fight(mobHp: 5000, attackers: [2000]);
        t.Ctx.World.Knowledge = (Fiesta.Bot.Services.IKnowledgeStore)t.Ctx.Knowledge;   // (the host wires it; the test bot does not)
        var me = t.Ctx.World.Self.Handle;
        var id = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(2000));
        var before = t.Ctx.Knowledge.Mob(id, MobFact.AttackInterval).Samples;
        for (var i = 0; i < 4; i++)
        {
            var hp = (long)t.Ctx.World.Self.Hp;
            t.Ev(InboundKind.SkillDamage, h: 2000, h2: me, a: 20, b: hp - 20, c: 1);
            t.Tick();
            t.Clock.NowMs += 4000;
        }
        var iv = t.Ctx.Knowledge.Mob(id, MobFact.AttackInterval);
        Assert.Equal(before + 3, iv.Samples);
        Assert.True(iv.Value > 2000, $"the learned interval {iv.Value:0} ms after spell hits 4 s apart");
    }
}

/// <summary>Test data with two given skills (ids 0 and 1) over the plain test data.</summary>
public sealed class GroupData(ActiveSkillRow a, ActiveSkillRow b) : IClientData
{
    private readonly TestData _t = new();
    public MobInfoRow? Mob(int id) => _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => id == 0 ? a : id == 1 ? b : null;
    public ItemInfoRow? Item(int id) => _t.Item(id);
    public MapInfoRow? Map(int id) => _t.Map(id);
    public MapInfoRow? Map(string mapName) => _t.Map(mapName);
    public QuestDef? Quest(int id) => _t.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>Client data with a gather object (mob 9: a tree, MobInfo Type 9) beside the test mob.</summary>
public sealed class GatherData : IClientData
{
    private readonly TestData _t = new();
    public static readonly MobInfoRow Tree = new(9, "WOOD1", "Wood", 10, 500, 0, 0, false, 1000, 0, 0, 9, false);
    public MobInfoRow? Mob(int id) => id == 9 ? Tree : _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => _t.Skill(id);
    public ItemInfoRow? Item(int id) => _t.Item(id);
    public MapInfoRow? Map(int id) => _t.Map(id);
    public MapInfoRow? Map(string mapName) => _t.Map(mapName);
    public QuestDef? Quest(int id) => _t.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>A gather object sees nothing: no aggro shape, never noticing us (a 'WOOD1 can see this spot' moved NextA's tent
/// 7 times in 10 min, EldCem01 21:44-21:54).</summary>
public class GatherSightTests
{
    [Fact]
    public void A_tree_has_no_sight()
    {
        using var t = new TestBot(new GatherData());
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 3100, a: (long)EntityKind.Mob, b: 9, x: (uint)(px + 60), y: (uint)py);
        t.Ev(InboundKind.EntityAppeared, h: 3101, a: (long)EntityKind.Mob, b: 1, x: (uint)(px - 60), y: (uint)py);
        t.Tick();
        var threat = new ThreatModule(t.Ctx);
        var ents = new EntsModule(t.Ctx);
        Assert.False(threat.InAggroShape(3100, px, py));   // the tree beside us
        Assert.True(threat.InAggroShape(3101, px, py));    // a mob as close sees us
        Assert.True(ents.IsGather(3100));
        Assert.False(ents.IsGather(3101));
        Assert.False(MobSight.Notices(t.Ctx, t.Ctx.World.Entities.SlotOf(3100)));
    }
}

/// <summary>A spot inside the sight of a pack the burst backs off from is held: the hunt's walk does not go there.</summary>
public class SpotHeldTests
{
    [Fact]
    public void A_spot_in_the_sight_of_a_pack_we_back_off_from_is_held()
    {
        var t = new TestBot(new BurstData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Tick(2);
        // four of a measured type (20 a hit every 1 s), 1500 u off, standing together
        foreach (var (h, x) in new[] { (2000, 6500u), (2001, 6540u), (2002, 6500u), (2003, 6560u) })
        {
            t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: x, y: h == 2002 ? 5040u : 5000u);
            t.Ev(InboundKind.EntityHp, h: h, a: 500, b: 500);
        }
        t.Tick();
        for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 20); t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); }
        t.Ev(InboundKind.SelfHp, a: 60);
        t.Tick();
        Assert.False(Burst.Decide(t.Ctx, 2000, swings: false).Commit);
        var threat = new ThreatModule(t.Ctx);
        Assert.True(threat.SpotHeld(6520, 5010, -1, false));
        Assert.True(threat.SpotHeldBy(6520, 5010, -1, false) >= 2000);
        Assert.False(threat.SpotHeld(6520, 5010, 1, false));     // the type we came for does not hold its own spot
        Assert.False(threat.SpotHeld(9000, 9000, -1, false));    // out of every sight
        t.Dispose();
    }
}

/// <summary>A skill that carries its caster (special index 25: Blink, Light Jump, Advent) says how far; the stun for a fight
/// going badly never takes one - Advent dashed L1Sentinel 279 u through a lv-63 Q_QueenSpider into two more (05:42:45).</summary>
public class MovesUsTests
{
    private sealed class DashData : IClientData
    {
        private readonly BurstData _b = new();
        public MobInfoRow? Mob(int id) => _b.Mob(id);
        public ActiveSkillRow? Skill(int id) => id == 1 ? BurstData.S1 with { SpecialIndexA = 25, SpecialValueA = 300 } : _b.Skill(id);
        public ItemInfoRow? Item(int id) => _b.Item(id);
        public MapInfoRow? Map(int id) => _b.Map(id);
        public MapInfoRow? Map(string mapName) => _b.Map(mapName);
        public QuestDef? Quest(int id) => _b.Quest(id);
        public string? Dialog(int id) => null;
        public int ClassFamily(int classId) => 1;
        public string ClassName(int classId) => "";
        public IReadOnlyCollection<QuestDef> Quests => [];
        public string Dir => "";
    }

    [Fact]
    public void A_skill_with_special_index_25_carries_its_caster_that_far()
    {
        using var dash = new TestBot(new DashData());
        Assert.Equal(300, new SkillsModule(dash.Ctx).MovesUs(1));
        using var plain = new TestBot(new BurstData());
        Assert.Equal(0, new SkillsModule(plain.Ctx).MovesUs(1));
    }
    /// <summary>'Above us' is measured one-on-one strength (operator 2026-12-01): our seconds per HP point over our kills
    /// times its HP against its measured hit per attack interval on our full HP. A low-level type that hits hard enough
    /// beats us (Robo, lv 39, ~123 dps, killed NextA lv 42 twice at EldCem02).</summary>
    [Fact]
    public void A_mob_type_beats_us_one_on_one_by_measured_strength_not_level()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 42);                      // the test mob is level 10: far below us
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        // our kills: 10 of type 1 (500 HP) in 50 s = 0.01 s per HP point -> 5 s to kill one
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
        for (var i = 0; i < 6; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 20);   // 20 a second: 50 s to kill us
        t.Tick();
        var weak = Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1);
        Assert.False(weak.Stronger);
        Assert.Equal(5, weak.TtkS, 1);
        for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 600);  // now it hits for hundreds
        t.Tick();
        var strong = Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1);
        Assert.True(strong.Stronger, $"ttk {strong.TtkS:0.0} s vs ttd {strong.TtdS:0.0} s");
        Assert.True(strong.TtdS < strong.TtkS);
    }

    /// <summary>A type we kite does not beat us one on one (operator 2026-12-04: an archer kites forever, or dies once to a
    /// faster type and never kites it again): with a moving area damage skill learned, the strong type reads 'not stronger' -
    /// until it catches us on a kite (MarkNoKite), and never when it hits from beyond its swing (a learned spell reach).</summary>
    [Fact]
    public void A_type_we_kite_does_not_beat_us_until_it_catches_a_kite()
    {
        var mist = BurstData.S1 with { IsMovingSkill = true, Area = 400, TargetNumber = 15 };
        using var t = new TestBot(new BurstData(mist));
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 42);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
        for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 600);   // it hits for hundreds: stronger
        t.Tick();
        Assert.True(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger, "no kite skill yet: it beats us");
        t.Ev(InboundKind.SkillLearned, a: 1, b: 0);
        t.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger, "kited, it never reaches us");
        t.Ctx.World.Fight.MarkNoKite(1);
        t.Tick();
        Assert.True(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger, "it caught us on a kite");
        // a fresh bot: the kite skill, and the type hits from beyond its swing
        using var t2 = new TestBot(new BurstData(mist));
        t2.Tick(2);
        t2.Ctx.World.Self.Seed("Knight", 1, 1, 42);
        t2.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        t2.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t2.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
        for (var i = 0; i < 40; i++) t2.Ctx.Knowledge.SampleHitOn(1, "Knight", 600);
        t2.Ev(InboundKind.SkillLearned, a: 1, b: 0);
        t2.Ctx.Knowledge.ObserveAtLeast(1, MobFact.SpellReach, 500);
        t2.Tick();
        Assert.True(Fiesta.Bot.Api.Burst.OneOnOne(t2.Ctx, 1).Stronger, "a caster reaches a kite");
        // ... and a type whose hit has rooted us: a hold stops the kite among the train
        using var t3 = new TestBot(new BurstData(mist));
        t3.Tick(2);
        t3.Ev(InboundKind.SkillLearned, a: 1, b: 0);
        t3.Tick();
        Assert.True(Fiesta.Bot.Api.Burst.Kites(t3.Ctx, 1));
        // (the saved record's 16th field is Roots: one hold)
        t3.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [1, 10000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1] }), 0, 0);
        Assert.False(Fiesta.Bot.Api.Burst.Kites(t3.Ctx, 1), "it rooted us");
        // ... and one whose hit has slowed us (the saved record's 26th field: Slows)
        using var t4 = new TestBot(new BurstData(mist));
        t4.Tick(2);
        t4.Ev(InboundKind.SkillLearned, a: 1, b: 0);
        t4.Tick();
        t4.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [1, 10000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1] }), 0, 0);
        Assert.False(Fiesta.Bot.Api.Burst.Kites(t4.Ctx, 1), "it slowed us");
        // ... and a moving area skill with a cast time is no kite skill: it stops us at its start (Multi-Shot, 1,450 ms -
        // operator 2026-12-04); Nature's Mist (no cast time) is
        var multi = BurstData.S1 with { IsMovingSkill = true, Area = 400, TargetNumber = 15, CastTimeMs = 1450 };
        using var t5 = new TestBot(new BurstData(multi));
        t5.Tick(2);
        t5.Ev(InboundKind.SkillLearned, a: 1, b: 0);
        t5.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.HasKiteSkill(t5.Ctx), "a cast time stops the kite");
        Assert.False(new Fiesta.Bot.Api.SkillsModule(t5.Ctx).OnTheRun(1));
        Assert.True(new Fiesta.Bot.Api.SkillsModule(t3.Ctx).OnTheRun(1));
    }

    /// <summary>A type never met takes its level band's measured dps: PriDn01's D_KingCalls (8,285 HP) read 'not stronger'
    /// until met and priced NextA's quest spot at 0.00 deaths (20:35-21:07). Type 2 (unmet) is priced by type 1's dps.</summary>
    [Fact]
    public void A_type_never_met_is_judged_by_its_level_bands_dps()
    {
        using var t = new TestBot(new TwoMobData());
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 12);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) { t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000); t.Ctx.Knowledge.Sample(1, MobFact.HitAvg, 600); }
        for (var i = 0; i < 8; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 600);   // type 1: 600 a second, measured
        t.Tick();
        var r = Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 2);                            // type 2: never met
        Assert.True(r.Stronger, $"judged by the band: ttk {r.TtkS:0.0} s vs ttd {r.TtdS:0.0} s");
    }

    /// <summary>A type one of whose hits took our whole max HP beats us, whatever its mean: a WereBearFighter (mean 477) read
    /// '115 dps, ttd 6 s' while one hit of 852 killed L1Cleric at 100 % twice (EldGbl01 17:32:59, 17:41:34).</summary>
    [Fact]
    public void A_type_whose_hit_took_our_whole_max_hp_beats_us()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 42);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 4000);
        for (var i = 0; i < 6; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 100);   // 25 a second: beatable by its mean
        t.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger);
        t.Ctx.Knowledge.SampleHitOn(1, "Knight", 1000);                                // one hit took all of our 1,000 HP
        t.Tick();
        var r = Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1);
        Assert.True(r.Stronger, $"ttk {r.TtkS:0.0} s vs ttd {r.TtdS:0.0} s");
        Assert.True(r.TtdS <= 4.0);
    }

    /// <summary>A type whose hits are measured and its interval not (it never swung twice before we died or fled) takes the
    /// band's measured interval: unknown, it read 'not stronger' and NextA took the Giant Goblin King's own quest (17:52).</summary>
    [Fact]
    public void A_type_with_hits_and_no_interval_takes_the_bands_interval()
    {
        using var t = new TestBot(new TwoMobData());
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 12);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        // our kills of type 1: 0.01 s per HP point -> 5 s to kill a 500-HP mob
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);   // type 1: its interval
        for (var i = 0; i < 8; i++) t.Ctx.Knowledge.SampleHitOn(2, "Knight", 600);             // type 2: hits only
        t.Tick();
        var r = Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 2);
        Assert.True(r.Stronger, $"600 a hit at the band's 1 s: ttk {r.TtkS:0.0} s vs ttd {r.TtdS:0.0} s");
    }

    /// <summary>What we measured against the type itself comes first: never killed and it has killed us = it beats us,
    /// whatever the estimate from our average kill speed says (Robo: 216 s over 6 tries, 3 deaths, no kill).</summary>
    [Fact]
    public void A_type_we_never_beat_and_died_to_beats_us()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 42);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        // fast kills of other types would read it as beatable; its own record at our level 42: no kill, 3 deaths
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [2] = [100, 100000, 0, 500, 0],
            [1] = [0, 216000, 26, 0, 3, 0, 0, 3, 42, 0, 0, 0, 3],
        }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
        for (var i = 0; i < 6; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 20);
        t.Tick();
        Assert.True(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger);
        // one death at our level is not enough (a pack, a route), nor a record without levels
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [1] = [0, 216000, 26, 0, 3, 0, 0, 3, 42, 0, 0, 0, 1],
        }), 0, 0);
        t.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger);
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [1] = [0, 216000, 26, 0, 3, 0, 0, 3],
        }), 0, 0);
        t.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger);
        // with levels on the record: died to it at level 41, no kill there - at 42 the next try decides (a level-up asks
        // again), and its weak measured hits read beatable
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [1] = [0, 216000, 26, 0, 3, 0, 0, 3, 41, 0, 0, 0, 3],
        }), 0, 0);
        t.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger);
    }

    /// <summary>The one-on-one judgement takes the fight's model of our stones: one per cooldown while the bag has them, each
    /// at its mean heal less its spread - not their mean as a rate without end. A type whose hits match the stones' mean
    /// rate read as never killing us; L1Archer died to such a quest mob after the plan sent it back three times (Q_GhostSlime,
    /// EldCem01 19:30-19:38).</summary>
    [Fact]
    public void Stones_count_as_the_fight_counts_them_one_on_one()
    {
        (bool Stronger, double TtkS, double TtdS) Judge(int stones)
        {
            using var t = new TestBot();
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 42);
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            // our kills of type 1: 0.2 s per HP point -> 100 s to kill a 500-HP mob (a long fight: the stones decide it)
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 1000000, 0, 500, 0] }), 0, 0);
            for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
            for (var i = 0; i < 8; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 100);     // 100 a second
            // our stones heal 600 / 700 / 800 (mean 700 every 7 s: 100 HP/s, its dps exactly)
            foreach (var heal in new[] { 600, 700, 800 })
            {
                t.Ev(InboundKind.SelfHp, a: 100);
                t.Ev(InboundKind.StoneUse, a: 0);
                t.Ev(InboundKind.SelfHp, a: 100 + heal);
                t.Tick();
            }
            t.Ev(InboundKind.SelfHp, a: 1000);
            t.Ev(InboundKind.StoneReserve, a: 0, b: stones);
            t.Tick();
            return Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1);
        }
        var many = Judge(200);
        Assert.True(many.Stronger, $"each stone at 600 (its mean less its spread) against 100 a second: ttk {many.TtkS:0.0} s vs ttd {many.TtdS:0.0} s");
        Assert.True(many.TtdS > 10 && many.TtdS < 600, $"ttd {many.TtdS:0.0} s");
        var none = Judge(0);
        Assert.True(none.TtdS <= 10.5, $"no stones: ttd {none.TtdS:0.0} s");   // 1000 HP at 100 a second
    }

    /// <summary>The abstates a type puts on us count (operator 2026-12-01): a fight we spend half disabled (fear, stun) takes
    /// twice as long for us while it keeps hitting - a type we beat on dps alone becomes one that beats us.</summary>
    [Fact]
    public void A_mob_that_disables_us_is_judged_stronger()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.World.Self.Seed("Knight", 1, 1, 42);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        // 10 kills of type 1 (500 HP) in 50 s: 5 s each; it hits 120 a second -> 8.3 s to kill us: we win on dps alone
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
        for (var i = 0; i < 6; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 120);
        t.Tick();
        Assert.False(Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1).Stronger);
        // and it held us disabled for 25 of those 50 fight seconds
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 50000, 0, 500, 0, 0, 0, 0, 0, 0, 0, 25000] }, DisabledV: Economy.DisabledModelV), 0, 0);
        t.Tick();
        var j = Fiesta.Bot.Api.Burst.OneOnOne(t.Ctx, 1);
        Assert.True(j.Stronger, $"ttk {j.TtkS:0.0} s vs ttd {j.TtdS:0.0} s");
        Assert.Equal(10, j.TtkS, 1);
    }
}

/// <summary>Our damage stats follow recent samples: a lifetime mean held L1Joker's swing at 45 (level-1 history) against the
/// ~90 its level-40 blades hit for.</summary>
public class RecentStatTests
{
    [Fact]
    public void A_windowed_stat_follows_a_new_level_of_samples()
    {
        var s = new RunningStat();
        for (var i = 0; i < 3000; i++) s.Add(40 + (i % 5), 200);   // a long history around 42
        for (var i = 0; i < 400; i++) s.Add(90 + (i % 5), 200);    // then the new weapon: around 92
        Assert.InRange(s.Mean, 80, 94);
        Assert.Equal(200, s.N);
        Assert.True(s.Sd > 0 && s.Sd < 30, $"sd {s.Sd}");
        var plain = new RunningStat();
        for (var i = 0; i < 3000; i++) plain.Add(40 + (i % 5));
        for (var i = 0; i < 400; i++) plain.Add(90 + (i % 5));
        Assert.True(plain.Mean < 55);                                 // (the lifetime mean barely moves)
    }
}

/// <summary>Our skills' damage over time is part of their damage: the ticks of the states they land (DOTDAMAGE, its abstate)
/// on a mob we fight, over our casts landing that state. Uncredited, L1Joker read 'BACK OFF ttk inf' one second into a fight
/// with a Prisoner its poison and bleed finished in 8 s (EldPri02 09:51:59-09:52:03).</summary>
public class DotCreditTests
{
    [Fact]
    public void A_skills_ticks_on_a_mob_we_fight_are_credited_per_cast()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var d = new ClientData(res);
        var sk = d.Skill(6664)!;                                        // Claw Lunge [05]: StaNorthPoison (wire 395) on its target
        var ix = d.StateIndexByName(sk.StaNameA);
        Assert.True(ix >= 0);
        using var t = new TestBot(d);
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 55, x: 5050, y: 5000);
        t.Tick();
        for (var i = 0; i < 2; i++) t.Ev(InboundKind.SkillCastStart, h2: 2000, a: 6664, b: 100 + i);
        t.Ev(InboundKind.Damage, h: -1, h2: 2000, a: 50, b: 3000, c: ix);   // not fought yet (no hit of ours): not credited
        t.Ev(InboundKind.SkillDamage, h: me, h2: 2000, a: 300, b: 2700, c: 100);
        for (var i = 0; i < 8; i++) t.Ev(InboundKind.Damage, h: -1, h2: 2000, a: 50, b: 2600 - 50 * i, c: ix);
        t.Tick();
        Assert.Equal(0, Burst.DotPerCast(t.Ctx, sk));                    // two casts: below MinDotCasts
        t.Ev(InboundKind.SkillCastStart, h2: 2000, a: 6664, b: 102);
        t.Tick();
        Assert.Equal(8 * 50 / 3.0, Burst.DotPerCast(t.Ctx, sk), 3);
    }
}

/// <summary>The heal over time's measure is its own: a heal cast landing while it runs is the cast's, not the HoT's (HotRate
/// counted both and the burst credited both); its casts and their mean length are counted for the coverage the burst
/// credits once the fight takes us under the brain's line.</summary>
public class HotMeasureTests
{
    [Fact]
    public void Its_casts_and_their_length_are_counted_and_the_line_comes_from_the_brain()
    {
        var f = new CombatStats();
        f.HotStarted(15000); f.HotStarted(15000);
        Assert.Equal(2, f.HotStarts); Assert.Equal(15000, f.HotMeanMs, 3);
        Assert.Equal(-1, f.HotLinePct);                                  // no line until the brain says it: no coverage credited
        f.HotLinePct = 80; Assert.Equal(80, f.HotLinePct);
    }
}

/// <summary>A type one of whose hits on us was as big as our whole HP beats us one on one, whatever the averages say
/// (GiantElvenTree's 1,474 on L1Cleric's 1,474 HP, EldFor01 22:54:09).</summary>
public class OneShotTests
{
    [Fact]
    public void A_type_that_hit_us_for_our_whole_hp_beats_us()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.World.Self.Seed("Cleric", 1, 1, 10);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 100000, 0, 500, 0] }), 0, 0);
        for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
        for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(1, "Cleric", 5);
        t.Tick();
        Assert.False(Burst.OneOnOne(t.Ctx, 1).Stronger);
        t.Ctx.Knowledge.SampleHitOn(1, "Cleric", 1000);
        t.Tick();
        Assert.True(Burst.OneOnOne(t.Ctx, 1).Stronger);
    }
}
