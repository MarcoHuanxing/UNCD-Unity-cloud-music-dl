using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace NCMDownloader
{
    /// <summary>
    /// Zero-dependency ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1-10)
    /// and Unity Texture2D renderer for in-Editor QR login.
    /// </summary>
    public static class NCMQrCode
    {
        // ISO/IEC 18004 Table 9 parameters for ECC Level M, Versions 1..10:
        // { totalCodewords, ecCodewordsPerBlock, numBlocks }
        private static readonly int[,] VersionTableM =
        {
            {  26, 10, 1 }, // V1  (21x21, max  14 bytes)
            {  44, 16, 1 }, // V2  (25x25, max  26 bytes)
            {  70, 26, 1 }, // V3  (29x29, max  42 bytes)
            { 100, 18, 2 }, // V4  (33x33, max  62 bytes)
            { 134, 24, 2 }, // V5  (37x37, max  84 bytes)
            { 172, 16, 4 }, // V6  (41x41, max 106 bytes)
            { 196, 18, 4 }, // V7  (45x45, max 122 bytes)
            { 242, 22, 4 }, // V8  (49x49, max 152 bytes)
            { 292, 22, 5 }, // V9  (53x53, max 180 bytes)
            { 346, 26, 5 }, // V10 (57x57, max 213 bytes)
        };

        private static readonly int[][] AlignmentPositions =
        {
            new int[0],
            new[] { 6, 18 },
            new[] { 6, 22 },
            new[] { 6, 26 },
            new[] { 6, 30 },
            new[] { 6, 34 },
            new[] { 6, 22, 38 },
            new[] { 6, 24, 42 },
            new[] { 6, 26, 46 },
            new[] { 6, 28, 50 },
        };

        /// <summary>
        /// Encodes UTF-8 text into a QR module matrix [row, col] (true = dark module).
        /// </summary>
        public static bool[,] Encode(string text)
        {
            if (string.IsNullOrEmpty(text))
                throw new ArgumentException("QR 编码内容不能为空。", "text");

            byte[] payload = Encoding.UTF8.GetBytes(text);
            int version = SelectVersion(payload.Length);
            if (version < 1)
                throw new InvalidOperationException("二维码内容过长，超出当前支持上限 (213 字节)。");

            int totalCodewords = VersionTableM[version - 1, 0];
            int ecPerBlock = VersionTableM[version - 1, 1];
            int numBlocks = VersionTableM[version - 1, 2];
            int totalDataCodewords = totalCodewords - ecPerBlock * numBlocks;

            byte[] dataCodewords = BuildDataCodewords(payload, version, totalDataCodewords);
            byte[] allCodewords = AppendEccAndInterleave(dataCodewords, totalCodewords, ecPerBlock, numBlocks);

            int size = version * 4 + 17;
            bool[,] modules = new bool[size, size];
            bool[,] isFunction = new bool[size, size];

            DrawFunctionPatterns(modules, isFunction, version, size);
            DrawCodewords(modules, isFunction, allCodewords, size);

            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(modules, isFunction, mask, size);
                DrawFormatBits(modules, isFunction, mask, size);
                int penalty = ComputePenaltyScore(modules, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                }
                ApplyMask(modules, isFunction, mask, size); // Unmask (XOR is self-inverse)
            }

            ApplyMask(modules, isFunction, bestMask, size);
            DrawFormatBits(modules, isFunction, bestMask, size);
            return modules;
        }

        /// <summary>
        /// Renders a QR module matrix into a crisp Unity Texture2D (must be called on the main thread).
        /// </summary>
        public static Texture2D CreateTexture(bool[,] modules, int pixelsPerModule = 6, int quietZone = 4)
        {
            if (modules == null) return null;
            int n = modules.GetLength(0);
            int scale = Mathf.Max(1, pixelsPerModule);
            int border = Mathf.Max(2, quietZone);
            int texSize = (n + border * 2) * scale;

            var tex = new Texture2D(texSize, texSize, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };

            Color32 white = new Color32(255, 255, 255, 255);
            Color32 black = new Color32(18, 18, 22, 255);
            Color32[] pixels = new Color32[texSize * texSize];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = white;

            for (int row = 0; row < n; row++)
            {
                for (int col = 0; col < n; col++)
                {
                    if (!modules[row, col]) continue;
                    int x0 = (col + border) * scale;
                    // Flip vertically: QR row 0 is at the top, Unity Texture2D y=0 is at the bottom.
                    int yTop = texSize - 1 - (row + border) * scale;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        int py = yTop - dy;
                        int rowStart = py * texSize + x0;
                        for (int dx = 0; dx < scale; dx++)
                            pixels[rowStart + dx] = black;
                    }
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        // -----------------------------------------------------------------
        // Bitstream & Reed-Solomon ECC
        // -----------------------------------------------------------------

        private static int SelectVersion(int byteCount)
        {
            for (int v = 1; v <= 10; v++)
            {
                int total = VersionTableM[v - 1, 0];
                int ec = VersionTableM[v - 1, 1];
                int blocks = VersionTableM[v - 1, 2];
                int dataBytes = total - ec * blocks;
                int headerBits = v <= 9 ? 4 + 8 : 4 + 16; // Mode (4) + CharCount (8 or 16)
                int capacityBits = dataBytes * 8;
                if (headerBits + byteCount * 8 <= capacityBits)
                    return v;
            }
            return -1;
        }

        private static byte[] BuildDataCodewords(byte[] payload, int version, int totalDataCodewords)
        {
            var bits = new List<bool>(totalDataCodewords * 8);
            AppendBits(bits, 0x4, 4); // Byte mode indicator
            AppendBits(bits, payload.Length, version <= 9 ? 8 : 16);
            for (int i = 0; i < payload.Length; i++)
                AppendBits(bits, payload[i], 8);

            int capacityBits = totalDataCodewords * 8;
            int termLen = Math.Min(4, capacityBits - bits.Count);
            AppendBits(bits, 0, termLen);
            while (bits.Count % 8 != 0)
                bits.Add(false);

            byte[] padBytes = { 0xEC, 0x11 };
            int padIdx = 0;
            while (bits.Count < capacityBits)
            {
                AppendBits(bits, padBytes[padIdx & 1], 8);
                padIdx++;
            }

            byte[] result = new byte[totalDataCodewords];
            for (int i = 0; i < bits.Count; i++)
            {
                if (bits[i])
                    result[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            }
            return result;
        }

        private static void AppendBits(List<bool> bits, int value, int length)
        {
            for (int i = length - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }

        private static byte[] AppendEccAndInterleave(
            byte[] data,
            int totalCodewords,
            int ecPerBlock,
            int numBlocks)
        {
            int numLongBlocks = data.Length % numBlocks;
            int numShortBlocks = numBlocks - numLongBlocks;
            int shortDataLen = data.Length / numBlocks;
            int maxDataLen = shortDataLen + (numLongBlocks > 0 ? 1 : 0);

            byte[] rsDivisor = ComputeReedSolomonDivisor(ecPerBlock);
            byte[][] dataBlocks = new byte[numBlocks][];
            byte[][] ecBlocks = new byte[numBlocks][];

            int offset = 0;
            for (int b = 0; b < numBlocks; b++)
            {
                int len = b < numShortBlocks ? shortDataLen : shortDataLen + 1;
                byte[] blk = new byte[len];
                Buffer.BlockCopy(data, offset, blk, 0, len);
                offset += len;
                dataBlocks[b] = blk;
                ecBlocks[b] = ComputeReedSolomonRemainder(blk, rsDivisor);
            }

            byte[] interleaved = new byte[totalCodewords];
            int pos = 0;
            for (int i = 0; i < maxDataLen; i++)
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    if (i < dataBlocks[b].Length)
                        interleaved[pos++] = dataBlocks[b][i];
                }
            }
            for (int i = 0; i < ecPerBlock; i++)
            {
                for (int b = 0; b < numBlocks; b++)
                    interleaved[pos++] = ecBlocks[b][i];
            }
            return interleaved;
        }

        private static byte[] ComputeReedSolomonDivisor(int degree)
        {
            byte[] result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = (byte)GfMultiply(result[j], root);
                    if (j + 1 < degree)
                        result[j] ^= result[j + 1];
                }
                root = GfMultiply(root, 0x02);
            }
            return result;
        }

        private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
        {
            int deg = divisor.Length;
            byte[] rem = new byte[deg];
            for (int i = 0; i < data.Length; i++)
            {
                int factor = data[i] ^ rem[0];
                Array.Copy(rem, 1, rem, 0, deg - 1);
                rem[deg - 1] = 0;
                for (int j = 0; j < deg; j++)
                    rem[j] ^= (byte)GfMultiply(divisor[j], factor);
            }
            return rem;
        }

        private static int GfMultiply(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return z;
        }

        // -----------------------------------------------------------------
        // Matrix Construction, Masking & Penalty Evaluation
        // -----------------------------------------------------------------

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int size)
        {
            // Timing patterns
            for (int i = 0; i < size; i++)
            {
                SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
                SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
            }

            // Three finder patterns + white separators
            DrawFinderPattern(modules, isFunction, 3, 3, size);
            DrawFinderPattern(modules, isFunction, size - 4, 3, size);
            DrawFinderPattern(modules, isFunction, 3, size - 4, size);

            // Alignment patterns
            int[] align = AlignmentPositions[version - 1];
            for (int i = 0; i < align.Length; i++)
            {
                for (int j = 0; j < align.Length; j++)
                {
                    if ((i == 0 && j == 0) ||
                        (i == 0 && j == align.Length - 1) ||
                        (i == align.Length - 1 && j == 0))
                        continue;
                    DrawAlignmentPattern(modules, isFunction, align[i], align[j]);
                }
            }

            // Reserve format info areas & dark module
            DrawFormatBits(modules, isFunction, 0, size);

            // Version info blocks (Version >= 7)
            if (version >= 7)
                DrawVersionBits(modules, isFunction, version, size);
        }

        private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int cx, int cy, int size)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx;
                    int y = cy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    bool dark = dist != 2 && dist != 4;
                    SetFunctionModule(modules, isFunction, x, y, dark);
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunction, cx + dx, cy + dy, dist != 1);
                }
            }
        }

        private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int mask, int size)
        {
            // ECC Level M format indicator is 0b00
            int data = mask & 0x7;
            int rem = data;
            for (int i = 0; i < 10; i++)
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            // First copy around top-left finder
            for (int i = 0; i <= 5; i++)
                SetFunctionModule(modules, isFunction, 8, i, ((bits >> i) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, 7, ((bits >> 6) & 1) != 0);
            SetFunctionModule(modules, isFunction, 8, 8, ((bits >> 7) & 1) != 0);
            SetFunctionModule(modules, isFunction, 7, 8, ((bits >> 8) & 1) != 0);
            for (int i = 9; i < 15; i++)
                SetFunctionModule(modules, isFunction, 14 - i, 8, ((bits >> i) & 1) != 0);

            // Second copy around top-right and bottom-left finders
            for (int i = 0; i < 8; i++)
                SetFunctionModule(modules, isFunction, size - 1 - i, 8, ((bits >> i) & 1) != 0);
            for (int i = 8; i < 15; i++)
                SetFunctionModule(modules, isFunction, 8, size - 15 + i, ((bits >> i) & 1) != 0);

            // Always-dark module
            SetFunctionModule(modules, isFunction, 8, size - 8, true);
        }

        private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int version, int size)
        {
            int rem = version;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (version << 12) | rem;

            for (int i = 0; i < 18; i++)
            {
                bool dark = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunctionModule(modules, isFunction, a, b, dark);
                SetFunctionModule(modules, isFunction, b, a, dark);
            }
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] data, int size)
        {
            int bitIdx = 0;
            int totalBits = data.Length * 8;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                bool upward = ((right + 1) & 2) == 0;
                for (int vert = 0; vert < size; vert++)
                {
                    int y = upward ? size - 1 - vert : vert;
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        if (isFunction[y, x]) continue;
                        bool dark = false;
                        if (bitIdx < totalBits)
                            dark = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        modules[y, x] = dark;
                        bitIdx++;
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask, int size)
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (isFunction[y, x]) continue;
                    bool invert;
                    switch (mask)
                    {
                        case 0: invert = (x + y) % 2 == 0; break;
                        case 1: invert = y % 2 == 0; break;
                        case 2: invert = x % 3 == 0; break;
                        case 3: invert = (x + y) % 3 == 0; break;
                        case 4: invert = (x / 3 + y / 2) % 2 == 0; break;
                        case 5: invert = (x * y) % 2 + (x * y) % 3 == 0; break;
                        case 6: invert = ((x * y) % 2 + (x * y) % 3) % 2 == 0; break;
                        case 7: invert = ((x + y) % 2 + (x * y) % 3) % 2 == 0; break;
                        default: invert = false; break;
                    }
                    if (invert) modules[y, x] = !modules[y, x];
                }
            }
        }

        private static int ComputePenaltyScore(bool[,] modules, int size)
        {
            int penalty = 0;

            // Rule 1: Adjacent modules in row/col of same color
            for (int y = 0; y < size; y++)
            {
                int runLen = 1;
                for (int x = 1; x < size; x++)
                {
                    if (modules[y, x] == modules[y, x - 1])
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty += 1;
                    }
                    else runLen = 1;
                }
            }
            for (int x = 0; x < size; x++)
            {
                int runLen = 1;
                for (int y = 1; y < size; y++)
                {
                    if (modules[y, x] == modules[y - 1, x])
                    {
                        runLen++;
                        if (runLen == 5) penalty += 3;
                        else if (runLen > 5) penalty += 1;
                    }
                    else runLen = 1;
                }
            }

            // Rule 2: 2x2 blocks of same color
            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    bool c = modules[y, x];
                    if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                        penalty += 3;
                }
            }

            // Rule 3: Finder-like 1:1:3:1:1 patterns with 4 light modules on either side
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x <= size - 11; x++)
                {
                    if (MatchesFinderLikeRow(modules, y, x)) penalty += 40;
                }
            }
            for (int x = 0; x < size; x++)
            {
                for (int y = 0; y <= size - 11; y++)
                {
                    if (MatchesFinderLikeCol(modules, x, y)) penalty += 40;
                }
            }

            // Rule 4: Balance of dark and light modules
            int darkCount = 0;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                    if (modules[y, x]) darkCount++;
            }
            int total = size * size;
            int k = Math.Abs(darkCount * 20 - total * 10) / total;
            penalty += k * 10;

            return penalty;
        }

        private static bool MatchesFinderLikeRow(bool[,] m, int y, int x)
        {
            bool p1 = m[y, x] && !m[y, x + 1] && m[y, x + 2] && m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6] &&
                      !m[y, x + 7] && !m[y, x + 8] && !m[y, x + 9] && !m[y, x + 10];
            bool p2 = !m[y, x] && !m[y, x + 1] && !m[y, x + 2] && !m[y, x + 3] &&
                      m[y, x + 4] && !m[y, x + 5] && m[y, x + 6] && m[y, x + 7] && m[y, x + 8] && !m[y, x + 9] && m[y, x + 10];
            return p1 || p2;
        }

        private static bool MatchesFinderLikeCol(bool[,] m, int x, int y)
        {
            bool p1 = m[y, x] && !m[y + 1, x] && m[y + 2, x] && m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x] &&
                      !m[y + 7, x] && !m[y + 8, x] && !m[y + 9, x] && !m[y + 10, x];
            bool p2 = !m[y, x] && !m[y + 1, x] && !m[y + 2, x] && !m[y + 3, x] &&
                      m[y + 4, x] && !m[y + 5, x] && m[y + 6, x] && m[y + 7, x] && m[y + 8, x] && !m[y + 9, x] && m[y + 10, x];
            return p1 || p2;
        }

        private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int x, int y, bool dark)
        {
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }
    }
}
