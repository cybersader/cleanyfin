namespace Cleanyfin.Marking;

/// <summary>
/// Where <see cref="MarkingService.Publish"/> puts a snapshot. Publishing is three steps so the audit record never
/// claims bytes the resolver did not get: <see cref="Stage"/> makes the bytes durable but not yet visible, the
/// <c>snapshot.publish</c> event is appended, then <see cref="IStagedSnapshot.Commit"/> makes them visible. A stage
/// failure leaves no event; a commit failure is followed by <c>snapshot.publish-failed</c>.
/// </summary>
public interface ISnapshotTarget
{
    IStagedSnapshot Stage(byte[] bytes);
}

/// <summary>Durable, not yet visible snapshot bytes. Disposing without <see cref="Commit"/> discards them.</summary>
public interface IStagedSnapshot : IDisposable
{
    void Commit();
}

/// <summary>
/// One file, replaced atomically: the bytes are written and flushed to a temp file in the same directory, and
/// <see cref="IStagedSnapshot.Commit"/> renames it over <paramref name="path"/>. Readers see the old file or the new one.
/// </summary>
public sealed class FileSnapshotTarget(string path) : ISnapshotTarget
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public IStagedSnapshot Stage(byte[] bytes)
    {
        var temp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var staged = new Staged(temp, Path);
        try
        {
            using var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            staged.Created = true;
            f.Write(bytes);
            f.Flush(true);
            return staged;
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    private sealed class Staged(string temp, string path) : IStagedSnapshot
    {
        internal bool Created;
        private bool _committed;

        public void Commit()
        {
            File.Move(temp, path, true);
            _committed = true;
        }

        public void Dispose()
        {
            // Best effort: a failed clean-up must not hide the failure that is being reported.
            if (Created && !_committed)
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
