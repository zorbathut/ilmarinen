using Ilmarinen.Models;
using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Worker.Services;

public class WorkspaceManager
{
    // Where a workspace being deleted is moved first; dot-named, so listings skip it, and no workspace can be named so (WorkspaceConfig.IsValidName refuses a leading dot), so the sweep never takes one.
    private const string DeletingPrefix = ".deleting-";

    /// <summary>
    /// Long enough to walk any real workspace; a find still running past it is stuck (on a dead mount, say) and would hold up every later measurement.
    /// </summary>
    private static readonly TimeSpan MeasureTimeout = TimeSpan.FromMinutes(10);

    private readonly WorkerConfig _config;
    private readonly ILogger<WorkspaceManager> _logger;
    private string? _activeWorkspace;

    // The mirror the current job is fetching into or checking out from, by id.
    private string? _activeMirror;

    // Trees moved aside that a delete is still deleting, which the sweep leaves to it.
    private readonly HashSet<string> _deleting = new();
    private readonly object _lock = new();

    // Paths whose last measurement failed, so a failure that persists warns once rather than on every pass. Only the measuring loop touches it.
    private readonly HashSet<string> _unmeasurable = new();

    // The latest measurement's sizes, for choosing what to delete to make room.
    private volatile IReadOnlyDictionary<string, long?> _lastSizes = new Dictionary<string, long?>();
    private volatile IReadOnlyDictionary<string, MirrorSize?> _lastMirrorSizes = new Dictionary<string, MirrorSize?>();

    /// <summary>Raised for every workspace or git mirror deleted, once no job can reach it any more.</summary>
    public event Action<WorkspaceDeletionRecord>? Deleted;

