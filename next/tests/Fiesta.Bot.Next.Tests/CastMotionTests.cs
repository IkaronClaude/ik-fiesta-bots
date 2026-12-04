using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Client data with a stun-only skill and a damage skill landing the same stun in one cooldown group (Concussive
/// Charge and Devastate: group 19, StaBattleBlowStun), and a quick damage skill outside it.</summary>
public sealed class StunGroupData : IClientData
{
    private readonly TestData _t = new();
    public static readonly ActiveSkillRow Charge = new(60, "BattleBlow01", "Concussive Charge", 1, 0, 0, 1, 0, 20000, 19, 20000, 16, 0, false, 0, 2, 0, 0, 2, 0, 0, 0, 0, "BattleBlow", "StaBattleBlowStun", "-", "-", "-");
    public static readonly ActiveSkillRow Devastate = new(200, "GreatSwing01", "Devastate", 1, 30, 200, 10, 0, 20000, 19, 20000, 126, 0, false, 0, 2, 0, 0, 3, 643, 717, 0, 0, "GreatSwing", "StaBattleBlowStun", "-", "-", "-");
    public static readonly ActiveSkillRow PowerHit = new(123, "PowerHit04", "Power Hit", 4, 30, 0, 1, 0, 6000, 15, 6000, 40, 0, false, 0, 2, 0, 0, 3, 300, 340, 0, 0, "PowerHit", "-", "-", "-", "-");
    public MobInfoRow? Mob(int id) => _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => id switch { 60 => Charge, 200 => Devastate, 123 => PowerHit, _ => _t.Skill(id) };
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

/// <summary>Casts as the real client paces them, and the stronger skill of a shared cooldown group.</summary>
public class CastMotionTests
{
    /// <summary>A stone the game took is landing until its HP comes (then the potion sees the true deficit), and no longer
    /// than the heal's quiet window when no HP comes (NextA's potion between the take and the HP, 18:38:03).</summary>
    [Fact]
    public void A_taken_stone_is_landing_until_its_hp_comes()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfHp, a: 700);
        t.Tick(2);
        var combat = new Fiesta.Bot.Api.CombatModule(t.Ctx);
        Assert.False(combat.StoneLanding());
        t.Ev(InboundKind.StoneUse, a: 0);                 // the game took it (0x5008)
        t.Tick();
        Assert.True(combat.StoneLanding());
        t.Ev(InboundKind.SelfHp, a: 1400);                // its HP
        t.Tick();
        Assert.False(combat.StoneLanding());
        t.Ev(InboundKind.StoneUse, a: 0);                 // taken, and no HP ever comes
        t.Tick();
        Assert.True(combat.StoneLanding());
        t.Tick(1, (int)CombatStats.HotQuietMs);
        Assert.False(combat.StoneLanding());
    }

    /// <summary>Concussive Charge and Devastate share a cooldown and a stun: with Devastate learned the Charge is never
    /// cast (it would only spend Devastate's cooldown - operator 2026-12-01); without it, the Charge is fine.</summary>
    [Fact]
    public void The_weaker_skill_of_a_shared_group_is_superseded()
    {
        using var t = new TestBot(new StunGroupData());
        t.Ev(InboundKind.SkillLearned, a: 60);
        t.Tick(2);
        Assert.NotEqual(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 60, t.Ctx.World.Self.Handle));
        t.Ev(InboundKind.SkillLearned, a: 200);
        t.Tick();
        Assert.Equal(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 60, t.Ctx.World.Self.Handle));
        Assert.NotEqual(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 200, t.Ctx.World.Self.Handle));
    }

    /// <summary>Ranks of a stateless damage skill share a cooldown group: the weaker one is superseded (L1Mage cast Magic
    /// Burst [01] beside a learned [03], EldGbl02 12:12); a stateless skill with no damage in the group is not.</summary>
    [Fact]
    public void The_weaker_rank_of_a_stateless_damage_skill_is_superseded()
    {
        using var t = new TestBot(new StatelessGroupData());
        t.Ev(InboundKind.SkillLearned, a: 1);
        t.Ev(InboundKind.SkillLearned, a: 3);
        t.Tick(2);
        Assert.NotEqual(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 1, t.Ctx.World.Self.Handle));
        t.Ev(InboundKind.SkillLearned, a: 2);
        t.Tick();
        Assert.Equal(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 1, t.Ctx.World.Self.Handle));
        Assert.NotEqual(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 2, t.Ctx.World.Self.Handle));
        Assert.NotEqual(CanUseReason.Superseded, GameRules.CanUse(t.Ctx, 3, t.Ctx.World.Self.Handle));
    }

    /// <summary>A damage skill's motion runs from its start until its own hit lands (the cast's index): no other cast in
    /// between, as the real client paces it (Devastate: the next ask never within 0.96 s of its start, capture
    /// FighterDamageLvl60); the start-to-hit time is learned per skill.</summary>
    [Fact]
    public void A_cast_waits_for_the_previous_hit_and_learns_its_delay()
    {
        using var t = new TestBot(new StunGroupData());
        t.Ev(InboundKind.SkillLearned, a: 200);
        t.Ev(InboundKind.SkillLearned, a: 123);
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.SkillCastStart, a: 200, b: 0x0DB3, h2: 2000);
        t.Tick(1, 300);
        Assert.True(t.Ctx.Combat.Casting(t.Clock.NowMs), "Devastate's hit has not landed: still in its motion");
        Assert.Equal(CanUseReason.Casting, GameRules.CanUse(t.Ctx, 123, me));
        // another cast's damage does not end it
        t.Ev(InboundKind.SkillDamage, h: me, h2: 2000, a: 300, b: 1000, c: 0x0DB2);
        t.Tick(1, 300);
        Assert.True(t.Ctx.Combat.Casting(t.Clock.NowMs));
        // its own hit does
        t.Ev(InboundKind.SkillDamage, h: me, h2: 2000, a: 680, b: 500, c: 0x0DB3);
        t.Tick();
        Assert.False(t.Ctx.Combat.Casting(t.Clock.NowMs));
        Assert.InRange(t.Ctx.Combat.HitDelayMs(200), 300, 800);   // start and hit are read on the ticks after them
    }

    /// <summary>Our running swing: one measured interval after the last that landed (the game refuses a mount meanwhile,
    /// 0x10C3); once the swing in flight at a bash stop has landed, none runs.</summary>
    [Fact]
    public void The_running_swing_is_one_interval_after_the_last_and_ends_with_the_stop()
    {
        using var t = new TestBot(new StunGroupData());
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5040, y: 5000);
        t.Tick();
        for (var i = 0; i < 3; i++) { t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 50, b: 5000); t.Tick(1, 1500); }
        // the last landed ~1500 ms ago at a 1500 ms interval: the next is about due
        t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 50, b: 5000);
        t.Tick(1, 400);
        Assert.InRange(t.Ctx.Combat.SwingLeftMs(t.Ctx), 900, 1500);
        t.Ctx.Combat.StopBash(1, t.Ctx);
        t.Tick(1, 300);
        Assert.True(t.Ctx.Combat.SwingLeftMs(t.Ctx) > 0, "the swing in flight at the stop still runs");
        t.Ev(InboundKind.Damage, h: me, h2: 2000, a: 50, b: 5000);   // it lands
        t.Tick();
        Assert.Equal(0, t.Ctx.Combat.SwingLeftMs(t.Ctx));
    }

    /// <summary>A mount refused 'still in a fight' (0x10C3) is not asked again at once: a doubling hold, cleared by mounting
    /// (NextA drew 14 refusals in 0.7 s, EldGbl01 16:52:19).</summary>
    [Fact]
    public void A_refused_summon_holds_the_next_ask()
    {
        using var t = new TestBot(new StunGroupData());
        t.Tick(2);
        var self = t.Ctx.World.Self;
        t.Ev(InboundKind.ItemUseResult, a: 0x10C3, b: 791);
        t.Tick();
        var first = self.MountHoldUntil - t.Clock.NowMs;
        Assert.InRange(first, 1, SelfState.MountHoldMinMs);
        t.Ev(InboundKind.ItemUseResult, a: 0x10C3, b: 791);
        t.Tick();
        Assert.True(self.MountHoldUntil - t.Clock.NowMs > first, "the second refusal holds longer");
        t.Ev(InboundKind.Mount, a: 1);
        t.Tick();
        Assert.Equal(-1, self.MountHoldUntil);
    }

    /// <summary>A motion whose hit never shows is let go after the cap.</summary>
    [Fact]
    public void A_motion_without_its_hit_ends_at_the_cap()
    {
        using var t = new TestBot(new StunGroupData());
        t.Ev(InboundKind.SkillLearned, a: 200);
        t.Tick(2);
        t.Ev(InboundKind.SkillCastStart, a: 200, b: 7, h2: 2000);
        t.Tick();
        Assert.True(t.Ctx.Combat.Casting(t.Clock.NowMs));
        t.Tick(1, CombatController.MotionCapMs + 50);
        Assert.False(t.Ctx.Combat.Casting(t.Clock.NowMs));
    }
}

/// <summary>Two ranks of a stateless area damage skill in one cooldown group (1 weaker, 2 stronger) and a stateless
/// no-damage skill (3) in the same group.</summary>
public sealed class StatelessGroupData : IClientData
{
    private readonly BurstData _b = new();
    private static readonly ActiveSkillRow R1 = BurstData.S1 with { Id = 1, InxName = "TestBurst01", Area = 300, TargetNumber = 10, DelayGroup = 157, MinMa = 126, MaxMa = 320 };
    private static readonly ActiveSkillRow R2 = R1 with { Id = 2, InxName = "TestBurst03", Step = 3, MinMa = 347, MaxMa = 869 };
    private static readonly ActiveSkillRow U3 = BurstData.S1 with { Id = 3, InxName = "TestDispel01", DelayGroup = 157, MinMa = 0, MaxMa = 0 };
    public MobInfoRow? Mob(int id) => _b.Mob(id);
    public ActiveSkillRow? Skill(int id) => id switch { 1 => R1, 2 => R2, 3 => U3, _ => _b.Skill(id) };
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
