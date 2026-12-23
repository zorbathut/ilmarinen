using System;

namespace Ilmarinen.Server.Components;

public enum StorageKind
{
    Workspace,
    Mirror
}

/// <summary>Something a worker keeps on its disk that a viewer can delete: a workspace by name, or a git mirror by id.</summary>
public sealed record StorageTarget(Guid WorkerId, StorageKind Kind, string Name);
