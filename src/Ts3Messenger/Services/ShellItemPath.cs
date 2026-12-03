using System.IO;
using Microsoft.WindowsAPICodePack.Shell;

namespace Ts3Messenger.Services;

internal static class ShellItemPath
{
    public static string? TryGetFileSystemPath(ShellObject item)
    {
        try
        {
            if (item is ShellFile file)
                return file.Path;

            if (item is ShellFileSystemFolder folder)
                return folder.Path;

            if (item is FileSystemKnownFolder knownFolder)
                return knownFolder.Path;

            if (item.IsFileSystemObject)
            {
                var displayPath = item.GetDisplayName(DisplayNameType.FileSystemPath);
                if (!string.IsNullOrWhiteSpace(displayPath)
                    && (Directory.Exists(displayPath) || File.Exists(displayPath)))
                    return Path.GetFullPath(displayPath);
            }

            var parsing = item.ParsingName;
            if (!string.IsNullOrWhiteSpace(parsing))
            {
                var full = NormalizeExistingPath(parsing);
                if (full != null)
                    return full;
            }
        }
        catch
        {
            // non-filesystem shell items (e.g. This PC children) have no local path
        }

        return null;
    }

    private static string? NormalizeExistingPath(string parsing)
    {
        var trimmed = parsing.TrimEnd();
        if (trimmed.Length == 0)
            return null;

        if (Directory.Exists(trimmed) || File.Exists(trimmed))
            return Path.GetFullPath(trimmed);

        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            var root = trimmed + Path.DirectorySeparatorChar;
            if (Directory.Exists(root))
                return Path.GetFullPath(root);
        }

        if (trimmed.EndsWith(":", StringComparison.Ordinal) && trimmed.Length >= 2)
        {
            var root = trimmed + Path.DirectorySeparatorChar;
            if (Directory.Exists(root))
                return Path.GetFullPath(root);
        }

        if (!trimmed.EndsWith(Path.DirectorySeparatorChar)
            && !trimmed.EndsWith(Path.AltDirectorySeparatorChar)
            && Directory.Exists(trimmed + Path.DirectorySeparatorChar))
            return Path.GetFullPath(trimmed);

        return null;
    }
}
