using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Cleanyfin.Signing;

namespace PluginTests;

/// <summary>The Ed25519 signer, cleanyfin-request-v1 and the per-user key store.</summary>
[Trait("Category", "Plugin")]
public class SigningTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s);

    // ---------------- RFC 8032 section 7.1 ----------------

    [Theory]
    [InlineData( // TEST 1
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData( // TEST 2
        "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData( // TEST 3
        "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    [InlineData( // TEST SHA(abc)
        "833fe62409237b9d62ec77587520911e9a759cec1d19755b7da901b96dca3d42",
        "ec172b93ad5e563bf4932c70e1245034c35467ef2efd4d64ebf819683467e2bf",
        "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f",
        "dc2a4459e7369633a52b1bf277839a00201009a3efbf3ecb69bea2186c26b58909351fc9ac90b3ecfdfbc7c66431e0303dca179c138ac17ad9bef1177331a704")]
    public void MatchesTheRfc8032Vectors(string seed, string publicKey, string message, string signature)
    {
        Assert.Equal(publicKey, Convert.ToHexStringLower(Ed25519.PublicKeyFromSeed(Hex(seed))));
        Assert.Equal(signature, Convert.ToHexStringLower(Ed25519.Sign(Hex(seed), Hex(message))));
    }

    [Fact]
    public void RefusesASeedOfTheWrongLength()
    {
        Assert.Throws<ArgumentException>(() => Ed25519.PublicKeyFromSeed(new byte[31]));
        Assert.Throws<ArgumentException>(() => Ed25519.Sign(new byte[33], []));
    }

    // ---------------- cleanyfin-request-v1 ----------------

    /// <summary>
    /// One request signed by the Go reference (server/internal/signing.Sign) with seed 00..1f, timestamp 1765000000
    /// and nonce base64url(00..0f). pwa/test/signing.test.ts pins the same vector, so all three agree byte for byte.
    /// </summary>
    internal static class Golden
    {
        public const string Seed = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
        public const string PublicKey = "A6EHv/POEL4dcN0Y50vAmWfk1jCbpQ1fHdyGZBJVMbg=";
        public const string KeyId = "ed25519:56475aa75463474c0285df5dbf2bcab7";
        public const string Timestamp = "1765000000";
        public const string Nonce = "AAECAwQFBgcICQoLDA0ODw";
        public const string Body = """{"fingerprint":"jf:0123456789abcdef0123456789abcdef","durationMs":7200000,"startMs":60000,"endMs":90000,"category":"nudity","severity":2,"action":"skip","submitterId":"ed25519:56475aa75463474c0285df5dbf2bcab7"}""";
        public const string Canonical = "cleanyfin-request-v1\nPOST\n/api/v1/segments\n1765000000\nAAECAwQFBgcICQoLDA0ODw\n4c7d01330328f3a78ecd2d5c53d62b5e31abb8c593f52b3d65422966de3d1018";
        public const string Signature = "g+dUiCeqejoNuXyWIdPLVyNZingj/0+RXkI2cXz+PIAvXtPagn/T/jnhvfClB5IJqMZVG5rrcfnlLVSi8m7+AA==";
    }

    [Fact]
    public void TheCanonicalMessageIsSixLinesWithNoTrailingNewline()
    {
        var message = HubRequestSigning.CanonicalMessage("POST", "/api/v1/segments", Golden.Timestamp, Golden.Nonce, Encoding.UTF8.GetBytes(Golden.Body));
        Assert.Equal(Golden.Canonical, Encoding.UTF8.GetString(message));
        Assert.Equal(5, message.Count(b => b == (byte)'\n'));
        Assert.NotEqual((byte)'\n', message[^1]);
    }

    [Fact]
    public void SigningMatchesTheGoReferenceVector()
    {
        var key = new HubSigningKey(Hex(Golden.Seed));
        Assert.Equal(Golden.PublicKey, key.PublicKeyBase64);
        Assert.Equal(Golden.KeyId, key.KeyId);

        using var request = new HttpRequestMessage(HttpMethod.Post, "http://hub.test/api/v1/segments");
        HubRequestSigning.Sign(request, key, HubRequestSigning.SegmentsPath, Encoding.UTF8.GetBytes(Golden.Body),
            DateTimeOffset.FromUnixTimeSeconds(1765000000), Golden.Nonce);

        Assert.Equal(Golden.PublicKey, Single(request.Headers, "X-Cleanyfin-Key"));
        Assert.Equal(Golden.Timestamp, Single(request.Headers, "X-Cleanyfin-Timestamp"));
        Assert.Equal(Golden.Nonce, Single(request.Headers, "X-Cleanyfin-Nonce"));
        Assert.Equal(Golden.Signature, Single(request.Headers, "X-Cleanyfin-Signature"));
    }

    private static string Single(HttpRequestHeaders headers, string name) => Assert.Single(headers.GetValues(name));

    [Fact]
    public void TheKeyIdIsTheFirst128BitsOfTheKeysSha256()
    {
        var key = new HubSigningKey(RandomNumberGenerator.GetBytes(32));
        Assert.Matches("^ed25519:[0-9a-f]{32}$", key.KeyId);
        Assert.Equal("ed25519:" + Convert.ToHexStringLower(SHA256.HashData(key.PublicKey))[..32], key.KeyId);
        Assert.Equal(key.PublicKey, Convert.FromBase64String(key.PublicKeyBase64));
    }

    [Fact]
    public void NoncesAreFreshAndInTheHubsAlphabet()
    {
        var nonces = Enumerable.Range(0, 200).Select(_ => HubRequestSigning.NewNonce()).ToList();
        Assert.All(nonces, n => Assert.Matches("^[A-Za-z0-9_-]{22}$", n));
        Assert.Equal(nonces.Count, nonces.Distinct().Count());
    }

    // ---------------- Per-user keys ----------------

    [Fact]
    public void EachUserHasTheirOwnStableKey()
    {
        var keys = HubSigningKeys.FromSecret(RandomNumberGenerator.GetBytes(32));
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        Assert.Equal(keys.For(alice).KeyId, keys.For(alice).KeyId);
        Assert.NotEqual(keys.For(alice).KeyId, keys.For(bob).KeyId);

        // Another installation gives the same user an unrelated key.
        var other = HubSigningKeys.FromSecret(RandomNumberGenerator.GetBytes(32));
        Assert.NotEqual(keys.For(alice).KeyId, other.For(alice).KeyId);
    }

    [Fact]
    public void TheSeedIsHmacOfTheUserIdUnderTheInstallSecret()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var user = Guid.Parse("3b1c7f00-0000-4000-8000-000000000001");
        var expected = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes("cleanyfin-hub-key-v1:3b1c7f00000040008000000000000001"));
        Assert.Equal(expected, HubSigningKeys.DeriveSeed(secret, user));
        Assert.Equal(expected, HubSigningKeys.FromSecret(secret).For(user).Seed);
    }

    // ---------------- Install secret on disk ----------------

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cleanyfin-key-test-").FullName;

        public string Keys => System.IO.Path.Combine(Path, HubSigningKeys.Folder);

        public string Secret => System.IO.Path.Combine(Keys, HubSigningKeys.SecretFileName);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Fact]
    public void TheInstallSecretIsCreatedOncePrivateAndReused()
    {
        using var dir = new TempDir();
        var first = HubSigningKeys.LoadOrCreateSecret(dir.Keys);
        Assert.Equal(32, first.Length);
        Assert.Equal(first, File.ReadAllBytes(dir.Secret));
        Assert.Equal(first, HubSigningKeys.LoadOrCreateSecret(dir.Keys));
        Assert.Single(Directory.GetFiles(dir.Keys)); // no temporary file left behind

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dir.Secret));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir.Keys));
        }

        // A key store over the same folder derives the same identities.
        var user = Guid.NewGuid();
        Assert.Equal(new HubSigningKeys(() => dir.Keys).For(user).KeyId, HubSigningKeys.FromSecret(first).For(user).KeyId);
    }

    [Fact]
    public void ConcurrentFirstUsesAgreeOnOneSecret()
    {
        using var dir = new TempDir();
        var secrets = new byte[16][];
        Parallel.For(0, secrets.Length, i => secrets[i] = HubSigningKeys.LoadOrCreateSecret(dir.Keys));
        Assert.All(secrets, s => Assert.Equal(secrets[0], s));
        Assert.Single(Directory.GetFiles(dir.Keys));
    }

    [Fact]
    public void AWidenedSecretFileIsMadePrivateAgain()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDir();
        var secret = HubSigningKeys.LoadOrCreateSecret(dir.Keys);
        File.SetUnixFileMode(dir.Secret, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.Equal(secret, HubSigningKeys.LoadOrCreateSecret(dir.Keys));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dir.Secret));
    }

    [Fact]
    public void AMalformedSecretIsAnErrorNotSilentlyReplaced()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Keys);
        File.WriteAllBytes(dir.Secret, new byte[31]);
        Assert.Throws<InvalidDataException>(() => HubSigningKeys.LoadOrCreateSecret(dir.Keys));
        Assert.Equal(31, new FileInfo(dir.Secret).Length);
    }

    [Fact]
    public void ASymlinkedSecretIsRefused()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Keys);
        var elsewhere = System.IO.Path.Combine(dir.Path, "elsewhere");
        File.WriteAllBytes(elsewhere, new byte[32]);
        File.CreateSymbolicLink(dir.Secret, elsewhere);
        Assert.Throws<IOException>(() => HubSigningKeys.LoadOrCreateSecret(dir.Keys));
    }

    [Fact]
    public void ALoadFailureIsNotCachedForever()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.Keys);
        File.WriteAllBytes(dir.Secret, new byte[5]);
        var keys = new HubSigningKeys(() => dir.Keys);
        Assert.Throws<InvalidDataException>(() => keys.For(Guid.NewGuid()));

        // The operator removes the bad file; the next request creates a fresh secret instead of failing forever.
        File.Delete(dir.Secret);
        Assert.Matches("^ed25519:[0-9a-f]{32}$", keys.For(Guid.NewGuid()).KeyId);
    }
}
