namespace Ilmarinen.Server.Components;

public static class IdempotentHelp
{
    public const string Text = "Its steps can safely run again after having run in part. Only then can a job be punted, by hand or when someone uses its worker's machine, or queued again when its worker runs out of disk.";
}
