namespace Ilmarinen.Protocol.Responses;

/// <summary>
/// Worker → Server: Result of an attempt to delete a workspace or git mirror.
/// </summary>
public record DeleteWorkspaceResult
{
    public required DeleteWorkspaceStatus Status { get; init; }
    public string? Error { get; init; }
}
