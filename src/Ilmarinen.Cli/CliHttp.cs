using System.Net.Http;
using System;

namespace Ilmarinen.Cli;

/// <summary>The CLI's HTTP clients, which name the CLI to the server, so the job-log lines it causes (a cancel, a punt) say where they came from.</summary>
public static class CliHttp
{
    public const string UserAgent = "ilmarinen-cli";

    public static HttpClient Create(Uri? baseAddress = null)
    {
        var http = new HttpClient { BaseAddress = baseAddress };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return http;
    }
}
