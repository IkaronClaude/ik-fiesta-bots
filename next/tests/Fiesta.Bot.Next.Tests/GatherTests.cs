using Fiesta.Bot.Agent;
using Fiesta.Bot.Api;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Gathering a node (herb, ore, wood) as the real client does it (capture AggroAndHerbs, the client's
/// GatheringTask): target it, STOP where we stand, GATHERSTART_REQ {objhandle}; the game answers GATHERSTART_ACK {picker,
/// object, err 0x0B01} and, the gather bar left alone, ends it ~4 s later with GATHERCOMPLETE_ACK {err 0x0B01, object} - the
/// node then drops its items on the ground. Quests whose items come from nodes were never worked: 43 % of the fleet's
/// active quests (2026-12-04).</summary>
public class GatherTests
{
    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    [Fact]
    public void The_gather_acks_decode_as_the_capture_sent_them()
    {
        var sink = new Sink();
        var d = new ItemDecoder();
        d.Decode(0x202E, new byte[] { 0xff, 0xff, 0x39, 0x1f, 0x01, 0x0b }, 0, default!, sink);
        d.Decode(0x2033, new byte[] { 0x01, 0x0b, 0x39, 0x1f }, 0, default!, sink);
        Assert.Equal(InboundKind.GatherStartAck, sink.E[0].Kind);
        Assert.Equal(0x0B01, sink.E[0].A); Assert.Equal(0x1F39, sink.E[0].Handle); Assert.Equal(0xFFFF, sink.E[0].B);
        Assert.Equal(InboundKind.GatherCompleteAck, sink.E[1].Kind);
        Assert.Equal(0x0B01, sink.E[1].A); Assert.Equal(0x1F39, sink.E[1].Handle);
    }

    [Fact]
    public void A_gather_targets_stops_starts_and_is_done_when_the_game_ends_it()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: 7993, a: (long)EntityKind.Mob, b: 1, x: 5040, y: 5000);
        t.Tick();
        t.Sent.Clear();
        var act = new ActModule(t.Ctx);
        var a = act.Gather(7993);
        Assert.True(a > 0);
        t.Tick();
        Assert.Equal(new ushort[] { IntentEncoder.OpTarget, IntentEncoder.OpStop, IntentEncoder.OpGatherStart }, t.Sent.Where(o => o is IntentEncoder.OpTarget or IntentEncoder.OpStop or IntentEncoder.OpGatherStart).ToArray());
        t.Ev(InboundKind.GatherStartAck, h: 7993, a: 0x0B01, b: 0xFFFF); t.Tick();
        Assert.True(t.Ctx.Actions.Get(new ActionId(a)).Pending);                     // started: the game has not ended it yet
        t.Ev(InboundKind.GatherCompleteAck, h: 7993, a: 0x0B01); t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(new ActionId(a)).State);

        // a start the game refuses (no gather skill, a tool missing, out of reach) is the action's refusal, with its code
        var b = act.Gather(7993);
        t.Tick();
        t.Ev(InboundKind.GatherStartAck, h: 7993, a: 0x0B02, b: 0xFFFF); t.Tick();
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(new ActionId(b)).State);
    }
}
