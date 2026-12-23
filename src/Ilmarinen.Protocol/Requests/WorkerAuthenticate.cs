using Ilmarinen.Protocol.Responses;
using System.Collections.Generic;

namespace Ilmarinen.Protocol.Requests;

/// <summary>
/// Worker → Server: Authenticate with signed challenge response.
/// </summary>
public record WorkerAuthenticate
{
    public required byte[] Signature { get; init; }
    public IReadOnlyList<WorkspaceInfo>? Workspaces { get; init; }

    /// <summary>The git mirrors the worker keeps. Null from a worker before v5, which can't delete them one by one, and when listing them failed.</summary>
    public IReadOnlyList<MirrorInfo>? Mirrors { get; init; }
}
