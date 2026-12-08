// Minimal QR Code encoder (ISO/IEC 18004), enough for the HomeKit setup URI:
// alphanumeric or byte mode, versions 1-2 (single error-correction block), automatic mask choice.
// Structure follows Project Nayuki's reference QR generator.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace UpsMonitor.HomeKit
{
    internal enum QrEcc { L = 1, M = 0, Q = 3, H = 2 }   // value = format bits

    internal sealed class QrCode
    {
        public readonly int Version, Size;
        public readonly QrEcc Ecc;
        public int Mask { get; private set; }
        private readonly bool[,] _modules;    // [y, x], true = dark
        private readonly bool[,] _function;

        // Versions 1-4, all with a single RS block: total codewords and EC codewords per level.
        private static readonly int[] TotalCodewords = { 0, 26, 44, 70, 100 };
        private static readonly int[,] EcCodewords =   // [version, ecc format bits order L,M,Q,H]
        {
            { 0, 0, 0, 0 }, { 7, 10, 13, 17 }, { 10, 16, 22, 28 }, { 15, 26, 36, 44 }, { 20, 36, 52, 64 },
        };
        private const string Alnum = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

        private static int EccIndex(QrEcc e) { return e == QrEcc.L ? 0 : e == QrEcc.M ? 1 : e == QrEcc.Q ? 2 : 3; }

        public bool this[int x, int y] { get { return _modules[y, x]; } }

        /// <summary>Encodes text in the smallest version (1-4) that fits at the given error correction.</summary>
        public static QrCode Encode(string text, QrEcc ecc)
        {
            bool alnum = true;
            foreach (char ch in text) if (Alnum.IndexOf(ch) < 0) alnum = false;
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            for (int v = 1; v <= 2; v++)   // versions 1-2 always use a single RS block
            {
                int dataCw = TotalCodewords[v] - EcCodewords[v, EccIndex(ecc)];
                var bits = new List<bool>();
                if (alnum)
                {
                    Append(bits, 2, 4);
                    Append(bits, text.Length, 9);
                    int i = 0;
                    for (; i + 1 < text.Length; i += 2) Append(bits, Alnum.IndexOf(text[i]) * 45 + Alnum.IndexOf(text[i + 1]), 11);
                    if (i < text.Length) Append(bits, Alnum.IndexOf(text[i]), 6);
                }
                else
                {
                    Append(bits, 4, 4);
                    Append(bits, utf8.Length, 8);
                    foreach (byte b in utf8) Append(bits, b, 8);
                }
                int capacity = dataCw * 8;
                if (bits.Count > capacity) continue;
                Append(bits, 0, Math.Min(4, capacity - bits.Count));
                while (bits.Count % 8 != 0) bits.Add(false);
                var data = new List<byte>();
                for (int i = 0; i < bits.Count; i += 8)
                {
                    int b = 0;
                    for (int j = 0; j < 8; j++) b = (b << 1) | (bits[i + j] ? 1 : 0);
                    data.Add((byte)b);
                }
                for (byte pad = 0xEC; data.Count < dataCw; pad ^= 0xEC ^ 0x11) data.Add(pad);
                return new QrCode(v, ecc, data.ToArray());
            }
            throw new ArgumentException("Text too long for this QR encoder");
        }

        private static void Append(List<bool> bits, int value, int length)
        {
            for (int i = length - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }

        /// <summary>Data codewords followed by Reed-Solomon EC codewords (exposed for testing).</summary>
        public static byte[] AddEcc(byte[] data, int ecLen)
        {
            byte[] gen = RsGenerator(ecLen);
            var rem = new byte[ecLen];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ rem[0]);
                Array.Copy(rem, 1, rem, 0, ecLen - 1);
                rem[ecLen - 1] = 0;
                for (int i = 0; i < ecLen; i++) rem[i] ^= GfMul(gen[i], factor);
            }
            return Bytes.Concat(data, rem);
        }

        private static byte[] RsGenerator(int degree)
        {
            var r = new byte[degree];
            r[degree - 1] = 1;
            byte root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    r[j] = GfMul(r[j], root);
                    if (j + 1 < degree) r[j] ^= r[j + 1];
                }
                root = GfMul(root, 2);
            }
            return r;
        }

        private static byte GfMul(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private QrCode(int version, QrEcc ecc, byte[] data)
        {
            Version = version;
            Ecc = ecc;
            Size = version * 4 + 17;
            _modules = new bool[Size, Size];
            _function = new bool[Size, Size];
            DrawFunctionPatterns();
            byte[] all = AddEcc(data, EcCodewords[version, EccIndex(ecc)]);
            DrawCodewords(all);

            int best = 0, bestPenalty = int.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                ApplyMask(m);
                DrawFormatBits(m);
                int p = Penalty();
                if (p < bestPenalty) { best = m; bestPenalty = p; }
                ApplyMask(m);   // undo (XOR)
            }
            Mask = best;
            ApplyMask(best);
            DrawFormatBits(best);
        }

        private void SetFunction(int x, int y, bool dark)
        {
            _modules[y, x] = dark;
            _function[y, x] = true;
        }

        private void DrawFunctionPatterns()
        {
            for (int i = 0; i < Size; i++)
            {
                SetFunction(6, i, i % 2 == 0);
                SetFunction(i, 6, i % 2 == 0);
            }
            DrawFinder(3, 3);
            DrawFinder(Size - 4, 3);
            DrawFinder(3, Size - 4);
            if (Version >= 2)
            {
                int pos = Size - 7;   // single alignment pattern for versions 2-6
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        SetFunction(pos + dx, pos + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
            DrawFormatBits(0);   // reserve the area
        }

        private void DrawFinder(int x, int y)
        {
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if (xx < 0 || xx >= Size || yy < 0 || yy >= Size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunction(xx, yy, dist != 2 && dist != 4);
                }
        }

        private void DrawFormatBits(int mask)
        {
            int data = (int)Ecc << 3 | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = (data << 10 | rem) ^ 0x5412;
            for (int i = 0; i <= 5; i++) SetFunction(8, i, Bit(bits, i));
            SetFunction(8, 7, Bit(bits, 6));
            SetFunction(8, 8, Bit(bits, 7));
            SetFunction(7, 8, Bit(bits, 8));
            for (int i = 9; i < 15; i++) SetFunction(14 - i, 8, Bit(bits, i));
            for (int i = 0; i < 8; i++) SetFunction(Size - 1 - i, 8, Bit(bits, i));
            for (int i = 8; i < 15; i++) SetFunction(8, Size - 15 + i, Bit(bits, i));
            SetFunction(8, Size - 8, true);   // dark module
        }

        private static bool Bit(int x, int i) { return ((x >> i) & 1) != 0; }

        private void DrawCodewords(byte[] data)
        {
            int i = 0;
            for (int right = Size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < Size; vert++)
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? Size - 1 - vert : vert;
                        if (!_function[y, x] && i < data.Length * 8)
                        {
                            _modules[y, x] = Bit(data[i >> 3], 7 - (i & 7));
                            i++;
                        }
                    }
            }
        }

        private void ApplyMask(int m)
        {
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    if (_function[y, x]) continue;
                    bool invert;
                    switch (m)
                    {
                        case 0: invert = (x + y) % 2 == 0; break;
                        case 1: invert = y % 2 == 0; break;
                        case 2: invert = x % 3 == 0; break;
                        case 3: invert = (x + y) % 3 == 0; break;
                        case 4: invert = (x / 3 + y / 2) % 2 == 0; break;
                        case 5: invert = x * y % 2 + x * y % 3 == 0; break;
                        case 6: invert = (x * y % 2 + x * y % 3) % 2 == 0; break;
                        default: invert = ((x + y) % 2 + x * y % 3) % 2 == 0; break;
                    }
                    if (invert) _modules[y, x] = !_modules[y, x];
                }
        }

        private int Penalty()
        {
            int p = 0, dark = 0;
            for (int pass = 0; pass < 2; pass++)            // rule 1: runs of 5+ in rows / columns
                for (int a = 0; a < Size; a++)
                {
                    int run = 1;
                    for (int b = 1; b < Size; b++)
                    {
                        bool cur = pass == 0 ? _modules[a, b] : _modules[b, a];
                        bool prev = pass == 0 ? _modules[a, b - 1] : _modules[b - 1, a];
                        if (cur == prev) { run++; if (run == 5) p += 3; else if (run > 5) p++; }
                        else run = 1;
                    }
                }
            for (int y = 0; y + 1 < Size; y++)              // rule 2: 2x2 blocks
                for (int x = 0; x + 1 < Size; x++)
                {
                    bool c = _modules[y, x];
                    if (c == _modules[y, x + 1] && c == _modules[y + 1, x] && c == _modules[y + 1, x + 1]) p += 3;
                }
            bool[] f1 = { true, false, true, true, true, false, true, false, false, false, false };
            bool[] f2 = { false, false, false, false, true, false, true, true, true, false, true };
            for (int pass = 0; pass < 2; pass++)            // rule 3: finder-like patterns
                for (int a = 0; a < Size; a++)
                    for (int b = 0; b + 11 <= Size; b++)
                    {
                        bool m1 = true, m2 = true;
                        for (int k = 0; k < 11; k++)
                        {
                            bool v = pass == 0 ? _modules[a, b + k] : _modules[b + k, a];
                            if (v != f1[k]) m1 = false;
                            if (v != f2[k]) m2 = false;
                        }
                        if (m1) p += 40;
                        if (m2) p += 40;
                    }
            foreach (bool m in _modules) if (m) dark++;     // rule 4: dark/light balance
            int total = Size * Size;
            p += Math.Abs(dark * 20 - total * 10) / total * 10;
            return p;
        }

        /// <summary>Renders black-on-white with a 4-module quiet zone.</summary>
        public Bitmap ToBitmap(int scale)
        {
            int border = 4, px = (Size + border * 2) * scale;
            var bmp = new Bitmap(px, px);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                        if (_modules[y, x]) g.FillRectangle(Brushes.Black, (x + border) * scale, (y + border) * scale, scale, scale);
            }
            return bmp;
        }
    }
}
