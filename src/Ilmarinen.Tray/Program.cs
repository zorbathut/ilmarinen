using Avalonia.Controls;
using Avalonia;
using System.Collections.Generic;
using System;

namespace Ilmarinen.Tray;

public static class Program
{
    private const string Usage = "usage: ilmarinen-tray --server <public server URL> --worker <worker name> [--worker <worker name>]...";

    public static int Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        if (ParseArgs(args) is not { } options)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        return AppBuilder.Configure(() => new TrayApp(options))
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Null, having said why on stderr, for arguments it can't use.</summary>
    private static TrayOptions? ParseArgs(string[] args)
    {
        Uri? server = null;
        var workers = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"{args[i]} needs a value.");
                return null;
            }
            var value = args[++i];
            switch (args[i - 1])
            {
                case "--server":
                    if (server != null)
                    {
                        Console.Error.WriteLine("--server given twice.");
                        return null;
                    }
                    if (!Uri.TryCreate(value, UriKind.Absolute, out server) || server.Scheme is not ("http" or "https"))
                    {
                        Console.Error.WriteLine($"--server must be an absolute http:// or https:// URL, not '{value}'.");
                        return null;
                    }
                    break;
                case "--worker":
                    if (workers.Contains(value))
                    {
                        Console.Error.WriteLine($"--worker {value} given twice.");
                        return null;
                    }
                    workers.Add(value);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option '{args[i - 1]}'.");
                    return null;
            }
        }
        if (server == null || workers.Count == 0)
        {
            Console.Error.WriteLine("Both --server and at least one --worker are required.");
            return null;
        }
        return new TrayOptions(server, workers);
    }
}

public record TrayOptions(Uri Server, IReadOnlyList<string> Workers);
