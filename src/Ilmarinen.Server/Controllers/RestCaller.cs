using Microsoft.AspNetCore.Http;
using System.Text;

namespace Ilmarinen.Server.Controllers;

/// <summary>
/// Says where a REST request came from, for the job-log lines written about what it did ("Cancelled from the REST API ..."). A caller names itself by its User-Agent, which the server can't verify, so it is quoted as the caller's claim and never treated as identity. Every REST endpoint that passes a <c>by</c> to the scheduler builds it here.
/// </summary>
public static class RestCaller
{
    /// <summary>The most of a User-Agent quoted, so a caller can't fill a job's log with it.</summary>
    public const int UserAgentQuotedLength = 100;

    public static string Describe(HttpRequest request)
    {
        return Describe(request.Headers.UserAgent.ToString());
    }

    public static string Describe(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return "from the REST API";
        }

        var quoted = new StringBuilder();
        foreach (var c in userAgent.Trim())
        {
            if (quoted.Length == UserAgentQuotedLength)
            {
                quoted.Append('…');
                break;
            }
            // Printable ASCII only, which is all Kestrel lets into a header anyway: nothing that breaks or reorders the line, and no quote of the caller's own, which would make its claim read as the server's words.
            quoted.Append(c is < ' ' or > '~' or '"' ? '?' : c);
        }
        return $"from the REST API (\"{quoted}\")";
    }
}
