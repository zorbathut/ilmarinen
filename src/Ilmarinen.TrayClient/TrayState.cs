using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.TrayClient;

/// <summary>
/// What the tray knows between polls (the latest readings, and about each run its punt forecast, whether a punt was refused as coming straight back, and a punt's failure), and the menu that shows it. What it knows about a run lasts while the run does: as long as a worker's latest successful reading has it, so a reading that couldn't reach the server forgets nothing.
/// </summary>
public class TrayState
{
    /// <summary>How often a run's punt forecast is asked again. Each costs the server a dispatch evaluation, so less often than the worker is polled.</summary>
    public static readonly TimeSpan ForecastInterval = TimeSpan.FromSeconds(60);

    private IReadOnlyList<WorkerReading> _readings = [];
    private readonly Dictionary<string, IReadOnlyList<JobInfo>> _lastRuns = new();
    private readonly Dictionary<RunKey, Forecasted> _forecasts = new();
    private readonly HashSet<RunKey> _refused = new();
    private readonly Dictionary<RunKey, string> _notices = new();

    private record Forecasted(PuntForecastInfo? Forecast, DateTime At);

    public void Read(IReadOnlyList<WorkerReading> readings)
    {
        _readings = readings;
        foreach (var reading in readings.Where(r => r.Kind != WorkerReadingKind.Unreachable))
        {
            _lastRuns[reading.Name] = reading.Runs;
        }
        var runs = _lastRuns.Values.SelectMany(r => r).Select(RunKey.Of).ToHashSet();
        foreach (var gone in _forecasts.Keys.Where(k => !runs.Contains(k)).ToList())
        {
            _forecasts.Remove(gone);
        }
        foreach (var gone in _notices.Keys.Where(k => !runs.Contains(k)).ToList())
        {
            _notices.Remove(gone);
        }
        _refused.RemoveWhere(k => !runs.Contains(k));
    }

    /// <summary>The runs, not already being punted, whose forecast hasn't been asked or is older than <see cref="ForecastInterval"/>, in menu order.</summary>
    public IReadOnlyList<RunKey> ForecastsDue(DateTime now)
    {
        return _readings
            .SelectMany(r => r.Runs)
            .Where(j => !j.PuntRequested && j.Idempotent)
            .Select(RunKey.Of)
            .Where(k => !_forecasts.TryGetValue(k, out var f) || now - f.At >= ForecastInterval)
            .ToList();
    }

    /// <summary>A run's forecast, null when the server said it has no run to punt. One that no longer comes straight back undoes a refusal.</summary>
    public void Forecast(RunKey run, PuntForecastInfo? forecast, DateTime at)
    {
        _forecasts[run] = new Forecasted(forecast, at);
        if (forecast != null && forecast.Outcome != PuntOutcome.ComesBack)
        {
            _refused.Remove(run);
        }
    }

    /// <summary>The server's answer to a punt of the run; null when the job is gone.</summary>
    public void Punted(RunKey run, PuntResponse? response)
    {
        _notices.Remove(run);
        switch (response?.Status)
        {
            case PuntStatus.WouldComeBack:
                _refused.Add(run);
                break;
            case PuntStatus.Requested:
            case PuntStatus.AlreadyRequested:
                _refused.Remove(run);
                break;
            case PuntStatus.NotIdempotent:
                _notices[run] = "Not punted: the job isn't marked idempotent";
                break;
            default:
                // Stale, NotRunning or gone: the run ended before the click reached the server. Expected, but the person who clicked should know nothing was punted.
                _notices[run] = "Not punted: that run had already ended";
                break;
        }
    }

    /// <summary>A line shown under the run while it lasts, or until its next punt is answered: why a punt failed.</summary>
    public void Notice(RunKey run, string text)
    {
        _notices[run] = text;
    }

