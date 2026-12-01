using Fiesta.Bot.Agent;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>What a mob deals depends on the defender: each bot reads its own hits, and scales the pooled reading of a type
/// it has not met by how much harder than the pool it is hit. L1Mage fought a SkelSoldier on the pool's 7 dps (mostly
/// NextA's and L1Cleric's readings), took ~65 a second and died (RouTemDn01 04:22:52-04:23:00).</summary>
public class HitModelTests
{
    [Fact]
    public void A_bot_reads_its_own_hits_and_scales_the_pool_for_types_it_has_not_met()
    {
        using var t = new TestBot();
        t.Tick(2);
        var k = t.Ctx.Knowledge;
        t.Ctx.World.Self.Seed("Mage", 1, 1, 22);
        // a knight takes 10 a hit from types 1 and 2
        for (var i = 0; i < 40; i++) { k.SampleHitOn(1, "Knight", 10); k.SampleHitOn(2, "Knight", 10); }
        t.Tick();                                                     // read once a tick: new readings show the next
        Assert.Equal(10, t.Ctx.Hits.Of(t.Ctx, 2).Value, 1);          // nothing of its own: the pool
        // a few of its own: not enough to stand alone, nor to scale by
        for (var i = 0; i < HitModel.OwnMin - 1; i++) k.SampleHitOn(1, "Mage", 80);
        t.Tick();
        Assert.Equal(k.Mob(1, MobFact.HitAvg).Value, t.Ctx.Hits.Of(t.Ctx, 1).Value, 1);
        k.SampleHitOn(1, "Mage", 80);
        t.Tick();
        Assert.Equal(80, t.Ctx.Hits.Of(t.Ctx, 1).Value, 1);           // its own
        // type 2, never on the mage: the pool scaled by how much harder the mage is hit than type 1's pool
        var factor = 80 / k.Mob(1, MobFact.HitAvg).Value;
        Assert.Equal(10 * factor, t.Ctx.Hits.Of(t.Ctx, 2).Value, 1);
        Assert.True(t.Ctx.Hits.Of(t.Ctx, 2).Value > 40, "the mage is not given the knight's number");
    }

    [Fact]
    public void Hits_per_defender_survive_a_restart()
    {
        var a = new KnowledgeStore();
        for (var i = 0; i < 5; i++) a.SampleHitOn(7, "Mage", 60);
        var b = new KnowledgeStore();
        b.ImportMobs(a.ExportMobs());
        var e = b.HitOn(7, "Mage");
        Assert.Equal(5, e.Samples);
        Assert.Equal(60, e.Value, 1);
        Assert.Equal(5, b.HitsOn("Mage"));
        Assert.Equal(5, b.Mob(7, MobFact.HitAvg).Samples);           // the pool kept its own row
        Assert.Equal(new[] { 7 }, b.HitMobsOn("Mage"));
    }
}
