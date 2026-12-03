using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Paths never wait behind background work: with every background worker held (route pricing serialised on the
/// atlas lock), L1Cleric's flee paths waited 8 s and it died under four D_Prisoners (PriDn01 16:16:51-16:17:06).</summary>
public class JobLaneTests
{
    [Fact]
    public void A_path_job_runs_while_every_background_worker_is_busy()
    {
        using var jobs = new JobScheduler(1, 64, 1);
        using var hold = new ManualResetEventSlim(false);
        var bg1 = jobs.Submit(0, JobKind.TravelPlan, _ => { hold.Wait(5000); return 1; });
        var bg2 = jobs.Submit(0, JobKind.QuestPlan, _ => { hold.Wait(5000); return 2; });
        var path = jobs.Submit(0, JobKind.Path, _ => 3);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!jobs.IsDone(path) && sw.ElapsedMilliseconds < 2000) Thread.Sleep(1);
        Assert.True(jobs.IsDone(path), "the path job waited behind the background lane");
        Assert.Equal(3, jobs.Result(path));
        Assert.False(jobs.IsDone(bg1) && jobs.IsDone(bg2), "the background jobs are still held");
        hold.Set();
        sw.Restart();
        while (!(jobs.IsDone(bg1) && jobs.IsDone(bg2)) && sw.ElapsedMilliseconds < 5000) Thread.Sleep(1);
        Assert.True(jobs.IsDone(bg1) && jobs.IsDone(bg2));
    }
}
