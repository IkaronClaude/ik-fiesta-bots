using Fiesta.Bot.Agent;
using Fiesta.Bot.Services.Logging;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A procedure whose step throws fails alone; the bot's tick goes on (L1Archer stood frozen 10 min: a trip with no
/// map threw in its plan step on every tick, before the brain could cancel it - Eld 06:01:08).</summary>
public class ProcedureFaultTests
{
    [Fact]
    public void A_trip_to_no_map_fails_and_the_tick_goes_on()
    {
        using var t = new TestBot();
        t.Tick(2);
        var id = t.Ctx.Procedures.Start(new TravelProcedure(null!), ActionKind.Travel, 50, t.Ctx, 60000);
        t.Tick(3);   // threw on every tick before
        Assert.Empty(t.Ctx.Procedures.Active);
        Assert.False(t.Ctx.Actions.Get(id).Pending);
    }

    [Fact]
    public void An_exception_is_one_line_with_where_it_was_thrown()
    {
        Exception e;
        try { Throw(); throw null!; } catch (InvalidOperationException x) { e = x; }
        var s = Errors.Brief(e);
        Assert.StartsWith("InvalidOperationException: boom at ", s);
        Assert.Contains(nameof(Throw), s);
        Assert.DoesNotContain("\n", s);
    }

    private static void Throw() => throw new InvalidOperationException("boom");
}
