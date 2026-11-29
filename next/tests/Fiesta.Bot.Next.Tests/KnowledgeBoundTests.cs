using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Lower-bound facts (a mob's sight, its reach) are the largest observation that is not an outlier.</summary>
public sealed class KnowledgeBoundTests
{
    [Fact]
    public void OneFarReadingDoesNotHoldTheBound()
    {
        var k = new KnowledgeStore();
        foreach (var d in new[] { 120.0, 180, 210, 240, 260, 290, 1145 }) k.ObserveAtLeast(37, MobFact.DetectRadius, d);
        Assert.Equal(290, k.Mob(37, MobFact.DetectRadius).Value);
    }

    [Fact]
    public void FewReadingsKeepTheLargest()
    {
        var k = new KnowledgeStore();
        k.ObserveAtLeast(1, MobFact.Reach, 40);
        k.ObserveAtLeast(1, MobFact.Reach, 70);
        Assert.Equal(70, k.Mob(1, MobFact.Reach).Value);
    }

    [Fact]
    public void ObservationsSurviveExportAndImport()
    {
        var k = new KnowledgeStore();
        foreach (var d in new[] { 100.0, 150, 200, 250, 5000 }) k.ObserveAtLeast(5, MobFact.DetectRadius, d);
        var back = new KnowledgeStore();
        back.ImportMobs(k.ExportMobs());
        Assert.Equal(250, back.Mob(5, MobFact.DetectRadius).Value);
        back.ObserveAtLeast(5, MobFact.DetectRadius, 230);
        Assert.Equal(250, back.Mob(5, MobFact.DetectRadius).Value);
    }
    [Fact]
    public void Direct_samples_keep_their_spread_across_a_save()
    {
        var k = new KnowledgeStore();
        foreach (var v in new double[] { 200, 300, 400, 300 }) k.Sample(7, MobFact.HitAvg, v);
        var e = k.Mob(7, MobFact.HitAvg);
        Assert.Equal(300, e.Value, 3);
        Assert.Equal(Math.Sqrt(5000), e.Sd, 3);
        var back = new KnowledgeStore();
        back.ImportMobs(k.ExportMobs());
        Assert.Equal(Math.Sqrt(5000), back.Mob(7, MobFact.HitAvg).Sd, 3);
    }

    [Fact]
    public void A_row_saved_without_the_spread_has_none_until_new_samples()
    {
        var k = new KnowledgeStore();
        k.ImportMobs(string.Join('\t', "7", "HitAvg", "1", "700", "3000", "10", "0", "") + "\n");
        Assert.Equal(-1, k.Mob(7, MobFact.HitAvg).Sd);
        k.Sample(7, MobFact.HitAvg, 280); k.Sample(7, MobFact.HitAvg, 320);
        Assert.Equal(20, k.Mob(7, MobFact.HitAvg).Sd, 3);
    }
}
