namespace Ilmarinen.Protocol;

/// <summary>
/// How long a run spent getting ready before its pipeline started. A phase the run never reached is null, and one it was stopped in counts the time it got. The phases don't cover everything in the total: reporting the commit, say, is in none of them.
/// </summary>
public record JobSetup
{
    /// <summary>From receiving the job to starting its pipeline, or to the end of a run that got no further. The first step's image pull comes after, and is the step's own.</summary>
    public required double TotalSeconds { get; init; }

    /// <summary>Deleting workspaces and git mirrors to make room for the job.</summary>
    public double? MakeRoomSeconds { get; init; }

    /// <summary>Everything from the remote: bringing the mirror up to date, and rebuilding one found damaged, whichever phase found it so.</summary>
    public double? FetchSeconds { get; init; }

    /// <summary>Resolving the ref and compiling the pipeline script.</summary>
    public double? LoadScriptSeconds { get; init; }

    /// <summary>Cloning the checkout, or updating the workspace to the commit.</summary>
    public double? CheckoutSeconds { get; init; }
}
