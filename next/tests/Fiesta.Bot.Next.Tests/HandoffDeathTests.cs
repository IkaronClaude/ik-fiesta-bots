using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A death menu while we are in no world - a zone handoff under way, before the new zone's login ack - is not our
/// death: the new zone logs the character in alive (NextA through the Collapsed Prison gate, EldPri01 10:34:06; L1Cleric at
/// the RouVal02 -> EldGbl02 gate, 2026-12-01 16:41:45). In the world it is.</summary>
public class HandoffDeathTests
{
    [Fact]
    public void A_death_menu_during_a_zone_handoff_is_not_a_death()
    {
        using var t = new TestBot();
        t.Tick(2);
        Assert.True(t.Ctx.World.Self.InWorld);
        var deaths = t.Ctx.World.Self.Deaths;
        t.Ev(InboundKind.LinkChanged, a: (long)Fiesta.Bot.Net.LinkState.Connecting);   // the handoff
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Tick();
        Assert.False(t.Ctx.World.Self.Dead);
        Assert.Equal(deaths, t.Ctx.World.Self.Deaths);
    }

    [Fact]
    public void A_death_menu_in_the_world_is_a_death()
    {
        using var t = new TestBot();
        t.Tick(2);
        var deaths = t.Ctx.World.Self.Deaths;
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Tick();
        Assert.True(t.Ctx.World.Self.Dead);
        Assert.Equal(deaths + 1, t.Ctx.World.Self.Deaths);
    }
}
