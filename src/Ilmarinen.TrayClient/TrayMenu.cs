using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.TrayClient;

/// <summary>Running wins over the rest: it is what the tray is for.</summary>
public enum TrayIconState
{
    Idle,

    /// <summary>Paused, or held back from new jobs.</summary>
    Held,

    /// <summary>The server can't be reached, has no such worker, or the worker isn't connected.</summary>
    Problem,

    Running
}

/// <summary>The tray as it should look: its icon, tooltip and menu, without the Quit item the app adds.</summary>
public record TrayMenu(TrayIconState Icon, string Tooltip, IReadOnlyList<TrayItem> Items)
{
    public virtual bool Equals(TrayMenu? other)
    {
        return other != null && Icon == other.Icon && Tooltip == other.Tooltip && Items.SequenceEqual(other.Items);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Icon, Tooltip, Items.Count);
    }
}

public abstract record TrayItem;

/// <summary>A line of text, not clickable.</summary>
public record TrayLabel(string Text) : TrayItem;

public record TraySeparator : TrayItem;

public record TrayPuntItem(string Text, bool Enabled, RunKey Run, bool Force) : TrayItem;

public record TrayOpenJobItem(string Text, Guid JobId) : TrayItem;
