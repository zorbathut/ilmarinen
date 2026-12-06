namespace Ilmarinen.Protocol;

public enum DockerLeftoverDeleteStatus
{
    Deleted,
    NotFound,

    /// <summary>Its owner has since been proven alive, so it was kept.</summary>
    StillAlive,

    /// <summary>Not something the worker counts as a leftover, so it won't delete it.</summary>
    NotALeftover,

    /// <summary>An image a container still uses.</summary>
    InUse,

    Failed,

    /// <summary>Set by the server when the worker didn't answer in time; the worker may still finish the deletion.</summary>
    Timeout
}
