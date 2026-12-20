using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Jellyfin.Plugin.Cleanyfin.Signing;

/// <summary>
/// Per-user hub signing keys for this Jellyfin installation.
/// </summary>
/// <remarks>
/// <para>
/// One 32-byte installation secret is kept in <c>&lt;plugin configurations&gt;/cleanyfin-hub-key-v1/install-secret</c>,
/// a file only the server account may read (directory 0700, file 0600 on Unix). It is deliberately not part of
/// <c>PluginConfiguration</c>, whose XML the plugin configuration API hands to administrators' browsers.
/// </para>
/// <para>
/// Each Jellyfin user's Ed25519 seed is <c>HMAC-SHA256(secret, "cleanyfin-hub-key-v1:" + userId.ToString("N"))</c>,
/// so every person signs as their own stable key, no user can sign as another, and the hub cannot link two users of
/// the same server. Deleting the file retires every user's key id at once (their past submissions keep the old id).
/// </para>
/// <para>Public only so Jellyfin's DI can hand it to <see cref="SegmentsController"/>; every member is internal.</para>
/// </remarks>
public sealed class HubSigningKeys
{
    /// <summary>Folder under the plugin configurations path, beside the shelves and marking data.</summary>
    internal const string Folder = "cleanyfin-hub-key-v1";

    internal const string SecretFileName = "install-secret";

    private const string DerivationLabel = "cleanyfin-hub-key-v1:";

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // PublicationOnly: a failure (disk full, permissions) is not cached, so the next request tries again. Concurrent
    // first loads are safe because every loader returns what is on disk after an exclusive create.
    private readonly Lazy<byte[]> _secret;

    /// <summary>Keys backed by the secret file in <paramref name="directory"/>, created on first use.</summary>
    internal HubSigningKeys(Func<string> directory)
    {
        _secret = new Lazy<byte[]>(() => LoadOrCreateSecret(directory()), LazyThreadSafetyMode.PublicationOnly);
    }

    private HubSigningKeys(byte[] secret)
    {
        _secret = new Lazy<byte[]>(() => secret);
    }

    /// <summary>The keys in the plugin's private data folder.</summary>
    internal static HubSigningKeys ForPlugin() =>
        new(() => Path.Combine(Plugin.Instance?.ConfigurationsPath ?? throw new InvalidOperationException("Plugin not loaded."), Folder));

    /// <summary>Keys from a fixed secret, for tests.</summary>
    internal static HubSigningKeys FromSecret(byte[] secret) => new((byte[])secret.Clone());

    /// <summary>The signing key for one Jellyfin user.</summary>
    internal HubSigningKey For(Guid userId) => new(DeriveSeed(_secret.Value, userId));

    internal static byte[] DeriveSeed(byte[] secret, Guid userId) =>
        HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(DerivationLabel + userId.ToString("N")));

    private static readonly object s_createLock = new();

    /// <summary>
    /// Reads the 32-byte secret, creating it first if absent. Creation writes a private temporary file, then moves it
    /// into place under a lock (and without replacing an existing file on disk), so a reader never sees a partial secret
    /// and two concurrent first uses agree on one.
    /// A secret of the wrong length is an error, never silently replaced: replacing it would change every user's key.
    /// </summary>
    internal static byte[] LoadOrCreateSecret(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, PrivateDirectory);
        }

        var path = Path.Combine(directory, SecretFileName);
        lock (s_createLock)
        {
            NoLinks(path);
            if (!File.Exists(path))
            {
                Create(path);
            }

            return Read(path);
        }
    }

    private static void Create(string path)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = PrivateFile;
            }

            using (var f = new FileStream(tmp, options))
            {
                f.Write(secret);
                f.Flush(true);
            }

            try
            {
                File.Move(tmp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another first use won the race; everyone reads its secret.
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            File.Delete(tmp);
        }
    }

    private static byte[] Read(string path)
    {
        NoLinks(path);
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~PrivateFile) != 0)
        {
            // Restored from a backup or copied by hand with a wider mode: close it before use.
            File.SetUnixFileMode(path, PrivateFile);
        }

        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (f.Length != 32)
        {
            throw new InvalidDataException("The hub signing secret is not 32 bytes.");
        }

        var secret = new byte[32];
        f.ReadExactly(secret);
        return secret;
    }

    /// <summary>The secret is never read through a symlink, so it cannot be pointed at another file.</summary>
    private static void NoLinks(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw new IOException("The hub signing secret must not be a symlink.");
        }
    }
}
