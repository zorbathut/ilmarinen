using Ilmarinen.Database.Entities;
using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

[TestFixture]
[Category("Integration")]
public class DashboardServiceTests
{
    [Test]
    public async Task Stats_CountEachStatus()
    {
        // A server of its own: the stats count every job there is
        await using var fixture = new IntegrationTestFixture();
        await fixture.SetupAsync();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
            var priorityId = await StandardPriority.DefaultJobPriorityIdAsync(db);
            var mix = new[] { (JobStatus.Queued, 1), (JobStatus.Running, 2), (JobStatus.Success, 3), (JobStatus.Failed, 4), (JobStatus.Cancelled, 5) };
            foreach (var (status, count) in mix)
            {
                for (var i = 0; i < count; i++)
                {
                    db.Jobs.Add(new Job
                    {
                        Id = Guid.CreateVersion7(),
                        Status = status,
                        RepoUrl = "https://example.invalid/dashboard.git",
                        Ref = "master",
                        ScriptPath = "pipeline.csx",
                        CreatedAt = DateTime.UtcNow.AddDays(-1),
                        PriorityId = priorityId
                    });
                }
            }
            await db.SaveChangesAsync();
        }

        using var statsScope = fixture.Services.CreateScope();
        var stats = await statsScope.ServiceProvider.GetRequiredService<DashboardService>().GetStatsAsync();

        Assert.That(stats.TotalJobs, Is.EqualTo(15));
        Assert.That(stats.QueuedJobs, Is.EqualTo(1));
        Assert.That(stats.RunningJobs, Is.EqualTo(2));
        Assert.That(stats.SuccessfulJobs, Is.EqualTo(3));
        Assert.That(stats.FailedJobs, Is.EqualTo(4));
    }
}
