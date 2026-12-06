namespace Ilmarinen.Protocol;

/// <summary>Why a sweep could neither prove a leftover's owner dead nor prove it alive.</summary>
public enum DockerLeftoverReason
{
    /// <summary>Its owner is a process in a PID namespace the worker can't see into, such as an <c>ilmarinen run</c> on the host, which may still be running.</summary>
    UnknownOwner,

    /// <summary>Made by an older Ilmarinen, whose labels or tag name an owner the worker can't check.</summary>
    Legacy,

    /// <summary>Labelled by a newer Ilmarinen, in a schema this worker doesn't know.</summary>
    NewerSchema
}
