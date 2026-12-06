namespace Ilmarinen.Protocol.Responses;

/// <summary>Worker → Server: what came of deleting one leftover.</summary>
public record DockerLeftoverDeleteResult
{
    public required DockerLeftoverDeleteStatus Status { get; init; }
    public string? Error { get; init; }
}
