using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Skill empower: the allocation per skill (the SKILL_EMPOWER bitfield: damage, SP, keep time, cool time, 4 bits
/// each) and the free points, as the skill list and EMPOWPOINT_CMD send them; an accepted EMPOWALLOC adds what was asked.</summary>
public class EmpowerTests
{
    [Fact]
    public void Allocation_and_free_points_from_the_wire_and_an_accepted_alloc()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.SkillEmpower, a: 200, b: 0x2101);   // damage 1, sp 0, keep 1, cool 2
        t.Ev(InboundKind.EmpowerPoints, a: 21);
        t.Tick();
        Assert.Equal((1, 0, 1, 2), t.Ctx.World.Skills.Empower(200));
        Assert.Equal(21, t.Ctx.World.Skills.FreeEmpower);
        t.Ctx.World.Skills.PendingEmpower[200] = 0x3000;    // +3 cool asked
        t.Ev(InboundKind.EmpowerAck, a: 200, b: GameRules.EmpowAllocOk);
        t.Tick();
        Assert.Equal((1, 0, 1, 5), t.Ctx.World.Skills.Empower(200));
        Assert.Equal(18, t.Ctx.World.Skills.FreeEmpower);   // 21 - the 3 placed
        // a refused one adds nothing
        t.Ctx.World.Skills.PendingEmpower[200] = 0x0001;
        t.Ev(InboundKind.EmpowerAck, a: 200, b: 7);
        t.Tick();
        Assert.Equal((1, 0, 1, 5), t.Ctx.World.Skills.Empower(200));
    }
}

/// <summary>The skill list sent at zone entry carries each skill's cooltime left in seconds (the client scales it by 1000):
/// a skill still cooling after a relog is not ready at once (L1Sentinel3's Moonlight, 101 s left, 18:34:15).</summary>
public class SkillListCoolTests
{
    private sealed class ListSink : IEventSink
    {
        public readonly List<InboundEvent> Events = new();
        public bool TryWrite(in InboundEvent e) { Events.Add(e); return true; }
    }

    [Fact]
    public void The_cooltime_left_in_the_skill_list_is_seconds()
    {
        // {restempow, partmark, maxnum u16, chrregnum u32, number u16} + {skill 7478, cooltime 101, empow 0, mastery 0}
        var p = new byte[10 + 12];
        p[8] = 1;
        p[10] = 7478 & 0xFF; p[11] = 7478 >> 8;
        p[12] = 101;
        var sink = new ListSink();
        new SelfDecoder().Decode(0x103D, p, 0, default!, sink);
        var learned = sink.Events.Find(e => e.Kind == InboundKind.SkillLearned);
        Assert.Equal(7478, learned.A);
        Assert.Equal(101_000, learned.B);
    }
}
