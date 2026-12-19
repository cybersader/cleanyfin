using System;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.Cleanyfin.Signing;

/// <summary>
/// A small, self-contained RFC 8032 Ed25519 signer (key derivation and signing only; the hub verifies).
/// </summary>
/// <remarks>
/// <para>
/// .NET has no built-in Ed25519, and a native or extra NuGet library would have to ship beside the plugin DLL on
/// every Jellyfin platform. This follows the structure of TweetNaCl (Bernstein et al., public domain), which is
/// short enough to review in one sitting, and uses the framework's managed SHA-512.
/// </para>
/// <para>
/// Field elements of GF(2^255 - 19) are 16 signed 64-bit limbs of 16 bits each (radix 2^16). Points are extended
/// twisted-Edwards coordinates (X, Y, Z, T) with x = X/Z, y = Y/Z, xy = T/Z. Scalar multiplication walks all 256
/// bits with a conditional swap, so neither the sequence of operations nor any memory address depends on the secret
/// scalar. Correctness is pinned by the RFC 8032 section 7.1 vectors in tests/Plugin.Tests.
/// </para>
/// </remarks>
internal static class Ed25519
{
    /// <summary>Length of a seed (the RFC 8032 "private key"), a public key, and half a signature.</summary>
    internal const int SeedSize = 32;

    /// <summary>Length of a raw public key.</summary>
    internal const int PublicKeySize = 32;

    /// <summary>Length of a signature (R || S).</summary>
    internal const int SignatureSize = 64;

    // ---------------- Constants ----------------

    // d2 = 2 * d, where d = -121665/121666 is the curve constant, in radix 2^16 (little-endian limbs).
    private static readonly long[] D2 =
    [
        0xf159, 0x26b2, 0x9b94, 0xebd6, 0xb156, 0x8283, 0x149a, 0x00e0,
        0xd130, 0xeef3, 0x80f2, 0x198e, 0xfce7, 0x56df, 0xd9dc, 0x2406,
    ];

    // The base point B: affine x and y (y = 4/5).
    private static readonly long[] BaseX =
    [
        0xd51a, 0x8f25, 0x2d60, 0xc956, 0xa7b2, 0x9525, 0xc760, 0x692c,
        0xdc5c, 0xfdd6, 0xe231, 0xc0a4, 0x53fe, 0xcd6e, 0x36d3, 0x2169,
    ];

    private static readonly long[] BaseY =
    [
        0x6658, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666,
        0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666, 0x6666,
    ];

    // L = 2^252 + 27742317777372353535851937790883648493, the order of B, as little-endian bytes.
    private static readonly long[] L =
    [
        0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58, 0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x10,
    ];

    // ---------------- Public operations ----------------

    /// <summary>The 32-byte public key A = [s]B for a 32-byte seed (RFC 8032 section 5.1.5).</summary>
    internal static byte[] PublicKeyFromSeed(ReadOnlySpan<byte> seed)
    {
        var h = ExpandSeed(seed);
        try
        {
            var a = new byte[PublicKeySize];
            Encode(a, ScalarMultBase(h.AsSpan(0, 32)));
            return a;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(h);
        }
    }

