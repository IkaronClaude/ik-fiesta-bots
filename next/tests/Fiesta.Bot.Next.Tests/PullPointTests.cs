using Fiesta.Bot.Agent;
using Fiesta.Bot.Api;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>The pull point: the edge of the target's sight, outside the rest's, reached without crossing them (operator
/// 2026-12-02: "walk in such a way you only aggro 1-2 enemies of the group, right at the edge of detect range").</summary>
public class PullPointTests
{
    [Fact]
    public void A_lone_target_is_pulled_from_the_side_we_come_from()
    {
        using var t = new TestBot();
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 1000), y: (uint)py);
        t.Tick();
        var (x, y, wakes) = new ThreatModule(t.Ctx).PullPoint(2000, 300);
        Assert.Equal(0, wakes);
        Assert.Equal(px + 700, x, 0);   // the nearest point of the ring: on our side
        Assert.Equal(py, y, 0);
    }

    [Fact]
    public void A_target_beside_another_is_pulled_from_the_far_side_of_it()
    {
        using var t = new TestBot();
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        // the target 1000 u ahead, a packmate 250 u beyond it on our line's left: the near side of the ring is in its sight
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 1000), y: (uint)py);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 1000), y: (uint)(py + 250));
        t.Tick();
        var th = new ThreatModule(t.Ctx);
        var (x, y, wakes) = th.PullPoint(2000, 300);
        Assert.Equal(0, wakes);
        var r = (1 + MobSight.SightAhead) * MobSight.Detect(t.Ctx, 1);
        Assert.True(MoveController.Dist(x, y, px + 1000, py + 250) >= r, $"({x:0},{y:0}) inside the packmate's sight {r:0}");
        Assert.True(y < py, $"({x:0},{y:0}) not on the far side");
    }
}
