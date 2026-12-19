using System;
using System.IO;

namespace Jellyfin.Plugin.Cleanyfin.AuthRange;

/// <summary>
/// The symlink rule for the plugin's private trees. Each tree (<c>cleanyfin-shelves-v1</c>, <c>cleanyfin-marking-v1</c>,
/// the editions folder) is a directory the plugin owns, created inside a directory the operator owns (Jellyfin's plugin
/// configurations folder). Inside a plugin-owned tree no component may be a link, not even a mistaken one to media.
/// Above it the path belongs to the operator: a data directory moved to a larger disk and replaced by a symlink is an
/// ordinary install, and refusing it would refuse every request with no reason the operator can act on.
/// No Jellyfin types, so the contract tests compile it as is.
/// </summary>
internal static class PrivateTree
{
    private static readonly char Sep = Path.DirectorySeparatorChar;

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="ownedRoot"/> or lies below it, and neither it, nor
    /// <paramref name="ownedRoot"/>, nor any directory between them is a link. Ancestors of
    /// <paramref name="ownedRoot"/> are not examined. Missing components are not links.
    /// </summary>
    internal static bool LinkFree(string path, string ownedRoot)
    {
        var full = Normal(path);
        var root = Normal(ownedRoot);
        if (!Within(full, root))
            return false;
        for (string? p = full; p != null; p = Path.GetDirectoryName(p))
        {
            if (new FileInfo(p).LinkTarget != null)
                return false;
            if (p == root)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The plugin-owned tree holding <paramref name="path"/>: the child of <paramref name="operatorRoot"/> on its way,
    /// or null when <paramref name="path"/> is not strictly below <paramref name="operatorRoot"/>.
    /// </summary>
    internal static string? OwnedRoot(string path, string operatorRoot)
    {
        var full = Normal(path);
        var parent = Normal(operatorRoot);
        if (full == parent || !Within(full, parent))
            return null;
        var rest = full[(parent.Length + (parent.EndsWith(Sep) ? 0 : 1))..];
        var first = rest.Split(Sep, 2)[0];
        return Path.Combine(parent, first);
    }

    /// <summary>
    /// <paramref name="path"/> with every link on the way resolved, as far as the components exist (missing ones are
    /// appended as written). Used to compare locations that may reach the same directory by different spellings.
    /// </summary>
    internal static string RealPath(string path)
    {
        var full = Normal(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var parts = full[root.Length..].Split(Sep, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0, hops = 0; i < parts.Length; i++)
        {
            var next = Path.Combine(current, parts[i]);
            var info = new FileInfo(next);
            if (info.LinkTarget is { } target)
            {
                if (++hops > 40)
                    throw new IOException("Too many levels of symbolic links.");
                // Re-walk the target, then the rest of the path, from the top.
                var rest = string.Join(Sep, parts[(i + 1)..]);
                var resolved = Path.GetFullPath(target, current);
                full = rest.Length == 0 ? Normal(resolved) : Normal(Path.Combine(resolved, rest));
                root = Path.GetPathRoot(full)!;
                current = root;
                parts = full[root.Length..].Split(Sep, StringSplitOptions.RemoveEmptyEntries);
                i = -1;
                continue;
            }
            current = next;
        }
        return current;
    }

    private static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Within(string full, string root) =>
        full == root || full.StartsWith(root.EndsWith(Sep) ? root : root + Sep, StringComparison.Ordinal);
}