    public WorkspaceManager(WorkerConfig config, ILogger<WorkspaceManager> logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Lists persistent workspaces with their full local paths and last use (filters out GUID-named job dirs and dot-named worker state such as the git mirrors).
    /// </summary>
    public List<WorkspaceInfo> DiscoverWorkspaces()
    {
        var workspacePath = _config.WorkspacePath;
        if (!Directory.Exists(workspacePath))
            return [];

        return Directory.GetDirectories(workspacePath)
            .Where(dir => !Guid.TryParse(Path.GetFileName(dir), out _) && !Path.GetFileName(dir).StartsWith('.'))
            .Select(dir => new WorkspaceInfo
            {
                Name = Path.GetFileName(dir),
                Path = Path.GetFullPath(dir),
                LastUsed = Directory.GetLastWriteTimeUtc(dir)
            })
            .ToList();
    }

    /// <summary>
    /// Lists the git mirrors. A mirror counts as used no earlier than any workspace cloned from it, whatever its own time stamp says (one from before mirrors were stamped, or left by a worker that was killed, says too little): the workspaces hold its files too, so deleting it before them would free next to nothing, and the next fetch would take the space twice.
    /// </summary>
    public IReadOnlyList<MirrorInfo> DiscoverMirrors()
    {
        var ids = GitMirror.List(_config.WorkspacePath);
        if (ids.Count == 0)
        {
            return [];
        }

        var clones = DiscoverWorkspaces()
            .Select(w => (w.LastUsed, Origin: ReadRepository(w.Path, () =>
            {
                using var repo = new Repository(w.Path);
                return repo.Network.Remotes["origin"]?.Url;
            })))
            .Where(w => w.Origin != null)
            .ToLookup(w => MirrorId.Of(w.Origin!), w => w);

        return ids.Select(id =>
        {
            var path = GitMirror.PathForId(_config.WorkspacePath, id);
            var ownUse = new DateTimeOffset(Directory.GetLastWriteTimeUtc(path));
            return new MirrorInfo
            {
                Id = id,
                Repository = ReadRepository(path, () => GitMirror.RepositoryOf(path)) ?? clones[id].Select(c => MirrorId.RepositoryName(c.Origin!)).FirstOrDefault(name => name != null),
                LastUsed = clones[id].Select(c => c.LastUsed).Append(ownUse).Max()
            };
        }).ToList();
    }

    /// <summary>What <paramref name="read"/> finds in the repository at <paramref name="path"/>; null if it can't be opened, as one being deleted, or broken by a step, can't. Listing goes on without it.</summary>
    private string? ReadRepository(string path, Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (LibGit2SharpException ex)
        {
            _logger.LogDebug(ex, "Could not read the repository at {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Measures the disk space each workspace would free if deleted, and the space the git mirrors take.
    /// </summary>
    public async Task<WorkspaceUsageReport> MeasureUsageAsync(CancellationToken cancellationToken)
    {
        var sizes = new Dictionary<string, long?>();
        foreach (var workspace in DiscoverWorkspaces())
        {
            var usage = await MeasureAsync(workspace.Path, cancellationToken);

            // Deleted while it was being walked: find saw nothing, which is no measurement of anything
            if (Directory.Exists(workspace.Path))
            {
                sizes[workspace.Name] = usage?.FreedBytes;
            }
        }

        var mirrorSizes = new Dictionary<string, MirrorSize?>();
        foreach (var id in GitMirror.List(_config.WorkspacePath))
        {
            var path = GitMirror.PathForId(_config.WorkspacePath, id);
            var usage = await MeasureAsync(path, cancellationToken);
            if (Directory.Exists(path))
            {
                mirrorSizes[id] = usage is { } size ? new MirrorSize { TotalBytes = size.TotalBytes, FreedBytes = size.FreedBytes } : null;
            }
        }

        // Walked again as a whole: it may also hold what interrupted rebuilds left
        var mirrors = Path.Combine(_config.WorkspacePath, GitMirror.MirrorsDirectory);
        long? mirrorsSize = Directory.Exists(mirrors) ? (await MeasureAsync(mirrors, cancellationToken))?.TotalBytes : 0;

        _lastSizes = sizes;
        _lastMirrorSizes = mirrorSizes;
        return new WorkspaceUsageReport { WorkspaceSizes = sizes, MirrorsSizeBytes = mirrorsSize, MirrorSizes = mirrorSizes };
    }

    /// <summary>The workspaces and git mirrors that could be deleted to make room, each with the space it was last measured to free; all but <paramref name="keepWorkspace"/> and the mirror <paramref name="keepMirror"/>.</summary>
    public IReadOnlyList<RoomCandidate> RoomCandidates(string? keepWorkspace, string keepMirror)
    {
        var sizes = _lastSizes;
        var mirrorSizes = _lastMirrorSizes;
        var workspaces = DiscoverWorkspaces()
            .Where(w => w.Name != keepWorkspace)
            .Select(w => new RoomCandidate(RoomKind.Workspace, w.Name, w.LastUsed, sizes.GetValueOrDefault(w.Name)));
        var mirrors = DiscoverMirrors()
            .Where(m => m.Id != keepMirror)
            .Select(m => new RoomCandidate(RoomKind.Mirror, m.Id, m.LastUsed, mirrorSizes.GetValueOrDefault(m.Id)?.FreedBytes) { Label = m.Repository ?? m.Id });
        return workspaces.Concat(mirrors).ToList();
    }

    /// <summary>
    /// Tracks which workspace the current job is using.
    /// </summary>
    public void SetActiveWorkspace(string name)
    {
        lock (_lock)
        {
            _activeWorkspace = name;
        }
    }

    /// <summary>
    /// Ends the current job's use of its workspace: if the job got as far as creating it, this becomes its last use, and it may be deleted again.
    /// </summary>
    public void ReleaseActiveWorkspace()
    {
        lock (_lock)
        {
            // Stamped while still active, so a delete can't remove the workspace in between and leave the stamp nowhere
            var name = _activeWorkspace;
            if (name != null)
            {
                StampLastUse(Path.Combine(_config.WorkspacePath, name));
            }
            _activeWorkspace = null;
        }
    }

    /// <summary>
    /// Marks the mirror of <paramref name="repoUrl"/>, which needn't exist yet, as in use until the result is disposed: it can't be deleted meanwhile, nor what a rebuild of it is working on. The end of the use becomes its last.
    /// </summary>
    public IDisposable UseMirror(string repoUrl)
    {
        var id = MirrorId.Of(repoUrl);
        lock (_lock)
        {
            if (_activeMirror != null)
            {
                throw new InvalidOperationException($"Mirror {_activeMirror} is still in use; a worker runs one job at a time.");
            }
            _activeMirror = id;
        }
        return new MirrorUse(this, id);
    }

    private sealed class MirrorUse : IDisposable
    {
        private readonly WorkspaceManager _manager;
        private readonly string _id;

        public MirrorUse(WorkspaceManager manager, string id)
        {
            _manager = manager;
            _id = id;
        }

        public void Dispose()
        {
            lock (_manager._lock)
            {
                _manager.StampLastUse(GitMirror.PathForId(_manager._config.WorkspacePath, _id));
                _manager._activeMirror = null;
            }
        }
    }

    /// <summary>
    /// The last use of a workspace or mirror is its directory's modification time, set when a job finishes with it, so the record lives and dies with it.
    /// </summary>
    private void StampLastUse(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        try
        {
            Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to record the last use of {Path}", dir);
        }
    }

    /// <summary>
    /// Attempts to delete a workspace directory. Refuses if in use by a running job.
    ///
    /// The tree is first moved aside, under the lock that marks a workspace active, to a dot-name listings skip, and deleted from there. So the name is free from that instant: a job starting on the workspace meanwhile makes it afresh rather than using a tree half deleted beneath it, and a delete that fails partway leaves its remains where no job looks, for <see cref="SweepDeletions"/> to clear.
    /// </summary>
    /// <param name="job">The job it is deleted for; null when someone asked for it.</param>
    public DeleteWorkspaceResult TryDelete(string name, WorkspaceDeletionReason reason, JobAssignment? job)
    {
        // Validate name
        if (!WorkspaceConfig.IsValidName(name, out var validationError))
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Error, Error = validationError };
        }

        // A GUID names a job's own build directory, which a running ephemeral job uses without marking it active; listings leave those out, and so must deletes.
        if (Guid.TryParse(name, out _))
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Error, Error = $"'{name}' is a job's build directory, not a workspace." };
        }

        var workDir = Path.Combine(_config.WorkspacePath, name);

        // Path safety check
        var resolvedPath = Path.GetFullPath(workDir);
        var workspaceRoot = Path.GetFullPath(_config.WorkspacePath);
        if (!resolvedPath.StartsWith(workspaceRoot + Path.DirectorySeparatorChar) &&
            resolvedPath != workspaceRoot)
        {
            return new DeleteWorkspaceResult
            {
                Status = DeleteWorkspaceStatus.Error,
                Error = "Workspace path is outside the workspace root."
            };
        }

        return Delete(workDir, $"workspace '{name}'", () => _activeWorkspace == name, () => new WorkspaceDeletionRecord
        {
            Id = Guid.CreateVersion7(),
            WorkspaceName = name,
            DeletedAt = DateTimeOffset.UtcNow,
            Reason = reason,
            JobId = job?.Id,
            AssignmentId = job?.AssignmentId,
            FreedBytesEstimate = _lastSizes.GetValueOrDefault(name),
            LastUsed = Directory.GetLastWriteTimeUtc(workDir)
        });
    }

