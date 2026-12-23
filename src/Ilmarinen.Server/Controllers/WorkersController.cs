using Ilmarinen.Protocol.Requests;
using Ilmarinen.Protocol.Responses;
using Ilmarinen.Protocol;
using Ilmarinen.Server.Services;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
public class WorkersController : ControllerBase
{
    private readonly WorkerRepository _workers;
    private readonly WorkerRegistrationService _registration;
    private readonly WorkspaceDeletionService _deletionService;
    private readonly JobScheduler _scheduler;
    private readonly PriorityRepository _priorities;

    public WorkersController(
        WorkerRepository workers,
        WorkerRegistrationService registration,
        WorkspaceDeletionService deletionService,
        JobScheduler scheduler,
        PriorityRepository priorities)
    {
        _workers = workers;
        _registration = registration;
        _deletionService = deletionService;
        _scheduler = scheduler;
        _priorities = priorities;
    }

    /// <param name="priority">Only workers of the worker priority with this name.</param>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<WorkerView>>> GetWorkers([FromQuery] string? priority)
    {
        var priorityId = priority != null ? (await _priorities.ResolveAsync(PriorityKind.Worker, priority)).Id : (Guid?)null;
        return Ok(await _scheduler.WithNoRoomAsync(await _workers.GetAllAsync(priorityId)));
    }

    /// <summary>What the worker of this name is doing, cheap enough to poll; GET /api/workers is the full view of every worker, and costs a dispatch evaluation.</summary>
    [HttpGet("status")]
    public async Task<ActionResult<WorkerStatusInfo>> GetWorkerStatus([FromQuery] string name)
    {
        if (await _workers.GetStatusByNameAsync(name) is not { } status)
        {
            return NotFound(new { error = $"No worker is named '{name}'." });
        }
        return Ok(status);
    }

    /// <summary>The workspaces and git mirrors workers have deleted, and why, newest first; a mirror's has a <c>mirrorId</c> and no <c>workspaceName</c>. Workers before protocol v4 don't report theirs.</summary>
    /// <param name="since">Only deletions made at or after this time.</param>
    [HttpGet("workspace-deletions")]
    public async Task<ActionResult<IReadOnlyList<WorkspaceDeletionInfo>>> GetWorkspaceDeletions([FromQuery, BindRequired] DateTimeOffset since, [FromServices] RunHistoryRepository history)
    {
        return Ok((await history.GetDeletionsAsync(since)).Select(WorkspaceDeletionInfo.From).ToList());
    }

    [HttpPost]
    public async Task<ActionResult<WorkerRegistrationResult>> RegisterWorker([FromBody] RegisterWorkerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Worker name is required." });

        try
        {
            var result = await _registration.RegisterWorkerAsync(request.Name);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPut("{workerId}")]
    public async Task<ActionResult> UpdateWorker(Guid workerId, [FromBody] WorkerUpdate update)
    {
        var priority = await _priorities.ResolveAsync(PriorityKind.Worker, update.Priority);
        if (!await _scheduler.SetWorkerPriorityAsync(workerId, priority.Id))
        {
            return NotFound(new { error = "Worker not found." });
        }

        return NoContent();
    }

    [HttpDelete("{workerId}")]
    public async Task<ActionResult> RevokeWorker(Guid workerId)
    {
        try
        {
            await _registration.RevokeWorkerAsync(workerId);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { error = "Worker not found." });
        }
    }

    [HttpDelete("{workerId}/workspaces/{workspaceName}")]
    public async Task<ActionResult> DeleteWorkspace(Guid workerId, string workspaceName)
    {
        var result = await _deletionService.RequestAsync(workerId, workspaceName);

        return result.Status switch
        {
            DeleteWorkspaceStatus.Success => Ok(result),
            DeleteWorkspaceStatus.InUse => Accepted(new { message = "In use by the running job; it will be deleted once the job ends." }),
            DeleteWorkspaceStatus.NotFound => NotFound(new { error = result.Error }),
            DeleteWorkspaceStatus.Timeout => StatusCode(504, new { error = result.Error }),
            _ => BadRequest(new { error = result.Error })
        };
    }

    /// <summary>Deletes a git mirror the worker keeps, by its id from the worker's <c>mirrors</c>. 409 while a job is fetching into it or checking out from it.</summary>
    [HttpDelete("{workerId}/mirrors/{mirrorId}")]
    public async Task<ActionResult> DeleteMirror(Guid workerId, string mirrorId)
    {
        var result = await _deletionService.RequestMirrorAsync(workerId, mirrorId);

        return result.Status switch
        {
            DeleteWorkspaceStatus.Success => Ok(result),
            DeleteWorkspaceStatus.InUse => Conflict(new { error = result.Error }),
            DeleteWorkspaceStatus.NotFound => NotFound(new { error = result.Error }),
            DeleteWorkspaceStatus.Timeout => StatusCode(504, new { error = result.Error }),
            _ => BadRequest(new { error = result.Error })
        };
    }
}

public record RegisterWorkerRequest
{
    public string Name { get; init; } = "";
}
