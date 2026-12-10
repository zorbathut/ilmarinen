using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia;
using Ilmarinen.TrayClient;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Tray;

/// <summary>An app with no window: the tray icon, polling the server for its workers and punting their runs on request. Everything runs on the UI thread, so the state needs no locking; menu clicks are posted to it.</summary>
public class TrayApp : Application
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly TrayOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly TrayApi _api;
    private readonly TrayState _state = new();
    private readonly Dictionary<string, string> _lastProblem = new();
    private readonly Dictionary<TrayIconState, WindowIcon> _icons = new();
    private readonly NativeMenu _menu = new();
    private TrayIcon _icon = null!;
    private TrayMenu? _shown;
    private readonly SemaphoreSlim _pollNow = new(0);

    public TrayApp(TrayOptions options)
    {
        _options = options;
        _loggerFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }));
        _logger = _loggerFactory.CreateLogger("ilmarinen-tray");
        var http = new HttpClient { Timeout = RequestTimeout };
        // Names the tray to the server, so the punts it asks for say where they came from in the job's log.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ilmarinen-tray");
        _api = new TrayApi(http, options.Server);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += (_, _) => _loggerFactory.Dispose();
        }

        _icons[TrayIconState.Idle] = Dot(0x9E9E9E);
        _icons[TrayIconState.Held] = Dot(0x3B82F6);
        _icons[TrayIconState.Problem] = Dot(0xE53935);
        _icons[TrayIconState.Running] = Dot(0x43A047);
        _icon = new TrayIcon { Icon = _icons[TrayIconState.Problem], ToolTipText = "Ilmarinen: asking the server", Menu = _menu, IsVisible = true };
        TrayIcon.SetIcons(this, new TrayIcons { _icon });
        Show();

        _ = PollLoopAsync();
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The one poller: a punt wakes it rather than polling itself, so readings are applied in the order they were taken.</summary>
    private async Task PollLoopAsync()
    {
        try
        {
            while (true)
            {
                await PollAsync();
                await _pollNow.WaitAsync(PollInterval);
                // Several wakes while it polled need only the one poll.
                while (_pollNow.Wait(0))
                {
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "The tray stopped polling");
            ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!).Shutdown(1);
        }
    }

    private async Task PollAsync()
    {
        var readings = new List<WorkerReading>();
        foreach (var name in _options.Workers)
        {
            var reading = await _api.ReadWorkerAsync(name, CancellationToken.None);
            LogIfChanged(reading);
            readings.Add(reading);
        }
        _state.Read(readings);

        foreach (var run in _state.ForecastsDue(DateTime.UtcNow))
        {
            try
            {
                _state.Forecast(run, await _api.ForecastPuntAsync(run.JobId, CancellationToken.None), DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // The item reads plain "Punt" until the next try, an interval on.
                _logger.LogWarning("Couldn't ask where job {JobId} would go if punted: {Error}", run.JobId, TrayApi.Describe(ex));
                _state.Forecast(run, null, DateTime.UtcNow);
            }
        }
        Show();
    }

    private async Task PuntAsync(TrayPuntItem item)
    {
        try
        {
            var response = await _api.PuntAsync(item.Run, item.Force, CancellationToken.None);
            _logger.LogInformation("Punt of job {JobId}{Anyway}: {Status}", item.Run.JobId, item.Force ? " (anyway)" : "", response?.Status.ToString() ?? "the job is gone");
            _state.Punted(item.Run, response);
        }
        catch (Exception ex)
        {
            // Everything, not just a failed request: this runs from a click, where an exception would go unlogged.
            _logger.LogError(ex, "Punt of job {JobId} failed", item.Run.JobId);
            _state.Notice(item.Run, $"The punt failed: {TrayApi.Describe(ex)}");
        }
        Show();
        _pollNow.Release();
    }

    private void OpenJob(TrayOpenJobItem item)
    {
        var url = _api.JobPage(item.JobId).AbsoluteUri;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            _logger.LogError("Couldn't open {Url} in a browser: {Error}", url, TrayApi.Describe(ex));
        }
    }

    /// <summary>Logs a worker's reading only when what's wrong with it changes, rather than every poll.</summary>
    private void LogIfChanged(WorkerReading reading)
    {
        var problem = reading.Kind switch
        {
            WorkerReadingKind.Unreachable => $"can't reach the server: {reading.Error}",
            WorkerReadingKind.NoSuchWorker => "the server has no worker of that name",
            _ => ""
        };
        if (_lastProblem.TryGetValue(reading.Name, out var last) && last == problem)
        {
            return;
        }
        _lastProblem[reading.Name] = problem;
        if (problem != "")
        {
            _logger.LogWarning("Worker {Worker}: {Problem}", reading.Name, problem);
        }
        else if (last != null)
        {
            _logger.LogInformation("Worker {Worker}: the server answers again", reading.Name);
        }
    }

    /// <summary>Rebuilds the menu, only when it has changed: KDE redraws an open menu each time it is told it changed.</summary>
    private void Show()
    {
        var menu = _state.Menu();
        if (menu.Equals(_shown))
        {
            return;
        }
        _shown = menu;

        _icon.Icon = _icons[menu.Icon];
        _icon.ToolTipText = menu.Tooltip == "" ? "Ilmarinen" : menu.Tooltip;
        _menu.Items.Clear();
        foreach (var item in menu.Items)
        {
            _menu.Items.Add(ToNative(item));
        }
        _menu.Items.Add(new NativeMenuItemSeparator());
        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!).Shutdown();
        _menu.Items.Add(quit);
    }

    private NativeMenuItemBase ToNative(TrayItem item)
    {
        switch (item)
        {
            case TrayLabel label:
                return new NativeMenuItem(label.Text) { IsEnabled = false };
            case TraySeparator:
                return new NativeMenuItemSeparator();
            case TrayPuntItem punt:
                var puntItem = new NativeMenuItem(punt.Text) { IsEnabled = punt.Enabled };
                puntItem.Click += (_, _) => Dispatcher.UIThread.Post(() => _ = PuntAsync(punt));
                return puntItem;
            case TrayOpenJobItem open:
                var openItem = new NativeMenuItem(open.Text);
                openItem.Click += (_, _) => Dispatcher.UIThread.Post(() => OpenJob(open));
                return openItem;
            default:
                throw new ArgumentException($"No menu item for {item.GetType().Name}", nameof(item));
        }
    }

    /// <summary>A filled circle of the colour, drawn here so the app ships no image files.</summary>
    private static WindowIcon Dot(int rgb)
    {
        const int size = 32;
        var center = (size - 1) / 2.0;
        var radius = size / 2.0 - 2;
        var pixels = new int[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var distance = Math.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                var coverage = Math.Clamp(radius + 0.5 - distance, 0, 1);
                // Premultiplied BGRA, which a little-endian int holds as 0xAARRGGBB.
                var a = (int)(255 * coverage);
                var r = (int)(((rgb >> 16) & 0xFF) * coverage);
                var g = (int)(((rgb >> 8) & 0xFF) * coverage);
                var b = (int)((rgb & 0xFF) * coverage);
                pixels[y * size + x] = (a << 24) | (r << 16) | (g << 8) | b;
            }
        }

        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var frame = bitmap.Lock())
        {
            for (var y = 0; y < size; y++)
            {
                Marshal.Copy(pixels, y * size, frame.Address + y * frame.RowBytes, size);
            }
        }
        return new WindowIcon(bitmap);
    }
}
