namespace Ilmarinen.Protocol;

/// <summary>Names one leftover: a container or network by its ID, an image by its tag (one image can carry several leftover tags).</summary>
public record DockerLeftoverRef
{
    public required DockerLeftoverKind Kind { get; init; }
    public required string Id { get; init; }
}
