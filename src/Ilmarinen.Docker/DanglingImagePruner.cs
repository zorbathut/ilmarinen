using Docker.DotNet.Models;
using Docker.DotNet;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Ilmarinen.Docker;

/// <summary>
/// Removes dangling images (no tag, no digest) once this pruner has seen them dangling for a grace period. Docker records no "dangling since", and an image's Created is its build time, which reads old for a cache hit, a SOURCE_DATE_EPOCH build or a displaced pull: so the grace is measured from when this instance first saw the image dangling, and a restart only lengthens it. The grace is for scripts that build untagged and use the ID a while later. Images with a digest but no tag are pinned pulls, not litter, and are kept, as is any image a container uses (removal isn't forced). The build cache is BuildKit's, and untouched.
/// </summary>
public sealed class DanglingImagePruner
{
    private readonly TimeSpan _grace;
    private readonly Dictionary<string, DateTimeOffset> _firstSeen = new();

    public DanglingImagePruner(TimeSpan grace)
    {
        _grace = grace;
    }

    /// <summary>Records which of <paramref name="images"/> are dangling as of <paramref name="now"/>, forgets the ones that no longer are, and returns the IDs that have been dangling for the whole grace period.</summary>
    internal IReadOnlyList<string> Due(IEnumerable<ImagesListResponse> images, DateTimeOffset now)
    {
        var dangling = images.Where(i => IsDangling(i.RepoTags, i.RepoDigests)).Select(i => i.ID).ToHashSet();
        foreach (var gone in _firstSeen.Keys.Where(id => !dangling.Contains(id)).ToList())
        {
            _firstSeen.Remove(gone);
        }

        var due = new List<string>();
        foreach (var id in dangling.Order(StringComparer.Ordinal))
        {
            if (!_firstSeen.TryGetValue(id, out var since))
            {
                _firstSeen[id] = now;
            }
            else if (now - since >= _grace)
            {
                due.Add(id);
            }
        }
        return due;
    }

    /// <summary>Older daemons spell "none" as a placeholder entry rather than an empty list.</summary>
    private static bool IsDangling(IList<string>? tags, IList<string>? digests)
    {
        return (tags ?? []).All(t => t == "<none>:<none>") && (digests ?? []).All(d => d == "<none>@<none>");
    }

    /// <summary>One pass; returns how many images it removed.</summary>
    public async Task<int> PruneAsync(DockerClient client, DateTimeOffset now, Action<string> warn, CancellationToken cancellationToken)
    {
        var images = await client.Images.ListImagesAsync(new ImagesListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["dangling"] = new Dictionary<string, bool> { ["true"] = true }
            }
        }, cancellationToken);

        var removed = 0;
        foreach (var id in Due(images, now))
        {
            try
            {
                // Tagged again since the listing (a cache-hit rebuild gets the same ID) means it's in use; deleting by ID would take the tag with it. Docker has no conditional delete, so this narrows the window rather than closing it.
                var current = await client.Images.InspectImageAsync(id, cancellationToken);
                if (!IsDangling(current.RepoTags, current.RepoDigests))
                {
                    _firstSeen.Remove(id);
                    continue;
                }
                await client.Images.DeleteImageAsync(id, new ImageDeleteParameters { Force = false }, cancellationToken);
                _firstSeen.Remove(id);
                removed++;
            }
            catch (DockerImageNotFoundException)
            {
                // Someone else pruned it first.
                _firstSeen.Remove(id);
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // A container uses it (stopped ones count), or it is a parent of another image; both keep it on purpose.
            }
            catch (DockerApiException ex)
            {
                warn($"Failed to remove dangling image {id}: {ex.Message}");
            }
        }
        return removed;
    }
}
