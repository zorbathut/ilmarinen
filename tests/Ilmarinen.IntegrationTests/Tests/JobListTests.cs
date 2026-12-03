using Ilmarinen.Database.Entities;
using Ilmarinen.Database;
using Ilmarinen.IntegrationTests.Fixtures;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Components;
using Ilmarinen.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

[TestFixture]
public class JobListTests
{
    [Test]
    public void CursorParse_Neither_IsTheNewest()
    {
        Assert.That(JobHistory.ParseCursor(null, null), Is.EqualTo(((JobCursor?)null, (string?)null)));
    }

    [Test]
    public void CursorParse_Before_IsOlderThanTheJob()
    {
        var id = Guid.NewGuid();
        Assert.That(JobHistory.ParseCursor(id.ToString(), null), Is.EqualTo(((JobCursor?)new JobCursor(JobCursorDirection.Before, id), (string?)null)));
    }

    [Test]
    public void CursorParse_After_IsNewerThanTheJob()
    {
        var id = Guid.NewGuid();
        Assert.That(JobHistory.ParseCursor(null, id.ToString()), Is.EqualTo(((JobCursor?)new JobCursor(JobCursorDirection.After, id), (string?)null)));
    }

    [TestCase("not-a-guid", null)]
    [TestCase(null, "")]
    public void CursorParse_NotAJobId_IsRefused(string? before, string? after)
    {
        var (cursor, error) = JobHistory.ParseCursor(before, after);
        Assert.That(cursor, Is.Null);
        Assert.That(error, Is.Not.Empty);
    }

    [Test]
    public void CursorParse_Both_IsRefused()
    {
        var (cursor, error) = JobHistory.ParseCursor(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        Assert.That(cursor, Is.Null);
        Assert.That(error, Is.Not.Empty);
    }

    /// <summary>Against one server; each test lists only its own pipeline's (or worker's) jobs, so tests running at once never see each other's.</summary>
    [TestFixture]
    [Category("Integration")]
    public class Listed
    {
        private static IntegrationTestFixture _fixture = null!;
        private Guid _pipelineId;
        private DateTime _base;

        [OneTimeSetUp]
        public static async Task OneTimeSetUp()
        {
            _fixture = new IntegrationTestFixture();
            await _fixture.SetupAsync();
        }

        [OneTimeTearDown]
        public static async Task OneTimeTearDown()
        {
            await _fixture.DisposeAsync();
        }

        [SetUp]
        public void SetUp()
        {
            _pipelineId = Guid.NewGuid();
            // Whole seconds, so the database stores exactly the times the test wrote
            var now = DateTime.UtcNow;
            _base = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, DateTimeKind.Utc).AddDays(-1);
        }

        [Test]
        public async Task Head_IsTheNewestJobs()
        {
            var ids = await SeedAsync(Enumerable.Range(0, 5).Select(i => Seconds(i)));

            var window = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, null, 3);

            Assert.That(window!.Jobs.Select(j => j.Id), Is.EqualTo(new[] { ids[4], ids[3], ids[2] }));
            Assert.That(window.HasOlder, Is.True);
            Assert.That(window.HasNewer, Is.False);
        }

        [Test]
        public async Task Head_ShorterThanAWindow_HasNothingOlder()
        {
            await SeedAsync([Seconds(0), Seconds(1)]);

            var window = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, null, 3);

