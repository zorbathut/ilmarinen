using System.Security.Cryptography;
using System.Text;
using System;

namespace Ilmarinen.Protocol;

/// <summary>
/// Which git mirror a repository URL maps to. Part of the worker protocol: the worker names its mirrors by it and the server works out from it which mirror a queued job needs, so changing the mapping makes the two disagree until every worker has updated.
/// </summary>
public static class MirrorId
{
    /// <summary>The id of the mirror a worker keeps of <paramref name="repoUrl"/>: a hash, the same for every spelling of one repository.</summary>
    public static string Of(string repoUrl)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RepositoryKey(repoUrl))))[..16].ToLowerInvariant();
    }

    /// <summary>
    /// Identifies the repository a URL names: user info, scheme, a trailing slash or <c>.git</c> and the host's case don't matter, so spellings of one repository share a mirror, while paths differing in case are different repositories, and so are HTTP servers on different ports of one host.
    /// </summary>
    public static string RepositoryKey(string url)
    {
        return Parse(url).Key;
    }

    /// <summary>The repository a URL names, fit to show and store: <see cref="RepositoryKey"/>, or null when the URL isn't understood well enough to be sure no credentials are left in it.</summary>
    public static string? RepositoryName(string url)
    {
        var (key, safe) = Parse(url);
        return safe ? key : null;
    }

    private static (string Key, bool Safe) Parse(string url)
    {
        url = url.Trim().TrimEnd('/');
        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^4];
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !uri.IsFile && uri.Host.Length > 0)
        {
            // Only HTTP's port tells servers apart: an SSH port is another way in to the same host's repositories
            var port = (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !uri.IsDefaultPort ? $":{uri.Port}" : "";
            return ($"{uri.Host.ToLowerInvariant()}{port}{uri.AbsolutePath}", true);
        }

        // scp-style `user@host:path`
        var colon = url.IndexOf(':');
        var at = url.IndexOf('@');
        if (colon > 0 && !url.Contains("://") && at < colon)
        {
            var host = url[(at + 1)..colon].ToLowerInvariant();
            return ($"{host}/{url[(colon + 1)..].TrimStart('/')}", !host.Contains('@'));
        }

        return (url, uri is { IsFile: true, UserInfo.Length: 0 });
    }
}