    public TrayMenu Menu()
    {
        var items = new List<TrayItem>();
        for (var i = 0; i < _readings.Count; i++)
        {
            var reading = _readings[i];
            if (i > 0)
            {
                items.Add(new TraySeparator());
            }
            items.Add(new TrayLabel(StatusLine(reading)));
            foreach (var job in reading.Runs)
            {
                var run = RunKey.Of(job);
                items.Add(new TrayLabel($"{JobLabel(job)}, started {job.StartedAt!.Value.ToLocalTime():HH:mm}"));
                items.Add(PuntItem(job, run));
                if (_notices.TryGetValue(run, out var notice))
                {
                    items.Add(new TrayLabel(notice));
                }
                items.Add(new TrayOpenJobItem("Open job page", job.Id));
            }
        }
        return new TrayMenu(IconOf(_readings), string.Join("\n", _readings.Select(StatusLine)), items);
    }

    private TrayItem PuntItem(JobInfo job, RunKey run)
    {
        if (!job.Idempotent)
        {
            return new TrayPuntItem("Can't be punted: not marked idempotent", false, run, false);
        }
        if (job.PuntRequested)
        {
            return new TrayPuntItem("Punting: the worker is stopping the run", false, run, false);
        }
        if (_refused.Contains(run))
        {
            return new TrayPuntItem("Punt anyway: it would come straight back here", true, run, true);
        }
        var forecast = _forecasts.TryGetValue(run, out var f) ? f.Forecast : null;
        var where = forecast?.Outcome switch
        {
            PuntOutcome.GoesElsewhere => $" (goes to {forecast.WorkerName ?? "another worker"})",
            PuntOutcome.ComesBack => " (would come straight back)",
            PuntOutcome.Waits => forecast.Draining ? " (waits: the fleet is draining)" : " (waits in the queue)",
            _ => ""
        };
        return new TrayPuntItem($"Punt{where}", true, run, false);
    }

    private static string JobLabel(JobInfo job)
    {
        return job.PipelineName ?? $"{job.ScriptPath} @ {job.Ref}";
    }

    private static string StatusLine(WorkerReading reading)
    {
        if (reading.Kind == WorkerReadingKind.Unreachable)
        {
            return $"{reading.Name}: can't reach the server ({reading.Error})";
        }
        if (reading.Kind == WorkerReadingKind.NoSuchWorker)
        {
            return $"{reading.Name}: the server has no worker of that name";
        }
        var status = reading.Status!;
        var paused = status.Mode == WorkerMode.Paused ? ", paused" : status.OffSchedule ? ", off schedule" : "";
        if (!status.IsConnected)
        {
            return $"{reading.Name}: not connected{paused}";
        }
        if (reading.Runs.Count > 0)
        {
            return $"{reading.Name}: running {(reading.Runs.Count == 1 ? "a job" : $"{reading.Runs.Count} jobs")}{paused}";
        }
        var held = status.EffectiveHold switch
        {
            WorkerHold.InUse when status.Mode == WorkerMode.PuntWhileInUse => ", takes no jobs, and gives up any it is running, while the machine is in use",
            WorkerHold.InUse => ", takes no jobs while the machine is in use",
            WorkerHold.Sleeping => ", going to sleep",
            WorkerHold.ShuttingDown => ", shutting down",
            _ => ""
        };
        return $"{reading.Name}: idle{paused}{held}";
    }

    private static TrayIconState IconOf(IReadOnlyList<WorkerReading> readings)
    {
        if (readings.Any(r => r.Runs.Count > 0))
        {
            return TrayIconState.Running;
        }
        if (readings.Any(r => r.Kind != WorkerReadingKind.Found || !r.Status!.IsConnected))
        {
            return TrayIconState.Problem;
        }
        if (readings.Any(r => r.Status!.Mode == WorkerMode.Paused || r.Status.OffSchedule || r.Status.EffectiveHold != null))
        {
            return TrayIconState.Held;
        }
        return TrayIconState.Idle;
    }
}
