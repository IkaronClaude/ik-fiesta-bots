using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A skill that moves someone at once (NC_SKILL_WARP_CMD): a Sentinel's dash put L1Sentinel3 302 u from where it
/// cast; unread, the bot believed itself at the cast spot and the target that followed it read as walking off (Linkfield02
/// 10:14:50).</summary>
public class SkillWarpTests
{
    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    [Fact]
    public void A_skill_warp_is_decoded_and_puts_us_at_its_end()
    {
        var d = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016));
        var sink = new Sink();
        // L1Sentinel3 10:14:50.523: 0x4828 2731 211F0000 7D240000 061E0000 2B240000 C41C
        d.Dispatch(0x4828, Convert.FromHexString("2731211F00007D240000061E00002B240000C41C"), 0, sink);
        var e = Assert.Single(sink.E);
        Assert.Equal(InboundKind.SkillWarp, e.Kind);
        Assert.Equal((0x3127, 7969L, 9341L, 7686L, 9259L, 7364L), (e.Handle, e.A, e.B, (long)e.X, (long)e.Y, e.C));

        using var t = new TestBot();
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.SkillWarp, h: me, a: (long)px, b: (long)py, c: 7364, x: (uint)(px + 300), y: (uint)py);
        t.Tick();
        Assert.Equal(px + 300, t.Ctx.World.Self.Pos.X, 1);
        Assert.Equal(py, t.Ctx.World.Self.Pos.Y, 1);
    }
}
