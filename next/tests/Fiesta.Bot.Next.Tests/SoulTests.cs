using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Client data with a soul finisher (skill 2: DemandSoul 2, range 300).</summary>
public sealed class SoulData : IClientData
{
    private readonly TestData _t = new();
    public static readonly ActiveSkillRow Finisher = new(2, "TestFinish01", "Test Finish", 1, 300, 0, 1, 0, 1000, 0, 0, 5, 0, false, 0, 2, 0, 0, 0, 10, 20, 0, 0, "TestFinish", "-", "-", "-", "-") { DemandSoul = 2 };
    public MobInfoRow? Mob(int id) => _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => id == 2 ? Finisher : _t.Skill(id);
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

/// <summary>A soul finisher is usable only with enough of our souls on that very target (the game refuses it 0x0FD3
/// otherwise): L1Joker sent one 927 times in 51 s at a MiniPinky that held none (RouVal01 18:59-19:00).</summary>
public class SoulTests
{
    [Fact]
    public void A_soul_finisher_waits_for_our_souls_on_its_target()
    {
        using var t = new TestBot(new SoulData());
        t.Ev(InboundKind.SkillLearned, a: 2);
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: 5000, y: 5080);
        t.Tick();
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2000));    // no souls at all
        t.Ev(InboundKind.Souls, h: 2000, a: 1);
        t.Tick();
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2000));    // one of the two it needs
        t.Ev(InboundKind.Souls, h: 2000, a: 2);
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 2, 2000));
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2001));    // souls are on 2000, not on 2001
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2001));       // a skill demanding none is not held up
        t.Ev(InboundKind.Souls, h: -1, a: 0);                                   // lapsed (the game says so)
        t.Tick();
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2000));
    }

    [Fact]
    public void The_soul_packet_decodes_target_and_count()
    {
        var sink = new ListSink();
        new CombatDecoder().Decode(0x2453, new byte[] { 0x10, 0x27, 0x03 }, 0, default!, sink);
        new CombatDecoder().Decode(0x2453, new byte[] { 0xFF, 0xFF, 0x00 }, 0, default!, sink);
        Assert.Equal(InboundKind.Souls, sink.Events[0].Kind);
        Assert.Equal(10000, sink.Events[0].Handle);
        Assert.Equal(3, sink.Events[0].A);
        Assert.Equal(-1, sink.Events[1].Handle);
        Assert.Equal(0, sink.Events[1].A);
    }

    private sealed class ListSink : IEventSink
    {
        public readonly List<InboundEvent> Events = new();
        public bool TryWrite(in InboundEvent e) { Events.Add(e); return true; }
    }
}
