namespace Ilmarinen.Worker.Services;

/// <summary>A git token, and the repository it belongs to: git offers the token to that repository's scheme and host (port included), and to nothing else that asks.</summary>
public sealed record GitCredential(string RepoUrl, string Token);
