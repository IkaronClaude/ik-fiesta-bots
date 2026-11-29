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
}