    /// <summary>The 64-byte Ed25519 signature of <paramref name="message"/> (RFC 8032 section 5.1.6).</summary>
    internal static byte[] Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message)
    {
        // h = SHA-512(seed); s = clamp(h[0..32]) is the secret scalar, prefix = h[32..64] seeds the nonce.
        var h = ExpandSeed(seed);
        var publicKey = new byte[PublicKeySize];
        Encode(publicKey, ScalarMultBase(h.AsSpan(0, 32)));

        // r = SHA-512(prefix || M) mod L; R = [r]B.
        var r = Hash(h.AsSpan(32, 32), message);
        ReduceModL(r);
        var signature = new byte[SignatureSize];
        Encode(signature.AsSpan(0, 32), ScalarMultBase(r.AsSpan(0, 32)));

        // k = SHA-512(R || A || M) mod L; S = (r + k * s) mod L.
        var k = Hash(signature.AsSpan(0, 32), publicKey, message);
        ReduceModL(k);
        var x = new long[64];
        for (var i = 0; i < 32; i++)
        {
            x[i] = r[i];
        }

        for (var i = 0; i < 32; i++)
        {
            for (var j = 0; j < 32; j++)
            {
                x[i + j] += k[i] * (long)h[j];
            }
        }

        ModL(signature.AsSpan(32, 32), x);

        CryptographicOperations.ZeroMemory(h);
        CryptographicOperations.ZeroMemory(r);
        Array.Clear(x);
        return signature;
    }

    // ---------------- Hashing and scalars ----------------

    /// <summary>SHA-512 of the seed with the low 32 bytes clamped into the secret scalar.</summary>
    private static byte[] ExpandSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
        {
            throw new ArgumentException("An Ed25519 seed is 32 bytes.", nameof(seed));
        }

        var h = SHA512.HashData(seed);
        h[0] &= 248; // a multiple of the cofactor 8
        h[31] &= 127; // below 2^255 ...
        h[31] |= 64; // ... with bit 254 set
        return h;
    }

    private static byte[] Hash(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c = default)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        sha.AppendData(a);
        sha.AppendData(b);
        sha.AppendData(c);
        return sha.GetHashAndReset();
    }

    /// <summary>Reduces a 64-byte little-endian number mod L in place; the result is in the first 32 bytes.</summary>
    private static void ReduceModL(byte[] r)
    {
        var x = new long[64];
        for (var i = 0; i < 64; i++)
        {
            x[i] = r[i];
        }

        Array.Clear(r);
        ModL(r, x);
    }

    /// <summary>
    /// Writes x mod L (x given as 64 signed byte-sized limbs, little-endian) to r as 32 bytes. The top 32 limbs are
    /// folded down using 2^252 = -(L - 2^252) mod L, then one final conditional subtraction leaves 0 &lt;= r &lt; L.
    /// </summary>
    private static void ModL(Span<byte> r, long[] x)
    {
        long carry;
        for (var i = 63; i >= 32; --i)
        {
            carry = 0;
            int j;
            for (j = i - 32; j < i - 12; ++j)
            {
                x[j] += carry - (16 * x[i] * L[j - (i - 32)]);
                carry = (x[j] + 128) >> 8;
                x[j] -= carry << 8;
            }

            x[j] += carry;
            x[i] = 0;
        }

        carry = 0;
        for (var j = 0; j < 32; j++)
        {
            x[j] += carry - ((x[31] >> 4) * L[j]);
            carry = x[j] >> 8;
            x[j] &= 255;
        }

        for (var j = 0; j < 32; j++)
        {
            x[j] -= carry * L[j];
        }

        for (var i = 0; i < 32; i++)
        {
            x[i + 1] += x[i] >> 8;
            r[i] = (byte)(x[i] & 255);
        }
    }

    // ---------------- Field arithmetic, GF(2^255 - 19) ----------------

    private static long[] Fe() => new long[16];

    private static long[] Fe(long[] a) => (long[])a.Clone();

    private static long[] FeOne()
    {
        var o = Fe();
        o[0] = 1;
        return o;
    }

    /// <summary>
    /// Carries every limb down to 16 bits. 2^256 = 2 * 2^255 = 2 * 19 = 38 (mod p), so the carry out of the top limb
    /// re-enters the bottom limb multiplied by 38. Arithmetic shifts keep this correct for negative limbs.
    /// </summary>
    private static void Carry(long[] o)
    {
        for (var i = 0; i < 16; i++)
        {
            var c = o[i] >> 16;
            o[i] -= c << 16;
            if (i < 15)
            {
                o[i + 1] += c;
            }
            else
            {
                o[0] += 38 * c;
            }
        }
    }

    /// <summary>Swaps p and q when b == 1 and leaves both when b == 0, without branching on b.</summary>
    private static void Select(long[] p, long[] q, long b)
    {
        var mask = ~(b - 1); // all ones when b == 1, zero when b == 0
        for (var i = 0; i < 16; i++)
        {
            var t = mask & (p[i] ^ q[i]);
            p[i] ^= t;
            q[i] ^= t;
        }
    }

    /// <summary>Writes the canonical 32-byte little-endian encoding of n (fully reduced mod p).</summary>
    private static void Pack(Span<byte> o, long[] n)
    {
        var t = Fe(n);
        Carry(t);
        Carry(t);
        Carry(t);

        // t is now below 2p; subtract p (twice for safety), keeping the difference only when it did not borrow.
        var m = Fe();
        for (var pass = 0; pass < 2; pass++)
        {
            m[0] = t[0] - 0xffed;
            for (var i = 1; i < 15; i++)
            {
                m[i] = t[i] - 0xffff - ((m[i - 1] >> 16) & 1);
                m[i - 1] &= 0xffff;
            }

            m[15] = t[15] - 0x7fff - ((m[14] >> 16) & 1);
            var borrow = (m[15] >> 16) & 1;
            m[14] &= 0xffff;
            Select(t, m, 1 - borrow);
        }

        for (var i = 0; i < 16; i++)
        {
            o[2 * i] = (byte)(t[i] & 0xff);
            o[(2 * i) + 1] = (byte)(t[i] >> 8);
        }
    }

    /// <summary>The low bit of the canonical encoding: the "sign" of an x coordinate.</summary>
    private static int Parity(long[] a)
    {
        Span<byte> d = stackalloc byte[32];
        Pack(d, a);
        return d[0] & 1;
    }

    private static void Add(long[] o, long[] a, long[] b)
    {
        for (var i = 0; i < 16; i++)
        {
            o[i] = a[i] + b[i];
        }
    }

    private static void Sub(long[] o, long[] a, long[] b)
    {
        for (var i = 0; i < 16; i++)
        {
            o[i] = a[i] - b[i];
        }
    }

    /// <summary>o = a * b mod p. Schoolbook product into 31 limbs, then limbs 16..30 fold down times 38.</summary>
    private static void Mul(long[] o, long[] a, long[] b)
    {
        Span<long> t = stackalloc long[31];
        t.Clear();
        for (var i = 0; i < 16; i++)
        {
            for (var j = 0; j < 16; j++)
            {
                t[i + j] += a[i] * b[j];
            }
        }

        for (var i = 0; i < 15; i++)
        {
            t[i] += 38 * t[i + 16];
        }

        for (var i = 0; i < 16; i++)
        {
            o[i] = t[i];
        }

        Carry(o);
        Carry(o);
    }

    /// <summary>o = 1/i mod p, computed as i^(p-2) (Fermat) with a fixed square-and-multiply chain.</summary>
    private static void Invert(long[] o, long[] i)
    {
        var c = Fe(i);
        // p - 2 = 2^255 - 21: every bit from 253 down to 0 is set except bits 2 and 4.
        for (var a = 253; a >= 0; a--)
        {
            Mul(c, c, c);
            if (a != 2 && a != 4)
            {
                Mul(c, c, i);
            }
        }

        Array.Copy(c, o, 16);
    }

    // ---------------- Group operations ----------------

    /// <summary>p = p + q in extended coordinates (unified formula, "add-2008-hwcd-3"; also correct for p == q).</summary>
    private static void PointAdd(long[][] p, long[][] q)
    {
        long[] a = Fe(), b = Fe(), c = Fe(), d = Fe(), t = Fe(), e = Fe(), f = Fe(), g = Fe(), h = Fe();

        Sub(a, p[1], p[0]);
        Sub(t, q[1], q[0]);
        Mul(a, a, t); // A = (Y1 - X1)(Y2 - X2)
        Add(b, p[0], p[1]);
        Add(t, q[0], q[1]);
        Mul(b, b, t); // B = (Y1 + X1)(Y2 + X2)
        Mul(c, p[3], q[3]);
        Mul(c, c, D2); // C = T1 * 2d * T2
        Mul(d, p[2], q[2]);
        Add(d, d, d); // D = 2 * Z1 * Z2
        Sub(e, b, a); // E = B - A
        Sub(f, d, c); // F = D - C
        Add(g, d, c); // G = D + C
        Add(h, b, a); // H = B + A

        Mul(p[0], e, f); // X3 = E * F
        Mul(p[1], h, g); // Y3 = G * H
        Mul(p[2], g, f); // Z3 = F * G
        Mul(p[3], e, h); // T3 = E * H
    }

    private static void PointSwap(long[][] p, long[][] q, long b)
    {
        for (var i = 0; i < 4; i++)
        {
            Select(p[i], q[i], b);
        }
    }

    /// <summary>[s]B for a 32-byte little-endian scalar: a Montgomery ladder over all 256 bits.</summary>
    private static long[][] ScalarMultBase(ReadOnlySpan<byte> s)
    {
        var q = new[] { Fe(BaseX), Fe(BaseY), FeOne(), Fe() };
        Mul(q[3], BaseX, BaseY);
        var p = new[] { Fe(), FeOne(), FeOne(), Fe() }; // the neutral element (0, 1)

        for (var i = 255; i >= 0; --i)
        {
            long bit = (s[i / 8] >> (i & 7)) & 1;
            // Invariant q == p + B. Bit 0: (p, q) <- (2p, p + q). Bit 1: (p, q) <- (p + q, 2q). The swaps let both
            // cases run the same two additions, so p ends as [s]B with no branch on the secret bit.
            PointSwap(p, q, bit);
            PointAdd(q, p);
            PointAdd(p, p);
            PointSwap(p, q, bit);
        }

        return p;
    }

    /// <summary>The RFC 8032 point encoding: y little-endian, with the parity of x in the top bit.</summary>
    private static void Encode(Span<byte> r, long[][] p)
    {
        long[] zi = Fe(), x = Fe(), y = Fe();
        Invert(zi, p[2]);
        Mul(x, p[0], zi);
        Mul(y, p[1], zi);
        Pack(r, y);
        r[31] ^= (byte)(Parity(x) << 7);
    }
}
