using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>One procedure per resource: a higher layer's procedure takes the resource from a lower layer's.</summary>
public sealed class ProcedurePreemptTests
{
    private sealed class Hold : ProcedureBase
    {
        public override ProcedureKind Kind => ProcedureKind.Travel;
        public override void Advance(AgentContext ctx) { }
        public override void Apply(in InboundEvent evt, AgentContext ctx) { }
    }

    [Fact]
    public void HigherLayerTakesTheResource()
    {
        using var bot = new TestBot();
        var ctx = bot.Ctx;
        var trip = new Hold();
        var a = ctx.Procedures.Start(trip, ActionKind.Travel, 5, ctx);
        Assert.True(a.Value > 0);
        var gate = new Hold();
        var b = ctx.Procedures.Start(gate, ActionKind.Gate, 1, ctx);
        Assert.True(b.Value > 0);
        Assert.Equal(ProcedureStatus.Cancelled, trip.Status);
        Assert.Equal(ProcedureStatus.Running, gate.Status);
        Assert.False(ctx.Actions.Get(a).Pending);
    }

    [Fact]
    public void SameOrLowerLayerIsRefused()
    {
        using var bot = new TestBot();
        var ctx = bot.Ctx;
        var gate = new Hold();
        Assert.True(ctx.Procedures.Start(gate, ActionKind.Gate, 1, ctx).Value > 0);
        var trip = new Hold();
        var t = ctx.Procedures.Start(trip, ActionKind.Travel, 5, ctx);
        Assert.Equal(ProcedureStatus.Running, gate.Status);
        Assert.False(ctx.Actions.Get(t).Pending);
        var g = ctx.Procedures.Start(new Hold(), ActionKind.Gate, 1, ctx);
        Assert.Equal(ProcedureStatus.Running, gate.Status);
        Assert.False(ctx.Actions.Get(g).Pending);
    }
}
