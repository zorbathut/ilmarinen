using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.Worker.Services;

/// <summary>What the worker keeps between jobs and can delete to make room. In the order to delete them when they were last used at the same moment: a mirror frees little until the workspaces cloned from it are gone.</summary>
public enum RoomKind
{
    Workspace,
    Mirror
}

/// <summary>A persistent workspace (by name) or git mirror (by id) the worker could delete to make room: when it was last used, and the space deleting it frees (null if unmeasured).</summary>
public sealed record RoomCandidate(RoomKind Kind, string Name, DateTimeOffset LastUsed, long? FreedBytes)
{
    /// <summary>What to call it in a log: a mirror's id says nothing, so the repository if it is known.</summary>
    public string Label { get; init; } = Name;
}

public static class RoomPlan
{
    /// <summary>
    /// The workspaces and mirrors to delete to free <paramref name="shortfallBytes"/>, in the order to delete them: least recently used first, and only as many as the measured sizes say it takes. Chosen by measured size rather than by watching free space rise, since a filesystem may report freed space late and a deletion that seems to have freed nothing would otherwise be followed by needless more. An unmeasured one counts as freeing nothing, so it is deleted only if it comes before enough measured ones; if even all of them don't cover the shortfall, all are listed.
    /// </summary>
    public static IReadOnlyList<RoomCandidate> Choose(IEnumerable<RoomCandidate> candidates, long shortfallBytes)
    {
        var chosen = new List<RoomCandidate>();
        long freed = 0;
        foreach (var candidate in candidates.OrderBy(c => c.LastUsed).ThenBy(c => c.Kind).ThenBy(c => c.Name, StringComparer.Ordinal))
        {
            if (freed >= shortfallBytes)
            {
                break;
            }
            chosen.Add(candidate);
            freed += candidate.FreedBytes ?? 0;
        }
        return chosen;
    }
}
