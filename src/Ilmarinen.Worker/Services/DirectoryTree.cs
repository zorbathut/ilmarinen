using System.IO;
using System.Linq;
using System;

namespace Ilmarinen.Worker.Services;

public static class DirectoryTree
{
    /// <summary>Deletes a directory and everything in it; does nothing if it isn't there.</summary>
    public static void Delete(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        // Git marks object files read-only, which only stops a delete on Windows; elsewhere the chmod would need ownership of files a step may have chowned, here or through a hardlink in another tree
        if (OperatingSystem.IsWindows())
        {
            SetAttributesNormal(new DirectoryInfo(path));
        }

        Directory.Delete(path, recursive: true);
    }

    // A symlink is deleted as itself, never followed: changing attributes through one would reach files outside the tree being deleted.
    private static void SetAttributesNormal(DirectoryInfo dir)
    {
        foreach (var subDir in dir.GetDirectories().Where(d => d.LinkTarget == null))
        {
            SetAttributesNormal(subDir);
        }

        foreach (var file in dir.GetFiles().Where(f => f.LinkTarget == null))
        {
            file.Attributes = FileAttributes.Normal;
        }
    }
}
