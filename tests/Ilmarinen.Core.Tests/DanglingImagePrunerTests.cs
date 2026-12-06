using Docker.DotNet.Models;
using Ilmarinen.Docker;
using NUnit.Framework;
using System.Collections.Generic;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class DanglingImagePrunerTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public void Due_SeenDanglingForLessThanTheGrace_IsKept()
    {
        var pruner = new DanglingImagePruner(Grace);

        pruner.Due([Dangling("sha256:a")], Start);

        Assert.That(pruner.Due([Dangling("sha256:a")], Start + Grace - TimeSpan.FromMinutes(1)), Is.Empty);
    }

    [Test]
    public void Due_SeenDanglingForTheWholeGrace_IsDue()
    {
        var pruner = new DanglingImagePruner(Grace);

        pruner.Due([Dangling("sha256:a")], Start);

        Assert.That(pruner.Due([Dangling("sha256:a")], Start + Grace), Is.EqualTo(new[] { "sha256:a" }));
    }

    // Created is the build time, which reads old for a cache hit: the grace runs from when the pruner first saw it dangling, whatever the image says.
    [Test]
    public void Due_AnOldImageJustSeenDangling_IsKept()
    {
        var pruner = new DanglingImagePruner(Grace);
        var image = Dangling("sha256:a");
        image.Created = Start.UtcDateTime.AddYears(-1);

        Assert.That(pruner.Due([image], Start), Is.Empty);
    }

    [Test]
    public void Due_TaggedAgainInBetween_StartsOver()
    {
        var pruner = new DanglingImagePruner(Grace);

        pruner.Due([Dangling("sha256:a")], Start);
        pruner.Due([], Start + TimeSpan.FromHours(12));
        pruner.Due([Dangling("sha256:a")], Start + TimeSpan.FromHours(13));

        Assert.That(pruner.Due([Dangling("sha256:a")], Start + Grace + TimeSpan.FromHours(1)), Is.Empty);
    }

    // A pull by digest leaves no tag; it is pinned, not litter.
    [Test]
    public void Due_DigestOnly_IsNeverDue()
    {
        var pruner = new DanglingImagePruner(Grace);
        var pinned = new ImagesListResponse { ID = "sha256:b", RepoTags = [], RepoDigests = ["alpine@sha256:0123"] };

        pruner.Due([pinned], Start);

        Assert.That(pruner.Due([pinned], Start + Grace * 2), Is.Empty);
    }

    [Test]
    public void Due_OlderDaemonsNonePlaceholders_CountAsDangling()
    {
        var pruner = new DanglingImagePruner(Grace);
        var image = new ImagesListResponse { ID = "sha256:c", RepoTags = ["<none>:<none>"], RepoDigests = ["<none>@<none>"] };

        pruner.Due([image], Start);

        Assert.That(pruner.Due([image], Start + Grace), Is.EqualTo(new[] { "sha256:c" }));
    }

    private static ImagesListResponse Dangling(string id)
    {
        return new ImagesListResponse { ID = id, RepoTags = new List<string>(), RepoDigests = new List<string>() };
    }
}
