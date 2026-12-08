// Cryptography needed by the HomeKit Accessory Protocol, for .NET Framework 4.x
// (which has SHA-512 / HMAC but none of the modern curves or AEADs):
//   Ed25519 (RFC 8032), X25519 (RFC 7748), ChaCha20-Poly1305 (RFC 8439),
//   HKDF-SHA512 (RFC 5869) and SRP-6a with the 3072-bit group (RFC 5054) as HAP uses it.
// Big-number math uses System.Numerics.BigInteger: not constant-time, but the
// accessory only does a handful of these operations per pairing / connection on a LAN.
using System;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace UpsMonitor.HomeKit
{
    internal static class Bytes
    {
        private static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();

        public static byte[] Random(int n)
        {
            var b = new byte[n];
            lock (Rng) Rng.GetBytes(b);
            return b;
        }

        public static byte[] Concat(params byte[][] parts)
        {
            int len = 0;
            foreach (byte[] p in parts) len += p.Length;
            var r = new byte[len];
            int o = 0;
            foreach (byte[] p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
            return r;
        }

        public static byte[] Slice(byte[] b, int offset, int count)
        {
            var r = new byte[count];
            Buffer.BlockCopy(b, offset, r, 0, count);
            return r;
        }

        /// <summary>Constant-time comparison.</summary>
        public static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        public static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s); }

        public static BigInteger FromLE(byte[] b)
        {
            var t = new byte[b.Length + 1];   // trailing 0 keeps it positive
            Buffer.BlockCopy(b, 0, t, 0, b.Length);
            return new BigInteger(t);
        }

        public static byte[] ToLE(BigInteger v, int len)
        {
            byte[] raw = v.ToByteArray();
            var r = new byte[len];
            Buffer.BlockCopy(raw, 0, r, 0, Math.Min(len, raw.Length));
            return r;
        }

        public static BigInteger FromBE(byte[] b)
        {
            var t = new byte[b.Length + 1];
            for (int i = 0; i < b.Length; i++) t[i] = b[b.Length - 1 - i];
            return new BigInteger(t);
        }

        /// <summary>Big-endian, left-padded to len bytes (len 0 = minimal length).</summary>
        public static byte[] ToBE(BigInteger v, int len)
        {
            byte[] le = v.ToByteArray();
            int n = le.Length;
            while (n > 1 && le[n - 1] == 0) n--;
            if (v.IsZero) n = 1;
            int outLen = len > 0 ? len : n;
            var r = new byte[outLen];
            for (int i = 0; i < n && i < outLen; i++) r[outLen - 1 - i] = le[i];
            return r;
        }

        public static byte[] Hex(string hex)
        {
            hex = hex.Replace(" ", "").Replace("\n", "").Replace("\r", "");
            var r = new byte[hex.Length / 2];
            for (int i = 0; i < r.Length; i++) r[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber);
            return r;
        }

        public static string ToHex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        public static byte[] Sha512(params byte[][] parts)
        {
            using (SHA512 h = SHA512.Create()) return h.ComputeHash(Concat(parts));
        }
    }

    // ================================================================== Ed25519

    internal static class Ed25519
    {
        private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * Inv(121666));
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
        private static readonly BigInteger[] Base;

        static Ed25519()
        {
            BigInteger by = Mod(4 * Inv(5));
            BigInteger bx = RecoverX(by, 0);
            Base = new[] { bx, by, BigInteger.One, Mod(bx * by) };
        }

        private static BigInteger Mod(BigInteger x) { BigInteger r = x % P; return r.Sign < 0 ? r + P : r; }
        private static BigInteger Inv(BigInteger x) { return BigInteger.ModPow(Mod(x), P - 2, P); }

        private static BigInteger RecoverX(BigInteger y, int sign)
        {
            BigInteger x2 = Mod((y * y - 1) * Inv(D * y * y + 1));
            if (x2.IsZero)
            {
                if (sign != 0) throw new ArgumentException("bad point");
                return BigInteger.Zero;
            }
            BigInteger x = BigInteger.ModPow(x2, (P + 3) / 8, P);
            if (!Mod(x * x - x2).IsZero) x = Mod(x * SqrtM1);
            if (!Mod(x * x - x2).IsZero) throw new ArgumentException("bad point");
            if ((x.IsEven ? 0 : 1) != sign) x = P - x;
            return x;
        }

        // Extended coordinates (X, Y, Z, T); complete addition formula for a = -1.
        private static BigInteger[] Add(BigInteger[] p, BigInteger[] q)
        {
            BigInteger a = Mod((p[1] - p[0]) * (q[1] - q[0]));
            BigInteger b = Mod((p[1] + p[0]) * (q[1] + q[0]));
            BigInteger c = Mod(p[3] * 2 * D * q[3]);
            BigInteger d = Mod(p[2] * 2 * q[2]);
            BigInteger e = b - a, f = d - c, g = d + c, h = b + a;
            return new[] { Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h) };
        }

        private static BigInteger[] Mul(BigInteger s, BigInteger[] p)
        {
            BigInteger[] q = { BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero };
            for (int i = 255; i >= 0; i--)
            {
                q = Add(q, q);
                if (!((s >> i) & 1).IsZero) q = Add(q, p);
            }
            return q;
        }

        private static byte[] Encode(BigInteger[] p)
        {
            BigInteger zi = Inv(p[2]);
            BigInteger x = Mod(p[0] * zi), y = Mod(p[1] * zi);
            byte[] r = Bytes.ToLE(y, 32);
            if (!x.IsEven) r[31] |= 0x80;
            return r;
        }

        private static BigInteger[] Decode(byte[] s)
        {
            if (s == null || s.Length != 32) throw new ArgumentException("bad point");
            var b = (byte[])s.Clone();
            int sign = b[31] >> 7;
            b[31] &= 0x7F;
            BigInteger y = Bytes.FromLE(b);
            if (y >= P) throw new ArgumentException("bad point");
            BigInteger x = RecoverX(y, sign);
            return new[] { x, y, BigInteger.One, Mod(x * y) };
        }

        private static void Expand(byte[] seed, out BigInteger a, out byte[] prefix)
        {
            byte[] h = Bytes.Sha512(seed);
            byte[] lo = Bytes.Slice(h, 0, 32);
            lo[0] &= 248; lo[31] &= 127; lo[31] |= 64;
            a = Bytes.FromLE(lo);
            prefix = Bytes.Slice(h, 32, 32);
        }

        public static byte[] PublicKey(byte[] seed)
        {
            BigInteger a; byte[] prefix;
            Expand(seed, out a, out prefix);
            return Encode(Mul(a, Base));
        }

        public static byte[] Sign(byte[] seed, byte[] msg)
        {
            BigInteger a; byte[] prefix;
            Expand(seed, out a, out prefix);
            byte[] pub = Encode(Mul(a, Base));
            BigInteger r = Bytes.FromLE(Bytes.Sha512(prefix, msg)) % L;
            byte[] rEnc = Encode(Mul(r, Base));
            BigInteger k = Bytes.FromLE(Bytes.Sha512(rEnc, pub, msg)) % L;
            BigInteger s = (r + k * a) % L;
            return Bytes.Concat(rEnc, Bytes.ToLE(s, 32));
        }

        public static bool Verify(byte[] pub, byte[] msg, byte[] sig)
        {
            try
            {
                if (sig == null || sig.Length != 64) return false;
                BigInteger[] a = Decode(pub);
                byte[] rEnc = Bytes.Slice(sig, 0, 32);
                Decode(rEnc);   // must be a valid point
                BigInteger s = Bytes.FromLE(Bytes.Slice(sig, 32, 32));
                if (s >= L) return false;
                BigInteger k = Bytes.FromLE(Bytes.Sha512(rEnc, pub, msg)) % L;
                byte[] left = Encode(Mul(s, Base));
                byte[] right = Encode(Add(Decode(rEnc), Mul(k, a)));
                return Bytes.Equal(left, right);
            }
            catch (ArgumentException) { return false; }
        }
    }

    // ================================================================== X25519

    internal static class X25519
    {
        private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;

        private static BigInteger Mod(BigInteger x) { BigInteger r = x % P; return r.Sign < 0 ? r + P : r; }

        public static byte[] ScalarMult(byte[] scalar, byte[] u)
        {
            var k = (byte[])scalar.Clone();
            k[0] &= 248; k[31] &= 127; k[31] |= 64;
            BigInteger kn = Bytes.FromLE(k);
            var ub = (byte[])u.Clone();
            ub[31] &= 127;
            BigInteger x1 = Mod(Bytes.FromLE(ub));

            BigInteger x2 = 1, z2 = 0, x3 = x1, z3 = 1, t;
            int swap = 0;
            for (int i = 254; i >= 0; i--)
            {
                int bit = ((kn >> i) & 1).IsZero ? 0 : 1;
                swap ^= bit;
                if (swap == 1) { t = x2; x2 = x3; x3 = t; t = z2; z2 = z3; z3 = t; }
                swap = bit;
                BigInteger a = x2 + z2, aa = Mod(a * a), b = x2 - z2, bb = Mod(b * b), e = aa - bb;
                BigInteger c = x3 + z3, d = x3 - z3, da = Mod(d * a), cb = Mod(c * b);
                x3 = Mod((da + cb) * (da + cb));
                z3 = Mod(x1 * Mod((da - cb) * (da - cb)));
                x2 = Mod(aa * bb);
                z2 = Mod(e * (aa + 121665 * e));
            }
            if (swap == 1) { t = x2; x2 = x3; x3 = t; t = z2; z2 = z3; z3 = t; }
            return Bytes.ToLE(Mod(x2 * BigInteger.ModPow(z2, P - 2, P)), 32);
        }

        public static byte[] PublicKey(byte[] priv)
        {
            var nine = new byte[32];
            nine[0] = 9;
            return ScalarMult(priv, nine);
        }
    }

    // ================================================================== ChaCha20-Poly1305

    internal static class ChaChaPoly
    {
        private static uint Rotl(uint v, int c) { return (v << c) | (v >> (32 - c)); }

        private static void QuarterRound(uint[] x, int a, int b, int c, int d)
        {
            x[a] += x[b]; x[d] ^= x[a]; x[d] = Rotl(x[d], 16);
            x[c] += x[d]; x[b] ^= x[c]; x[b] = Rotl(x[b], 12);
            x[a] += x[b]; x[d] ^= x[a]; x[d] = Rotl(x[d], 8);
            x[c] += x[d]; x[b] ^= x[c]; x[b] = Rotl(x[b], 7);
        }

        private static byte[] Block(byte[] key, uint counter, byte[] nonce)
        {
            var s = new uint[16];
            s[0] = 0x61707865; s[1] = 0x3320646e; s[2] = 0x79622d32; s[3] = 0x6b206574;
            for (int i = 0; i < 8; i++) s[4 + i] = BitConverter.ToUInt32(key, i * 4);
            s[12] = counter;
            for (int i = 0; i < 3; i++) s[13 + i] = BitConverter.ToUInt32(nonce, i * 4);
            var x = (uint[])s.Clone();
            for (int i = 0; i < 10; i++)
            {
                QuarterRound(x, 0, 4, 8, 12); QuarterRound(x, 1, 5, 9, 13);
                QuarterRound(x, 2, 6, 10, 14); QuarterRound(x, 3, 7, 11, 15);
                QuarterRound(x, 0, 5, 10, 15); QuarterRound(x, 1, 6, 11, 12);
                QuarterRound(x, 2, 7, 8, 13); QuarterRound(x, 3, 4, 9, 14);
            }
            var r = new byte[64];
            for (int i = 0; i < 16; i++) Buffer.BlockCopy(BitConverter.GetBytes(x[i] + s[i]), 0, r, i * 4, 4);
            return r;
        }

        private static byte[] Xor(byte[] key, byte[] nonce, byte[] input, uint counter)
        {
            var r = new byte[input.Length];
            for (int off = 0; off < input.Length; off += 64, counter++)
            {
                byte[] ks = Block(key, counter, nonce);
                int n = Math.Min(64, input.Length - off);
                for (int i = 0; i < n; i++) r[off + i] = (byte)(input[off + i] ^ ks[i]);
            }
            return r;
        }

        private static readonly BigInteger P1305 = BigInteger.Pow(2, 130) - 5;
        private static readonly BigInteger M128 = BigInteger.Pow(2, 128);

        public static byte[] Poly1305(byte[] key32, byte[] msg)
        {
            byte[] rb = Bytes.Slice(key32, 0, 16);
            rb[3] &= 15; rb[7] &= 15; rb[11] &= 15; rb[15] &= 15;
            rb[4] &= 252; rb[8] &= 252; rb[12] &= 252;
            BigInteger r = Bytes.FromLE(rb), s = Bytes.FromLE(Bytes.Slice(key32, 16, 16)), acc = 0;
            for (int off = 0; off < msg.Length; off += 16)
            {
                int n = Math.Min(16, msg.Length - off);
                var chunk = new byte[n + 1];
                Buffer.BlockCopy(msg, off, chunk, 0, n);
                chunk[n] = 1;
                acc = ((acc + Bytes.FromLE(chunk)) * r) % P1305;
            }
            return Bytes.ToLE((acc + s) % M128, 16);
        }

        private static byte[] MacData(byte[] aad, byte[] ct)
        {
            int aPad = (16 - aad.Length % 16) % 16, cPad = (16 - ct.Length % 16) % 16;
            return Bytes.Concat(aad, new byte[aPad], ct, new byte[cPad],
                BitConverter.GetBytes((ulong)aad.Length), BitConverter.GetBytes((ulong)ct.Length));
        }

        public static byte[] Encrypt(byte[] key, byte[] nonce, byte[] aad, byte[] plain)
        {
            byte[] polyKey = Bytes.Slice(Block(key, 0, nonce), 0, 32);
            byte[] ct = Xor(key, nonce, plain, 1);
            return Bytes.Concat(ct, Poly1305(polyKey, MacData(aad ?? new byte[0], ct)));
        }

        /// <summary>Returns the plaintext, or null if the tag doesn't verify.</summary>
        public static byte[] Decrypt(byte[] key, byte[] nonce, byte[] aad, byte[] ctAndTag)
        {
            if (ctAndTag == null || ctAndTag.Length < 16) return null;
            byte[] ct = Bytes.Slice(ctAndTag, 0, ctAndTag.Length - 16);
            byte[] tag = Bytes.Slice(ctAndTag, ctAndTag.Length - 16, 16);
            byte[] polyKey = Bytes.Slice(Block(key, 0, nonce), 0, 32);
            if (!Bytes.Equal(tag, Poly1305(polyKey, MacData(aad ?? new byte[0], ct)))) return null;
            return Xor(key, nonce, ct, 1);
        }

        /// <summary>HAP nonce: 4 zero bytes + 8-byte label (e.g. "PS-Msg05") or little-endian counter.</summary>
        public static byte[] Nonce(string label) { return Bytes.Concat(new byte[4], Encoding.ASCII.GetBytes(label)); }
        public static byte[] Nonce(ulong counter) { return Bytes.Concat(new byte[4], BitConverter.GetBytes(counter)); }
    }

    // ================================================================== HKDF

    internal static class Hkdf
    {
        public static byte[] Sha512(byte[] ikm, string salt, string info, int length)
        {
            byte[] prk;
            using (var h = new HMACSHA512(Bytes.Utf8(salt))) prk = h.ComputeHash(ikm);
            var okm = new byte[length];
            byte[] t = new byte[0];
            int done = 0;
            for (byte i = 1; done < length; i++)
            {
                using (var h = new HMACSHA512(prk)) t = h.ComputeHash(Bytes.Concat(t, Bytes.Utf8(info), new[] { i }));
                int n = Math.Min(t.Length, length - done);
                Buffer.BlockCopy(t, 0, okm, done, n);
                done += n;
            }
            return okm;
        }
    }

    // ================================================================== SRP-6a (server side)

    internal sealed class SrpServer
    {
        public static readonly BigInteger N = Bytes.FromBE(Bytes.Hex(
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
            "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
            "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
            "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
            "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF"));
        public static readonly BigInteger G = 5;
        public const int Len = 384;
        public const string User = "Pair-Setup";

        private readonly string _user;
        private readonly BigInteger _v, _b;
        public byte[] Salt { get; private set; }
        public byte[] B { get; private set; }
        /// <summary>Shared session key, set once the client's proof verified.</summary>
        public byte[] K { get; private set; }

        public SrpServer(string user, string password) : this(user, password, Bytes.Random(16), Bytes.Random(32)) { }

        internal SrpServer(string user, string password, byte[] salt, byte[] bSecret)
        {
            _user = user;
            Salt = salt;
            BigInteger x = Bytes.FromBE(Bytes.Sha512(salt, Bytes.Sha512(Bytes.Utf8(user + ":" + password))));
            _v = BigInteger.ModPow(G, x, N);
            _b = Bytes.FromBE(bSecret);
            BigInteger k = Bytes.FromBE(Bytes.Sha512(Bytes.ToBE(N, Len), Bytes.ToBE(G, Len)));
            B = Bytes.ToBE((k * _v + BigInteger.ModPow(G, _b, N)) % N, Len);
        }

        /// <summary>Checks the client's A and proof M1; returns the server proof M2, or null if wrong.</summary>
        public byte[] Verify(byte[] a, byte[] m1)
        {
            BigInteger an = Bytes.FromBE(a);
            if ((an % N).IsZero) return null;
            BigInteger u = Bytes.FromBE(Bytes.Sha512(Bytes.ToBE(an, Len), B));
            if (u.IsZero) return null;
            BigInteger s = BigInteger.ModPow(an * BigInteger.ModPow(_v, u, N) % N, _b, N);

            byte[] hN = Bytes.Sha512(Bytes.ToBE(N, Len));
            byte[] hI = Bytes.Sha512(Bytes.Utf8(_user));
            // Implementations differ on whether g and S are padded when hashed; accept either.
            foreach (byte[] sBytes in new[] { Bytes.ToBE(s, Len), Bytes.ToBE(s, 0) })
            foreach (byte[] gBytes in new[] { Bytes.ToBE(G, 0), Bytes.ToBE(G, Len) })
            {
                byte[] k = Bytes.Sha512(sBytes);
                byte[] hG = Bytes.Sha512(gBytes);
                var x = new byte[hN.Length];
                for (int i = 0; i < x.Length; i++) x[i] = (byte)(hN[i] ^ hG[i]);
                byte[] expect = Bytes.Sha512(x, hI, Salt, a, B, k);
                if (Bytes.Equal(expect, m1))
                {
                    K = k;
                    return Bytes.Sha512(a, m1, k);
                }
            }
            return null;
        }
    }
}
