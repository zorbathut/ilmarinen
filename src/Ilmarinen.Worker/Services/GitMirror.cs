using Ilmarinen.Protocol;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System;

namespace Ilmarinen.Worker.Services;

/// <summary>
/// A bare mirror of each repository the worker builds, kept under the workspace root so that each job fetches only what changed and job checkouts can be cloned from it locally.
///
/// Everything here that talks to the remote runs the git command line (<see cref="GitCli.RunRemote"/>), so a stall fails it and a cancel stops it; libgit2 only reads the mirror once it's here. See CLAUDE.md "Distributed Execution".
///
/// Nothing here locks: whoever uses a mirror marks it in use first (<see cref="WorkspaceManager.UseMirror"/>), or it can be deleted under them.
/// </summary>
public static class GitMirror
{
    /// <summary>
    /// Lives inside the workspace root so it persists with the workspace volume and shares its filesystem, which the hardlinked local clones need. Workspace names can't start with a dot, so this can't collide with one.
    /// </summary>
    public const string MirrorsDirectory = ".mirrors";

    /// <summary>Where a mirror's own git config says which repository it is of: its directory name is a hash.</summary>
    private const string RepositorySetting = "ilmarinen.repository";

    private static readonly Regex MirrorName = new(@"^(?<id>[0-9a-f]{16})\.git(?<unfinished>\.(tmp|old)-.+)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The mirror is never repacked or garbage-collected (a repack could drop objects a job's hardlinked clone is reading), so every fetch that brings something new adds a pack, and nothing ever drops force-pushed-away objects. Past this many packs the mirror is rebuilt from scratch instead of fetched into, once there is room for a second copy of it.
    /// </summary>
    private const int MaxPacks = 64;

    /// <summary>How long a transfer with the remote may go without a byte before it fails. The remote's upload-pack sends progress, or keepalives, every few seconds while it prepares even a big pack, so silence this long means a dead connection.</summary>
    private static readonly TimeSpan StallTime = TimeSpan.FromSeconds(60);

    private static readonly string[] MirrorRefSpecs =
    [
        "+refs/heads/*:refs/heads/*",
        "+refs/tags/*:refs/tags/*",
    ];

    public static string PathFor(string workspaceRoot, string repoUrl)
    {
        return PathForId(workspaceRoot, MirrorId.Of(repoUrl));
    }

    public static string PathForId(string workspaceRoot, string id)
    {
        return Path.Combine(workspaceRoot, MirrorsDirectory, $"{id}.git");
    }

    /// <summary>The ids of the mirrors there are, complete ones only.</summary>
    public static IReadOnlyList<string> List(string workspaceRoot)
    {
        return Entries(workspaceRoot)
            .Select(path => MirrorName.Match(Path.GetFileName(path)))
            .Where(match => match.Success && !match.Groups["unfinished"].Success)
            .Select(match => match.Groups["id"].Value)
            .ToList();
    }

    /// <summary>The half-built and swapped-out mirrors that interrupted rebuilds left, each with the id of the mirror it was for. A rebuild under way has some too.</summary>
    public static IReadOnlyList<(string Id, string Path)> Leftovers(string workspaceRoot)
    {
        return Entries(workspaceRoot)
            .Select(path => (Path: path, Match: MirrorName.Match(Path.GetFileName(path))))
            .Where(entry => entry.Match.Success && entry.Match.Groups["unfinished"].Success)
            .Select(entry => (entry.Match.Groups["id"].Value, entry.Path))
            .ToList();
    }

    /// <summary>The repository the mirror at <paramref name="mirrorPath"/> is of (<see cref="MirrorId.RepositoryName"/>), or null if it doesn't say.</summary>
    public static string? RepositoryOf(string mirrorPath)
    {
        using var repo = new Repository(mirrorPath);
        if (repo.Config.Get<string>(RepositorySetting, ConfigurationLevel.Local)?.Value is { } name)
        {
            return name;
        }

        // Older versions didn't record it but configured an origin, with whatever credentials were in the URL
        return repo.Network.Remotes["origin"]?.Url is { } origin ? MirrorId.RepositoryName(origin) : null;
    }

    /// <summary>
    /// Brings the mirror of <paramref name="repoUrl"/> up to date with the remote and returns its path. A missing mirror is built afresh, and so is an overgrown one if there is room: the old one stays until the new one is complete, so without it the job would run out of disk, and so would every retry. One the fetch fails on is rebuilt only if the remote answers and the mirror then fails its own check (<see cref="Verify"/>): otherwise the remote or the link to it is the problem, and a rebuild would only fetch everything over it again.
    /// </summary>
    /// <param name="roomBytes">The disk space the mirror may take, beyond what the rest of the job needs; null if it isn't known, which counts as enough.</param>
    /// <exception cref="GitCommandException">Thrown if the fetch fails and the mirror isn't to blame.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> was cancelled.</exception>
    public static string Sync(string workspaceRoot, string repoUrl, string? gitToken, long? roomBytes, ILogger logger, CancellationToken cancellationToken)
    {
        var path = PathFor(workspaceRoot, repoUrl);
        if (!Directory.Exists(path))
        {
            logger.LogInformation("Creating a mirror of {RepoUrl}", repoUrl);
            Rebuild(workspaceRoot, repoUrl, gitToken, roomBytes, cancellationToken);
            return path;
        }

        var packs = CountPacks(path);
        if (packs > MaxPacks)
        {
            var size = SizeOf(path);
            if (roomBytes == null || size <= roomBytes)
            {
                logger.LogInformation("The mirror of {RepoUrl} has {Packs} packs; rebuilding it", repoUrl, packs);
                Rebuild(workspaceRoot, repoUrl, gitToken, roomBytes, cancellationToken);
                return path;
            }
            logger.LogInformation("The mirror of {RepoUrl} has {Packs} packs, but there isn't room to rebuild its {Size:N0} bytes beside it; fetching into it as it is", repoUrl, packs, size);
        }

        ClearInterruptedFetch(path);
        try
        {
            Fetch(path, repoUrl, gitToken, cancellationToken);
        }
        catch (GitCommandException ex)
        {
            // Asked first because it's cheap, and stops when cancelled; the check that follows reads every object, and can't be
            if (!RemoteAnswers(path, repoUrl, gitToken, cancellationToken))
            {
                throw;
            }

            try
            {
                Verify(path, ex);
            }
            catch (MirrorDamagedException damage)
            {
                logger.LogWarning(damage, "Fetching into the mirror of {RepoUrl} failed, and the mirror is damaged; rebuilding it", repoUrl);
                Rebuild(workspaceRoot, repoUrl, gitToken, roomBytes, cancellationToken);
                return path;
            }

            throw;
        }

        try
        {
            RecordRepository(path, repoUrl);
        }
        catch (LibGit2SharpException ex)
        {
            // Only a name to show, so not worth failing the job for; damage worth a rebuild shows when the job reads the mirror
            logger.LogWarning(ex, "Could not record in the mirror of {RepoUrl} which repository it is of", MirrorId.RepositoryName(repoUrl));
        }
        return path;
    }

    /// <summary>
    /// Replaces the mirror of <paramref name="repoUrl"/> with a fresh one from the remote. The new mirror is built beside the old one and swapped in only once it is complete, so a failure leaves the old mirror as it was. Without room for both, the old one is deleted first: otherwise a damaged mirror would run the job out of disk, and stay to do the same to every retry.
    /// </summary>
    /// <param name="roomBytes">As for <see cref="Sync"/>.</param>
    /// <exception cref="GitCommandException">Thrown if the remote can't be fetched.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="cancellationToken"/> was cancelled.</exception>
    public static void Rebuild(string workspaceRoot, string repoUrl, string? gitToken, long? roomBytes, CancellationToken cancellationToken)
    {
        var path = PathFor(workspaceRoot, repoUrl);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        foreach (var (_, leftover) in Leftovers(workspaceRoot).Where(l => l.Id == MirrorId.Of(repoUrl)))
        {
            DirectoryTree.Delete(leftover);
        }

        if (Directory.Exists(path) && SizeOf(path) > roomBytes)
        {
            DirectoryTree.Delete(path);
        }

        var building = $"{path}.tmp-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(building);
            // SHA-1 and files refs, which are what libgit2 can read: the host's config could otherwise choose sha256 or reftable, but GitCli ignores it, and the object format is spelled out anyway
            GitCli.Run(building, "init", "--quiet", "--bare", "--object-format=sha1");
            // The default branch asked first, so a remote that fails to say doesn't throw away a whole fetch
            var defaultBranch = DefaultBranch(building, repoUrl, gitToken, cancellationToken);
            Fetch(building, repoUrl, gitToken, cancellationToken);
            PointHeadAt(building, defaultBranch);
            RecordRepository(building, repoUrl);
        }
        catch (Exception ex)
        {
            try
            {
                DirectoryTree.Delete(building);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(ex, cleanup);
            }

            throw;
        }

        if (Directory.Exists(path))
        {
            var old = $"{path}.old-{Guid.NewGuid():N}";
            Directory.Move(path, old);
            Directory.Move(building, path);
            DirectoryTree.Delete(old);
        }
        else
        {
            Directory.Move(building, path);
        }
    }

