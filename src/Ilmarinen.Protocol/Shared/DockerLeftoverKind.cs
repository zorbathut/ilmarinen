namespace Ilmarinen.Protocol;

/// <summary>What kind of Docker object a leftover is. Travels both ways (in a report, and back in a delete request), so a new member needs a version gate.</summary>
public enum DockerLeftoverKind
{
    Container,
    Network,
    Image
}