    /// <summary>
    /// Attempts to delete a git mirror, as <see cref="TryDelete"/> does a workspace. Refuses while a job is fetching into it or checking out from it. Workspaces cloned from it are whole without it, and the next job of its repository makes it again.
    /// </summary>
    /// <param name="job">The job it is deleted for; null when someone asked for it.</param>
    public DeleteWorkspaceResult TryDeleteMirror(string id, WorkspaceDeletionReason reason, JobAssignment? job)
    {
        // Looked up rather than made into a path, so an id can't name anything else on the disk
        if (DiscoverMirrors().FirstOrDefault(m => m.Id == id) is not { } mirror)
        {
            return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.NotFound, Error = $"There is no git mirror '{id}'." };
        }

        return Delete(GitMirror.PathForId(_config.WorkspacePath, id), $"git mirror '{mirror.Repository ?? id}'", () => _activeMirror == id, () => new WorkspaceDeletionRecord
        {
            Id = Guid.CreateVersion7(),
            MirrorId = id,
            Repository = mirror.Repository,
            DeletedAt = DateTimeOffset.UtcNow,
            Reason = reason,
            JobId = job?.Id,
            AssignmentId = job?.AssignmentId,
            FreedBytesEstimate = _lastMirrorSizes.GetValueOrDefault(id)?.FreedBytes,
            LastUsed = mirror.LastUsed
        });
    }

    /// <param name="what">Names it in logs and errors.</param>
    /// <param name="inUse">Whether a job is using it; asked, like <paramref name="record"/>, under the lock that marks things in use.</param>
    private DeleteWorkspaceResult Delete(string path, string what, Func<bool> inUse, Func<WorkspaceDeletionRecord> record)
    {
        WorkspaceDeletionRecord deleted;
        string doomed;
        lock (_lock)
        {
            if (inUse())
            {
                return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.InUse, Error = $"The {what} is currently in use by a running job." };
            }

            if (!Directory.Exists(path))
            {
                return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.NotFound, Error = $"The {what} does not exist." };
            }

            try
            {
                deleted = record();
                doomed = MoveAsideUnderLock(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to move {What} aside for deletion", what);
                return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Error, Error = $"Failed to delete the {what}: {ex.Message}" };
            }
        }

        Deleted?.Invoke(deleted);

        // Once moved aside it is gone, whatever becomes of its tree: no job can reach it, so the delete has succeeded. Space the tree still holds is the sweep's to recover.
        try
        {
            DirectoryTree.Delete(doomed);
            _logger.LogInformation("Deleted {What}", what);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Deleted {What}, but not all of its files: what remains is in {Remains}, and holds space until a later sweep clears it", what, doomed);
        }
        finally
        {
            lock (_lock)
            {
                _deleting.Remove(doomed);
            }
        }
        return new DeleteWorkspaceResult { Status = DeleteWorkspaceStatus.Success };
    }

    /// <summary>Moves a tree to a name nothing looks at, where <see cref="SweepDeletions"/> leaves it alone while it is in <see cref="_deleting"/>. Returns that path.</summary>
    private string MoveAsideUnderLock(string path)
    {
        var doomed = Path.Combine(_config.WorkspacePath, $"{DeletingPrefix}{Guid.NewGuid():N}");
        Directory.Move(path, doomed);
        _deleting.Add(doomed);
        return doomed;
    }

    /// <summary>
    /// Deletes what earlier deletes moved aside and didn't finish: one that failed partway, or one the worker was stopped in the middle of. Run with each usage measurement, so a tree that couldn't be deleted once is tried again; one a delete is still working on is left to it. Also deletes what interrupted rebuilds of mirrors left.
    /// </summary>
    public void SweepDeletions()
    {
        if (!Directory.Exists(_config.WorkspacePath))
        {
            return;
        }

        // Moved aside under the lock, so a job that starts rebuilding the same mirror never meets one half deleted; the loop below deletes them
        lock (_lock)
        {
            foreach (var (_, leftover) in GitMirror.Leftovers(_config.WorkspacePath).Where(l => l.Id != _activeMirror))
            {
                try
                {
                    _deleting.Remove(MoveAsideUnderLock(leftover));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not move aside what an interrupted rebuild of a mirror left: {Leftover}", leftover);
                }
            }
        }

        foreach (var remains in Directory.GetDirectories(_config.WorkspacePath, DeletingPrefix + "*"))
        {
            lock (_lock)
            {
                if (_deleting.Contains(remains))
                {
                    continue;
                }
            }

            try
            {
                DirectoryTree.Delete(remains);
                _logger.LogInformation("Cleared the remains of an unfinished delete: {Remains}", remains);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clear the remains of an unfinished delete: {Remains}", remains);
            }
        }
    }

    /// <summary>
    /// Walks <paramref name="path"/> with GNU find (for its -printf; the worker image is Debian) and returns both its plain disk usage and the part of it that deleting it would free: blocks of files every one of whose hard links is inside it. A local clone hard-links its mirror's objects, and clones of one mirror can go on sharing them after the mirror is rebuilt, so the two differ. Null if it can't be measured.
    /// </summary>
    private async Task<(long TotalBytes, long FreedBytes)?> MeasureAsync(string path, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("find")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // Type, device and inode, link count, 512-byte blocks; no names, so nothing in a path can upset the parse
        startInfo.ArgumentList.Add("-P");
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add("-printf");
        startInfo.ArgumentList.Add("%y %D %i %n %b\\0");
        // Untranslated error messages, so a vanished file can be told apart from a real failure
        startInfo.Environment["LC_ALL"] = "C";

        Process process;
        try
        {
            process = Process.Start(startInfo)!;
        }
        catch (Win32Exception ex)
        {
            return MeasurementFailed(path, $"could not run find: {ex.Message}");
        }

        using (process)
        {
            try
            {
                // Lowers CPU priority only; the BFQ I/O scheduler derives an I/O priority from it, others don't
                process.PriorityClass = ProcessPriorityClass.Idle;
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogDebug(ex, "find for {Path} exited before it could be deprioritized", path);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MeasureTimeout);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            BlockAccount account;
            try
            {
                account = await BlockAccount.ReadAsync(process.StandardOutput, timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                await stderrTask;
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                return MeasurementFailed(path, $"find was still running after {MeasureTimeout.TotalMinutes} minutes and was killed");
            }
            catch (FormatException ex)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                await stderrTask;
                return MeasurementFailed(path, ex.Message);
            }

            var stderr = await stderrTask;

            // A file deleted mid-walk (a running job's temp files, say) is one deleting the workspace wouldn't need to free; anything else unreadable would make the total an undercount
            var errors = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.EndsWith("No such file or directory"))
                .ToList();
            if (process.ExitCode != 0 && (errors.Count > 0 || stderr.Length == 0))
            {
                return MeasurementFailed(path, $"find exited {process.ExitCode}: {string.Join(" / ", errors)}");
            }

            if (_unmeasurable.Remove(path))
            {
                _logger.LogInformation("Disk usage of {Path} can be measured again", path);
            }
            return (account.TotalBlocks * 512, account.FreedBlocks * 512);
        }
    }

    private (long TotalBytes, long FreedBytes)? MeasurementFailed(string path, string reason)
    {
        if (_unmeasurable.Add(path))
        {
            _logger.LogWarning("Could not measure disk usage of {Path}: {Reason}", path, reason);
        }
        else
        {
            _logger.LogDebug("Still could not measure disk usage of {Path}: {Reason}", path, reason);
        }
        return null;
    }
}

