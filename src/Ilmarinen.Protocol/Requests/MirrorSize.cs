namespace Ilmarinen.Protocol.Requests;

/// <summary>The disk space a git mirror takes. Clones of a mirror hard-link its files, so the two figures differ while a workspace cloned from it exists.</summary>
public record MirrorSize
{
    public required long TotalBytes { get; init; }

    /// <summary>The space deleting only the mirror would free: blocks no file outside it links to.</summary>
    public required long FreedBytes { get; init; }
}
