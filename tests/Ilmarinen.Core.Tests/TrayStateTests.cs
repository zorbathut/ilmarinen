using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.TrayClient;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.Core.Tests;

/// <summary>The tray's menu from its readings, and what it remembers about each run between them.</summary>
[TestFixture]
public class TrayStateTests
{
    private static readonly DateTime Start = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void Menu_EachStateOfAWorker_ReadsDifferently()
    {
        var job = Running(Guid.NewGuid(), Start);
        var readings = new[]
        {
            new WorkerReading { Name = "w", Kind = WorkerReadingKind.Unreachable, Error = "refused" },
            new WorkerReading { Name = "w", Kind = WorkerReadingKind.NoSuchWorker },
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = false }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, Mode = WorkerMode.Paused }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, OffSchedule = true }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, EffectiveHold = WorkerHold.InUse }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, EffectiveHold = WorkerHold.InUse, Mode = WorkerMode.PuntWhileInUse }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, EffectiveHold = WorkerHold.Sleeping }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, EffectiveHold = WorkerHold.ShuttingDown }),
            Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "w", IsConnected = true, RunningJobIds = [job.Id] }, job),
        };

        var lines = readings.Select(r => MenuOf(r).Items.OfType<TrayLabel>().First().Text).ToList();

        Assert.That(lines, Is.Unique);
        Assert.That(lines, Has.None.Empty);
    }

    [Test]
    public void Menu_TheIcon_ShowsRunningOverAProblemOverAHoldOverIdle()
    {
        var job = Running(Guid.NewGuid(), Start);
        var running = Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "a", IsConnected = true, RunningJobIds = [job.Id] }, job);
        var away = Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "b", IsConnected = false });
        var paused = Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "c", IsConnected = true, Mode = WorkerMode.Paused });
        var idle = Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "d", IsConnected = true });

        Assert.That(MenuOf(running, away, paused, idle).Icon, Is.EqualTo(TrayIconState.Running));
        Assert.That(MenuOf(away, paused, idle).Icon, Is.EqualTo(TrayIconState.Problem));
        Assert.That(MenuOf(paused, idle).Icon, Is.EqualTo(TrayIconState.Held));
        Assert.That(MenuOf(Found(new WorkerStatusInfo { Id = Guid.Empty, Name = "e", IsConnected = true, OffSchedule = true }), idle).Icon, Is.EqualTo(TrayIconState.Held), "off schedule");
        Assert.That(MenuOf(idle).Icon, Is.EqualTo(TrayIconState.Idle));
    }

    [Test]
    public void Punt_IsDisabled_WhileAPuntIsRequested()
    {
        var job = Running(Guid.NewGuid(), Start) with { PuntRequested = true };

        var punt = PuntItems(MenuOf(RunningOn(job))).Single();

        Assert.That(punt.Enabled, Is.False);
    }

    [Test]
    public void Punt_SaysWhereTheJobWouldGo()
    {
        var job = Running(Guid.NewGuid(), Start);
        var state = new TrayState();
        state.Read([RunningOn(job)]);
        var plain = PuntItems(state.Menu()).Single().Text;

        state.Forecast(RunKey.Of(job), new PuntForecastInfo { Outcome = PuntOutcome.ComesBack }, Start);
        var comesBack = PuntItems(state.Menu()).Single().Text;
        state.Forecast(RunKey.Of(job), new PuntForecastInfo { Outcome = PuntOutcome.GoesElsewhere, WorkerName = "other" }, Start);
        var goesElsewhere = PuntItems(state.Menu()).Single().Text;

        Assert.That(new[] { plain, comesBack, goesElsewhere }, Is.Unique);
        Assert.That(goesElsewhere, Does.Contain("other"));
    }

    [Test]
    public void ARefusalAsComingBack_OffersPuntAnyway_ForThatRunOnly()
    {
        var refused = Running(Guid.NewGuid(), Start);
        var other = Running(Guid.NewGuid(), Start.AddMinutes(1));
        var state = new TrayState();
        state.Read([RunningOn(refused), RunningOn(other)]);

        state.Punted(RunKey.Of(refused), new PuntResponse { Status = PuntStatus.WouldComeBack, WorkerConnected = true });

        var items = PuntItems(state.Menu());
        Assert.That(items.Single(i => i.Run == RunKey.Of(refused)).Force, Is.True);
        Assert.That(items.Single(i => i.Run == RunKey.Of(other)).Force, Is.False);
        Assert.That(items.Single(i => i.Run == RunKey.Of(refused)).Text, Is.Not.EqualTo(items.Single(i => i.Run == RunKey.Of(other)).Text));
    }

    [Test]
    public void ARefusal_IsForTheRun_SoTheJobsNextRunMayBePuntedPlainly()
    {
        var job = Running(Guid.NewGuid(), Start);
        var state = new TrayState();
        state.Read([RunningOn(job)]);
        state.Punted(RunKey.Of(job), new PuntResponse { Status = PuntStatus.WouldComeBack, WorkerConnected = true });

        var rerun = job with { StartedAt = Start.AddMinutes(5) };
        state.Read([RunningOn(rerun)]);

        Assert.That(PuntItems(state.Menu()).Single().Force, Is.False);
    }

    [Test]
    public void ARefusal_IsUndone_ByAForecastThatNoLongerComesBack()
    {
        var job = Running(Guid.NewGuid(), Start);
        var state = new TrayState();
        state.Read([RunningOn(job)]);
        state.Punted(RunKey.Of(job), new PuntResponse { Status = PuntStatus.WouldComeBack, WorkerConnected = true });
        Assert.That(state.ForecastsDue(Start), Is.EqualTo(new[] { RunKey.Of(job) }), "a refused run is still forecast");

        state.Forecast(RunKey.Of(job), new PuntForecastInfo { Outcome = PuntOutcome.GoesElsewhere, WorkerName = "freed" }, Start);

        var punt = PuntItems(state.Menu()).Single();
        Assert.That(punt.Force, Is.False);
        Assert.That(punt.Text, Does.Contain("freed"));
    }

    [Test]
    public void WhatIsKnownAboutARun_SurvivesAPollThatCouldntReachTheServer()
    {
        var job = Running(Guid.NewGuid(), Start);
        var worker = RunningOn(job);
        var state = new TrayState();
        state.Read([worker]);
        state.Punted(RunKey.Of(job), new PuntResponse { Status = PuntStatus.WouldComeBack, WorkerConnected = true });

        state.Read([new WorkerReading { Name = worker.Name, Kind = WorkerReadingKind.Unreachable, Error = "refused" }]);
        state.Read([worker]);

        Assert.That(PuntItems(state.Menu()).Single().Force, Is.True);
    }

    [Test]
    public void ForecastsDue_AskAgainAfterTheInterval_AndNotForARunBeingPunted()
    {
        var job = Running(Guid.NewGuid(), Start);
        var punting = Running(Guid.NewGuid(), Start) with { PuntRequested = true };
        var state = new TrayState();
        state.Read([RunningOn(job), RunningOn(punting)]);

        Assert.That(state.ForecastsDue(Start), Is.EqualTo(new[] { RunKey.Of(job) }));
        state.Forecast(RunKey.Of(job), null, Start);
        Assert.That(state.ForecastsDue(Start.Add(TrayState.ForecastInterval / 2)), Is.Empty);
        Assert.That(state.ForecastsDue(Start.Add(TrayState.ForecastInterval)), Is.EqualTo(new[] { RunKey.Of(job) }));
    }

    [Test]
    public void AFailedPunt_IsShownUnderItsRun_UntilTheNextIsAnswered()
    {
        var job = Running(Guid.NewGuid(), Start);
        var state = new TrayState();
        state.Read([RunningOn(job)]);
        var before = state.Menu();

        state.Notice(RunKey.Of(job), "The punt failed: connection refused");
        Assert.That(state.Menu(), Is.Not.EqualTo(before));

        state.Punted(RunKey.Of(job), new PuntResponse { Status = PuntStatus.Requested, WorkerConnected = true });
        Assert.That(state.Menu(), Is.EqualTo(before));
    }

    [Test]
    public void AFailedPunt_IsForgotten_WithItsRun()
    {
        var job = Running(Guid.NewGuid(), Start);
        var worker = RunningOn(job);
        var state = new TrayState();
        state.Read([worker]);
        state.Notice(RunKey.Of(job), "The punt failed: connection refused");

        state.Read([worker with { Runs = [] }]);
        state.Read([worker]);

        Assert.That(state.Menu().Items.OfType<TrayLabel>().Count(), Is.EqualTo(2), "the status line and the run's; no notice");
    }

    [TestCase(PuntStatus.Stale)]
    [TestCase(PuntStatus.NotRunning)]
    [TestCase(null)]
    public void APuntOfARunThatHadEnded_SaysNothingWasPunted(PuntStatus? status)
    {
        var job = Running(Guid.NewGuid(), Start);
        var state = new TrayState();
        state.Read([RunningOn(job)]);
        var before = state.Menu();

        state.Punted(RunKey.Of(job), status is { } s ? new PuntResponse { Status = s, WorkerConnected = true } : null);

        Assert.That(state.Menu().Items.OfType<TrayLabel>().Count(), Is.EqualTo(before.Items.OfType<TrayLabel>().Count() + 1));
    }

    private static TrayMenu MenuOf(params WorkerReading[] readings)
    {
        var state = new TrayState();
        state.Read(readings);
        return state.Menu();
    }

    private static List<TrayPuntItem> PuntItems(TrayMenu menu)
    {
        return menu.Items.OfType<TrayPuntItem>().ToList();
    }

    private static WorkerReading Found(WorkerStatusInfo status, params JobInfo[] runs)
    {
        return new WorkerReading { Name = status.Name, Kind = WorkerReadingKind.Found, Status = status, Runs = runs };
    }

    /// <summary>A worker of its own, running only this job.</summary>
    private static WorkerReading RunningOn(JobInfo job)
    {
        return Found(new WorkerStatusInfo { Id = Guid.NewGuid(), Name = $"worker-{job.Id}", IsConnected = true, RunningJobIds = [job.Id] }, job);
    }

    private static JobInfo Running(Guid id, DateTime startedAt)
    {
        return new JobInfo
        {
            Id = id,
            Status = JobStatus.Running,
            RepoUrl = "/test-repo",
            Ref = "main",
            ScriptPath = "pipeline.csx",
            StartedAt = startedAt,
            Idempotent = true,
            Priority = new PriorityRef(Guid.Empty, "test-priority")
        };
    }

    [Test]
    public void AJobNotMarkedIdempotent_OffersNoPunt_AndAsksForNoForecast()
    {
        var state = new TrayState();
        var reading = RunningOn(Running(Guid.NewGuid(), Start) with { Idempotent = false });
        state.Read([reading]);

        Assert.That(PuntItems(state.Menu()).Select(i => i.Enabled), Is.All.False);
        Assert.That(state.ForecastsDue(Start), Is.Empty);
    }
}
