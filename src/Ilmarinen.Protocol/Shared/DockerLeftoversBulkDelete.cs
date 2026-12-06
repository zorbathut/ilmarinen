using System.Collections.Generic;
using System;

namespace Ilmarinen.Protocol;

/// <summary>
/// Server → Worker: delete every leftover made before <see cref="CreatedBefore"/>, the ones beyond the report's cap included, except those with a newer schema (whose owner no one here can judge) and those <see cref="SparedOwners"/> made. The worker judges each afresh, as for a single delete, and answers with a fresh report rather than per item.
/// </summary>
public record DockerLeftoversBulkDelete
{
    public required DateTimeOffset CreatedBefore { get; init; }

    /// <summary>Owners the server knows to be alive though the worker can't tell: the other workers connected to it.</summary>
    public required IReadOnlyList<DockerOwnerInfo> SparedOwners { get; init; }
}