/// <summary>
/// Tallies find's records as they stream in, so a tree of millions of files never sits in memory at once. Only files with several links need remembering — a file with one link is wholly inside the walked tree.
/// </summary>
internal sealed class BlockAccount
{
    private readonly Dictionary<(long Device, long Inode), (long Links, long Blocks, long Seen)> _shared = new();
    private long _ownBlocks;

    public long TotalBlocks { get; private set; }

    public long FreedBlocks
    {
        get { return _ownBlocks + _shared.Values.Where(f => f.Seen >= f.Links).Sum(f => f.Blocks); }
    }

    public static async Task<BlockAccount> ReadAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var account = new BlockAccount();
        var buffer = new char[64 * 1024];
        var record = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == '\0')
                {
                    account.Add(record.ToString());
                    record.Clear();
                }
                else
                {
                    record.Append(buffer[i]);
                }
            }
        }
        if (record.Length > 0)
        {
            throw new FormatException($"truncated find record: {record}");
        }
        return account;
    }

    /// <summary>
    /// One "type device inode links blocks" record.
    /// </summary>
    public void Add(string record)
    {
        var fields = record.Split(' ');
        if (fields.Length != 5
            || !long.TryParse(fields[1], CultureInfo.InvariantCulture, out var device)
            || !long.TryParse(fields[2], CultureInfo.InvariantCulture, out var inode)
            || !long.TryParse(fields[3], CultureInfo.InvariantCulture, out var links)
            || !long.TryParse(fields[4], CultureInfo.InvariantCulture, out var blocks))
        {
            throw new FormatException($"unexpected find record: {record}");
        }

        // A directory's link count counts its subdirectories, not other names for it; its blocks are always its own
        if (fields[0] == "d" || links <= 1)
        {
            _ownBlocks += blocks;
            TotalBlocks += blocks;
            return;
        }

        if (_shared.TryGetValue((device, inode), out var seen))
        {
            _shared[(device, inode)] = seen with { Seen = seen.Seen + 1 };
        }
        else
        {
            _shared[(device, inode)] = (links, blocks, 1);
            TotalBlocks += blocks;
        }
    }
}