            Assert.That(window!.Jobs, Has.Count.EqualTo(2));
            Assert.That(window.HasOlder, Is.False);
        }

        [Test]
        public async Task Before_WalksTheWholeListOnce_ThroughJobsCreatedInOneInstant()
        {
            // Four instants of three jobs each: windows of two cut through every one of them
            var ids = await SeedAsync(Enumerable.Range(0, 12).Select(i => Seconds(i / 3)));

            var seen = await WalkOlderAsync(new JobListFilter { PipelineId = _pipelineId }, 2);

            Assert.That(seen.Select(j => j.Id), Is.EquivalentTo(ids));
            Assert.That(seen.Select(j => j.CreatedAt), Is.Ordered.Descending);
        }

        [Test]
        public async Task Before_OneAtATime_ThroughOneInstant()
        {
            var ids = await SeedAsync([Seconds(0), Seconds(0), Seconds(0)]);

            var seen = await WalkOlderAsync(new JobListFilter { PipelineId = _pipelineId }, 1);

            Assert.That(seen.Select(j => j.Id), Is.EquivalentTo(ids));
        }

        [Test]
        public async Task Before_UnderEachFilter_WalksOnlyItsJobs()
        {
            using var scope = _fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
            var normal = await StandardPriority.DefaultJobPriorityIdAsync(db);
            var high = await _fixture.PriorityIdAsync(PriorityKind.Job, StandardPriority.High);
            var needing = await _fixture.PriorityIdAsync(PriorityKind.Worker, StandardPriority.High);
            var worker = Guid.NewGuid();

            // Each job in or out of each filter, interleaved in time so a window's edges fall among jobs the filter leaves out. The unfinished ones wait in the queue, unassigned.
            var jobs = Enumerable.Range(0, 24).Select(i =>
            {
                var finished = i % 3 != 0;
                var job = NewJob(finished ? JobStatus.Success : JobStatus.Queued, _base.AddSeconds(i / 2), i % 2 == 0 ? high : normal, _pipelineId);
                job.WorkerId = !finished ? null : i % 4 == 1 ? worker : Guid.NewGuid();
                job.MinWorkerPriorityId = i % 5 == 0 ? needing : null;
                return job;
            }).ToList();
            db.Jobs.AddRange(jobs);
            await db.SaveChangesAsync();

            var filters = new (string Name, JobListFilter Filter, Func<Job, bool> Holds)[]
            {
                ("pipeline", new JobListFilter { PipelineId = _pipelineId }, j => true),
                ("worker", new JobListFilter { WorkerId = worker }, j => j.WorkerId == worker),
                ("priority", new JobListFilter { PipelineId = _pipelineId, PriorityId = high }, j => j.PriorityId == high),
                ("min worker priority", new JobListFilter { PipelineId = _pipelineId, MinWorkerPriorityId = needing }, j => j.MinWorkerPriorityId == needing),
                ("finished", new JobListFilter { PipelineId = _pipelineId, FinishedOnly = true }, j => j.Status == JobStatus.Success),
            };
            foreach (var (name, filter, holds) in filters)
            {
                var seen = await WalkOlderAsync(filter, 3);
                Assert.That(seen.Select(j => j.Id), Is.EquivalentTo(jobs.Where(holds).Select(j => j.Id)), name);
                Assert.That(seen.Select(j => j.CreatedAt), Is.Ordered.Descending, name);
            }
        }

        [Test]
        public async Task After_NearTheHead_IsTheNewestWithNothingNewer()
        {
            var ids = await SeedAsync(Enumerable.Range(0, 5).Select(i => Seconds(i)));

            var window = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, new JobCursor(JobCursorDirection.After, ids[2]), 3);

            Assert.That(window!.Jobs.Select(j => j.Id), Is.EqualTo(new[] { ids[4], ids[3] }));
            Assert.That(window.HasNewer, Is.False);
            Assert.That(window.HasOlder, Is.True);
        }

        [Test]
        public async Task After_FurtherBack_IsTheWindowJustNewerNewestFirst()
        {
            var ids = await SeedAsync(Enumerable.Range(0, 6).Select(i => Seconds(i)));

            var window = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, new JobCursor(JobCursorDirection.After, ids[1]), 2);

            Assert.That(window!.Jobs.Select(j => j.Id), Is.EqualTo(new[] { ids[3], ids[2] }));
            Assert.That(window.HasNewer, Is.True);
            Assert.That(window.HasOlder, Is.True);
        }

        [Test]
        public async Task Before_TheOldest_IsEmptyWithNothingOlder()
        {
            var ids = await SeedAsync([Seconds(0), Seconds(1)]);

            var window = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, new JobCursor(JobCursorDirection.Before, ids[0]), 2);

            Assert.That(window!.Jobs, Is.Empty);
            Assert.That(window.HasOlder, Is.False);
            Assert.That(window.HasNewer, Is.True);
        }

        [Test]
        public async Task Cursor_OfAJobOffTheList_IsAPositionInTime()
        {
            var ids = await SeedAsync([Seconds(0), Seconds(1), Seconds(3), Seconds(4)]);
            var elsewhere = Guid.NewGuid();
            Guid between;
            using (var scope = _fixture.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
                var job = NewJob(JobStatus.Success, Seconds(2), await StandardPriority.DefaultJobPriorityIdAsync(db), elsewhere);
                db.Jobs.Add(job);
                await db.SaveChangesAsync();
                between = job.Id;
            }

            var older = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, new JobCursor(JobCursorDirection.Before, between), 10);
            var newer = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, new JobCursor(JobCursorDirection.After, between), 10);

            Assert.That(older!.Jobs.Select(j => j.Id), Is.EqualTo(new[] { ids[1], ids[0] }));
            Assert.That(older.HasNewer, Is.True);
            Assert.That(newer!.Jobs.Select(j => j.Id), Is.EqualTo(new[] { ids[3], ids[2] }));
            Assert.That(newer.HasOlder, Is.True);
        }

        [Test]
        public async Task Cursor_OfNoJob_IsNoWindow()
        {
            await SeedAsync([Seconds(0)]);

            var window = await WindowAsync(new JobListFilter { PipelineId = _pipelineId }, new JobCursor(JobCursorDirection.Before, Guid.NewGuid()), 10);

            Assert.That(window, Is.Null);
        }

        [Test]
        public async Task Queue_RunningNewestFirst_ThenWaitingInDispatchOrder()
        {
            Guid normal, high;
            List<Job> jobs;
            using (var scope = _fixture.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
                normal = await StandardPriority.DefaultJobPriorityIdAsync(db);
                high = await _fixture.PriorityIdAsync(PriorityKind.Job, StandardPriority.High);
                jobs =
                [
                    NewJob(JobStatus.Queued, Seconds(0), normal, _pipelineId),
                    NewJob(JobStatus.Running, Seconds(1), normal, _pipelineId),
                    NewJob(JobStatus.Queued, Seconds(2), high, _pipelineId),
                    NewJob(JobStatus.Success, Seconds(3), normal, _pipelineId),
                    NewJob(JobStatus.Running, Seconds(4), normal, _pipelineId),
                    NewJob(JobStatus.Queued, Seconds(5), normal, _pipelineId),
                    NewJob(JobStatus.Pending, Seconds(6), normal, _pipelineId),
                    NewJob(JobStatus.Queued, Seconds(7), normal, Guid.NewGuid()),
                ];
                db.Jobs.AddRange(jobs);
                await db.SaveChangesAsync();
            }

            using var listScope = _fixture.Services.CreateScope();
            var queue = await listScope.ServiceProvider.GetRequiredService<JobRepository>().GetQueueAsync(new JobListFilter { PipelineId = _pipelineId });

            Assert.That(queue.Select(j => j.Id), Is.EqualTo(new[] { jobs[4].Id, jobs[1].Id, jobs[2].Id, jobs[0].Id, jobs[5].Id, jobs[6].Id }));
        }

        [Test]
        public async Task Queue_Unfiltered_HoldsRunningAndWaitingJobs()
        {
            // Other tests' jobs share this server, so only these are looked for
            Job running, queued;
            using (var scope = _fixture.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
                var priorityId = await StandardPriority.DefaultJobPriorityIdAsync(db);
                running = NewJob(JobStatus.Running, Seconds(0), priorityId, _pipelineId);
                queued = NewJob(JobStatus.Queued, Seconds(1), priorityId, _pipelineId);
                db.Jobs.AddRange(running, queued);
                await db.SaveChangesAsync();
            }

            using var listScope = _fixture.Services.CreateScope();
            var queue = await listScope.ServiceProvider.GetRequiredService<JobRepository>().GetQueueAsync(new JobListFilter());

            Assert.That(queue.Select(j => j.Id), Does.Contain(running.Id).And.Contain(queued.Id));
        }

        private DateTime Seconds(int seconds)
        {
            return _base.AddSeconds(seconds);
        }

        /// <summary>Jobs of this test's pipeline created at these times, by id in the order given.</summary>
        private async Task<IReadOnlyList<Guid>> SeedAsync(IEnumerable<DateTime> createdAt)
        {
            using var scope = _fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IlmarinenDbContext>();
            var priorityId = await StandardPriority.DefaultJobPriorityIdAsync(db);
            var jobs = createdAt.Select(at => NewJob(JobStatus.Success, at, priorityId, _pipelineId)).ToList();
            db.Jobs.AddRange(jobs);
            await db.SaveChangesAsync();
            return jobs.Select(j => j.Id).ToList();
        }

        private static async Task<JobWindow?> WindowAsync(JobListFilter filter, JobCursor? cursor, int size)
        {
            using var scope = _fixture.Services.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<JobRepository>();
            return cursor == null ? await repo.GetNewestAsync(filter, size) : await repo.GetWindowAsync(filter, cursor, size);
        }

        /// <summary>Every job of the list, from the head through Older until there is nothing older, in the order shown.</summary>
        private static async Task<IReadOnlyList<JobInfo>> WalkOlderAsync(JobListFilter filter, int size)
        {
            var seen = new List<JobInfo>();
            var window = await WindowAsync(filter, null, size);
            while (true)
            {
                seen.AddRange(window!.Jobs);
                if (!window.HasOlder)
                {
                    return seen;
                }
                Assert.That(window.Jobs, Has.Count.EqualTo(size), "a window that has older jobs is full");
                window = await WindowAsync(filter, new JobCursor(JobCursorDirection.Before, window.Jobs[^1].Id), size);
                Assert.That(window!.HasNewer, Is.True);
            }
        }

        private static Job NewJob(JobStatus status, DateTime createdAt, Guid priorityId, Guid? pipelineId)
        {
            var finished = status is JobStatus.Success or JobStatus.Failed or JobStatus.Cancelled;
            return new Job
            {
                Id = Guid.CreateVersion7(),
                Status = status,
                RepoUrl = "https://example.invalid/job-list.git",
                Ref = "master",
                ScriptPath = "pipeline.csx",
                CreatedAt = createdAt,
                StartedAt = status is JobStatus.Queued or JobStatus.Pending ? null : createdAt,
                CompletedAt = finished ? createdAt.AddMinutes(1) : null,
                PipelineId = pipelineId,
                PriorityId = priorityId
            };
        }
    }
}
