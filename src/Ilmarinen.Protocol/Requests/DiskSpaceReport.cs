namespace Ilmarinen.Protocol.Requests;

/// <summary>
/// Worker → Server: free space on the filesystem holding the worker's workspaces. Cheap to read, so sent with Resume, before each job's outcome, and every half minute besides.
/// </summary>
public record DiskSpaceReport
{
    public required long FreeBytes { get; init; }
    public required long TotalBytes { get; init; }

    /// <summary>The floor a worker before protocol v4 keeps free, from its own configuration; null from later workers, whose floor the server sets and sends with each job (<see cref="Responses.JobAssignment.MinFreeBytes"/>).</summary>
    public long? MinFreeBytes { get; init; }
}
