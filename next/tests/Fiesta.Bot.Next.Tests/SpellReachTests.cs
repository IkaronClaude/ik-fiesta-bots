using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A caster mob's spells reach far beyond its swing: the distance its skill hits land from is learned (SpellReach)
/// and a rider gives it that berth.</summary>
public class SpellReachTests
{
    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    [Fact]
    public void Decodes_someone_elses_skill_start_at_a_target()
    {
        var d = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2026));
        var sink = new Sink();
        // NextA 11:20:41.313: 0x244F 8305 5123 982F 7E35 01000000 = MasicStaff 0x0583 casts skill 0x2351 at us (0x2F98)
        d.Dispatch(0x244F, Convert.FromHexString("83055123982F7E3501000000"), 0, sink);
        var e = Assert.Single(sink.E);
        Assert.Equal(InboundKind.OtherSkillStart, e.Kind);
        Assert.Equal((0x0583, 0x2F98, 0x2351L, 0x357EL), (e.Handle, e.Handle2, e.A, e.B));
    }

    private static (TestBot T, int Mob, double Dist) CasterAt(int h, double dx)
    {
        var t = new TestBot(new BurstData());
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;   // as the fleet wires it
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + dx), y: (uint)py);
        t.Tick();
        return (t, t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(h)), dx);
    }

    [Fact]
    public void A_skill_hit_from_range_teaches_the_spell_reach()
    {
        var (t, mob, dx) = CasterAt(3100, 320);
        using var _ = t;
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.OtherSkillStart, h: 3100, h2: me, a: 0x2351, b: 1);
        t.Tick();
        t.Ev(InboundKind.SkillDamage, h: 3100, h2: me, a: 330, b: 400, c: 1);
        t.Tick();
        var sr = t.Ctx.Knowledge.Mob(mob, MobFact.SpellReach);
        Assert.Equal(1, sr.Samples);
        Assert.Equal(dx - GameRules.PlayerBody, sr.Value, 0);
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.Reach).Samples);   // a spell is no swing
        Assert.True(MobSight.Reach(t.Ctx, mob) >= dx - GameRules.PlayerBody - 1);
    }

    [Fact]
    public void A_skill_hit_with_no_cast_start_at_us_teaches_nothing()
    {
        var (t, mob, _) = CasterAt(3101, 320);
        using var __ = t;
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.SkillDamage, h: 3101, h2: me, a: 330, b: 400, c: 1);
        t.Tick();
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.SpellReach).Samples);
    }
}
