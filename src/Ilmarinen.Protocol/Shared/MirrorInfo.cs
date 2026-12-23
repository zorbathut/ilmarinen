using System;

namespace Ilmarinen.Protocol;

/// <summary>A git mirror a worker keeps of a repository it has built.</summary>
public record MirrorInfo
{
    /// <summary><see cref="MirrorId.Of"/> the repository's URL.</summary>
    public required string Id { get; init; }

    /// <summary>The repository, as <see cref="MirrorId.RepositoryName"/> gives it, so without credentials; null if the mirror doesn't say.</summary>
    public string? Repository { get; init; }

    /// <summary>When a job last read the mirror, or last finished with a workspace cloned from it if that is later.</summary>
    public required DateTimeOffset LastUsed { get; init; }
}