    /// <summary>
    /// Whether <paramref name="ex"/>, thrown while reading the mirror's own objects, means the mirror is damaged. Anything libgit2 fails at there is, except being handed a malformed ref name, and so is a mirror that failed <see cref="Verify"/>.
    /// </summary>
    public static bool IsDamage(Exception ex)
    {
        return ex is MirrorDamagedException || ex is LibGit2SharpException and not InvalidSpecificationException and not AmbiguousSpecificationException;
    }

    /// <summary>
    /// Checks every object in the mirror, throwing <see cref="MirrorDamagedException"/> (wrapping <paramref name="failure"/>, what prompted the check) if any is missing or corrupt. Costs seconds on a large repository, so it's for diagnosing a failure, not for every job.
    /// </summary>
    public static void Verify(string mirrorPath, Exception failure)
    {
        try
        {
            GitCli.Run(mirrorPath, "fsck", "--no-dangling", "--no-progress");
        }
        catch (GitCommandException check)
        {
            throw new MirrorDamagedException($"The mirror at '{mirrorPath}' is damaged: {check.Message}", failure);
        }
    }

    /// <summary>
    /// Finds the commit <paramref name="gitRef"/> names in the mirror: a commit SHA, tag or branch, in any spelling a clone of the repository accepts (<c>origin/x</c>, <c>refs/remotes/origin/x</c>).
    /// Throws <see cref="InvalidOperationException"/> if nothing matches or if it names a commit no branch or tag reaches, and <see cref="LibGit2SharpException"/> if the ref exists but its commit can't be read.
    /// </summary>
    public static Commit Resolve(Repository mirror, string gitRef)
    {
        // The mirror keeps the remote's branches as its own, so the remote-tracking spellings map onto them
        var name = gitRef;
        if (name.StartsWith("refs/remotes/origin/", StringComparison.Ordinal))
        {
            name = "refs/heads/" + name["refs/remotes/origin/".Length..];
        }
        else if (name.StartsWith("origin/", StringComparison.Ordinal))
        {
            name = name["origin/".Length..];
        }

        var target = mirror.Lookup(name);
        if (target == null)
        {
            // A ref that exists but leads nowhere means the mirror can't read its own objects
            var existing = new[] { name, $"refs/heads/{name}", $"refs/tags/{name}" }.FirstOrDefault(candidate => candidate.StartsWith("refs/", StringComparison.Ordinal) && mirror.Refs[candidate] != null);
            if (existing != null)
            {
                throw new LibGit2SharpException($"The mirror has '{existing}' but can't read the commit it points at.");
            }

            throw new InvalidOperationException($"Could not find ref '{gitRef}' in the repository as a commit, tag or branch.");
        }

        var commit = target as Commit ?? target.Peel<Commit>();
        if (commit.Sha.StartsWith(name, StringComparison.OrdinalIgnoreCase) && !IsReachable(mirror, commit))
        {
            // A persistent workspace fetches from the mirror, and a fetch only carries what the refs reach
            throw new InvalidOperationException($"Commit '{commit.Sha}' is not on any branch or tag of the repository.");
        }

        return commit;
    }

