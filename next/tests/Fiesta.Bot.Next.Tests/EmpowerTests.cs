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
