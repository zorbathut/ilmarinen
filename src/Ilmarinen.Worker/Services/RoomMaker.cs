using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;

namespace Ilmarinen.Worker.Services;

/// <summary>A workspace (by name) or git mirror (by id) the worker tried to delete to make room, and how that went.</summary>
public sealed record RoomDeletion(RoomKind Kind, string Name, DeleteWorkspaceResult Result);

/// <summary>
/// Frees the disk the server expects a job to take (<see cref="JobAssignment.DiskNeededBytes"/>) plus the floor it is to keep (<see cref="JobAssignment.MinFreeBytes"/>), before anything else runs: the mirror fetch and the checkout take space too.
///
/// If the server found the job fits only by making its workspace afresh, the worker first checks that against its own, fresher, reading — deleting a workspace can't be undone — and deletes its copy only if reusing it really doesn't fit. Then it deletes the least recently used workspaces and git mirrors, never the job's own, as many as their measured sizes say it takes (<see cref="RoomPlan"/>). If that still isn't enough, the job runs anyway, and the disk watch stops it if it does run out.
/// </summary>
public sealed class RoomMaker
{
    private readonly WorkerConfig _config;
    private readonly WorkspaceManager _workspaces;
    private readonly IDiskSpace _disk;

    public RoomMaker(WorkerConfig config, WorkspaceManager workspaces, IDiskSpace disk)
    {
        _config = config;
        _workspaces = workspaces;
        _disk = disk;
    }

    /// <summary>Makes room for the job, writing each deletion and its reason to <paramref name="jobLogger"/>. Returns everything it tried to delete with how that went, for the server to hear of.</summary>
    public IReadOnlyList<RoomDeletion> MakeRoom(JobAssignment job, ILogger jobLogger)
    {
        var deleted = new List<RoomDeletion>();
        var floor = job.MinFreeBytes;
        var needed = job.DiskNeededBytes + floor;
        var mirror = MirrorId.Of(job.RepoUrl);

        if (job.StartFresh && job.PredictedWorkspace is { } own)
        {
            var others = _workspaces.RoomCandidates(own, mirror).Sum(c => c.FreedBytes ?? 0);
            if (Free() is { } free && free + others >= job.DiskNeededToReuseBytes + floor)
            {
                jobLogger.LogInformation("Reusing workspace {WorkspaceName} after all: there is room for that now", own);
                needed = job.DiskNeededToReuseBytes + floor;
            }
            else
            {
                jobLogger.LogInformation("Deleting workspace {WorkspaceName} to make it afresh: there isn't room to reuse it", own);
                deleted.Add(Delete(RoomKind.Workspace, own, own, WorkspaceDeletionReason.StartFresh, job, jobLogger));
            }
        }

        if (Free() is not { } start || start >= needed)
        {
            return deleted;
        }

        foreach (var candidate in RoomPlan.Choose(_workspaces.RoomCandidates(job.PredictedWorkspace, mirror), needed - start))
        {
            if (Free() >= needed)
            {
                break;
            }
            jobLogger.LogInformation("Deleting {Kind} {Name} (last used {LastUsed:u}, {Size} bytes) to make room: this job is expected to need {Needed:N0} bytes free", Describe(candidate.Kind), candidate.Label, candidate.LastUsed, candidate.FreedBytes?.ToString("N0") ?? "unmeasured", needed);
            deleted.Add(Delete(candidate.Kind, candidate.Name, candidate.Label, WorkspaceDeletionReason.MakeRoom, job, jobLogger));
        }

        if (Free() is { } after && after < needed)
        {
            jobLogger.LogWarning("Only {Free:N0} bytes are free of the {Needed:N0} this job is expected to need, and no more workspaces or git mirrors can be deleted; running it anyway", after, needed);
        }
        return deleted;
    }

    private long? Free()
    {
        return _disk.Read(_config.WorkspacePath)?.FreeBytes;
    }

    private static string Describe(RoomKind kind)
    {
        return kind == RoomKind.Mirror ? "git mirror" : "workspace";
    }

    private RoomDeletion Delete(RoomKind kind, string name, string label, WorkspaceDeletionReason reason, JobAssignment job, ILogger jobLogger)
    {
        var result = kind == RoomKind.Mirror ? _workspaces.TryDeleteMirror(name, reason, job) : _workspaces.TryDelete(name, reason, job);
        if (result.Status != DeleteWorkspaceStatus.Success)
        {
            jobLogger.LogWarning("Couldn't delete {Kind} {Name}: {Error}", Describe(kind), label, result.Error);
        }
        return new RoomDeletion(kind, name, result);
    }
}