    private static bool IsReachable(Repository mirror, Commit commit)
    {
        // Branches first: a pinned commit is nearly always on one, which ends the search early
        var refs = mirror.Refs.Where(r => r.IsLocalBranch).Concat(mirror.Refs.Where(r => r.IsTag));
        foreach (var reference in refs)
        {
            var tip = reference.ResolveToDirectReference()?.Target?.Peel<Commit>();
            if (tip != null && (tip.Id == commit.Id || mirror.ObjectDatabase.FindMergeBase(tip, commit)?.Id == commit.Id))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fetches the remote's branches and tags into the mirror as its own, following forced moves and deletions. By URL, the job's own spelling of it; the <c>origin</c> remote older versions configured in the mirror is left as it is, unread.
    /// </summary>
    private static void Fetch(string mirrorPath, string repoUrl, string? gitToken, CancellationToken cancellationToken)
    {
        // "--": the URL is whatever the job's submitter typed, and git must never read it as an option. unpackLimit=1 keeps every fetch a pack rather than loose objects, which is what MaxPacks counts; --progress keeps bytes flowing while the remote prepares a big pack, so the stall check doesn't mistake that for silence
        GitCli.RunRemote(mirrorPath, Credential(repoUrl, gitToken), StallTime, cancellationToken, ["-c", "fetch.unpackLimit=1", "fetch", "--progress", "--prune", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head", "--", repoUrl, .. MirrorRefSpecs]);
    }

    /// <summary>The branch the remote's HEAD names, if it says.</summary>
    private static string? DefaultBranch(string mirrorPath, string repoUrl, string? gitToken, CancellationToken cancellationToken)
    {
        // "ref: refs/heads/main<TAB>HEAD", when the remote says
        var listing = GitCli.RunRemote(mirrorPath, Credential(repoUrl, gitToken), StallTime, cancellationToken, "ls-remote", "--symref", "--", repoUrl, "HEAD");
        return listing.Split('\n')
            .Where(line => line.StartsWith("ref: ", StringComparison.Ordinal) && line.EndsWith("\tHEAD", StringComparison.Ordinal))
            .Select(line => line["ref: ".Length..^"\tHEAD".Length])
            .FirstOrDefault();
    }

    /// <summary>
    /// A new mirror's HEAD names git's default branch; pointing it at the remote's lets clones of the mirror get <c>origin/HEAD</c> and the default branch an ordinary clone has.
    /// </summary>
    private static void PointHeadAt(string mirrorPath, string? defaultBranch)
    {
        using var repo = new Repository(mirrorPath);
        if (defaultBranch != null && repo.Refs[defaultBranch] != null)
        {
            repo.Refs.UpdateTarget("HEAD", defaultBranch);
        }
    }

    /// <summary>
    /// Whether the remote lists its refs. When it doesn't, the fetch failed on the remote's side (unreachable, refusing the credentials, gone, or the link to it dead), so the caller's own error is the one to report.
    /// </summary>
    private static bool RemoteAnswers(string mirrorPath, string repoUrl, string? gitToken, CancellationToken cancellationToken)
    {
        try
        {
            GitCli.RunRemote(mirrorPath, Credential(repoUrl, gitToken), StallTime, cancellationToken, "ls-remote", "--", repoUrl, "HEAD");
            return true;
        }
        catch (GitCommandException)
        {
            // The answer to the question: it doesn't.
            return false;
        }
    }

    private static GitCredential? Credential(string repoUrl, string? gitToken)
    {
        if (string.IsNullOrEmpty(gitToken))
        {
            return null;
        }

        return new GitCredential(repoUrl, gitToken);
    }

    private static void RecordRepository(string mirrorPath, string repoUrl)
    {
        if (MirrorId.RepositoryName(repoUrl) is not { } name)
        {
            return;
        }

        using var repo = new Repository(mirrorPath);
        if (repo.Config.Get<string>(RepositorySetting, ConfigurationLevel.Local)?.Value != name)
        {
            repo.Config.Set(RepositorySetting, name, ConfigurationLevel.Local);
        }
    }

    private static string[] Entries(string workspaceRoot)
    {
        var directory = Path.Combine(workspaceRoot, MirrorsDirectory);
        return Directory.Exists(directory) ? Directory.GetDirectories(directory) : [];
    }

    private static long SizeOf(string mirrorPath)
    {
        return new DirectoryInfo(mirrorPath).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
    }

    private static int CountPacks(string path)
    {
        var packDir = Path.Combine(path, "objects", "pack");
        if (!Directory.Exists(packDir))
        {
            return 0;
        }

        return Directory.GetFiles(packDir, "*.pack").Length;
    }

    /// <summary>
    /// Removes what a fetch that was killed (cancelled, or stalled) leaves in the mirror: lock files that would fail the next fetch, and a half-received pack that nothing else would ever delete. Only one job at a time uses a worker's mirror, so any there now are leftovers.
    /// </summary>
    private static void ClearInterruptedFetch(string mirrorPath)
    {
        var leftovers = Directory.GetFiles(mirrorPath, "*.lock");
        var refs = Path.Combine(mirrorPath, "refs");
        if (Directory.Exists(refs))
        {
            leftovers = [.. leftovers, .. Directory.GetFiles(refs, "*.lock", SearchOption.AllDirectories)];
        }

        var packDir = Path.Combine(mirrorPath, "objects", "pack");
        if (Directory.Exists(packDir))
        {
            leftovers = [.. leftovers, .. Directory.GetFiles(packDir, "tmp_*")];
        }

        foreach (var leftover in leftovers)
        {
            File.Delete(leftover);
        }
    }
}
