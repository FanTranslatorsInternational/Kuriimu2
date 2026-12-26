using System.Buffers.Binary;
using K4os.Compression.LZ4;

namespace plugin_nis_switch.Common
{
    /// <summary>
    /// YKCMP_V1 container. Version 4 is the classic NIS LZ, version 9 is a raw LZ4 block.
    /// Header: "YKCMP_V1", u32 version, u32 total size (header + payload), u32 decompressed size.
    /// </summary>
    static class Ykcmp
    {
        public const int HeaderSize = 0x14;
        private static readonly byte[] Magic = "YKCMP_V1"u8.ToArray();

        public static bool IsYkcmp(byte[] data, int offset)
        {
            return offset >= 0 && offset + HeaderSize <= data.Length && data.AsSpan(offset, 8).SequenceEqual(Magic);
        }

        public static int FindYkcmp(byte[] data, int start)
        {
            int index = data.AsSpan(start).IndexOf(Magic);
            return index < 0 ? -1 : start + index;
        }

        public static int GetVersion(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 8));
        public static int GetTotalSize(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 12));
        public static int GetDecompressedSize(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 16));

        public static byte[] Decompress(byte[] data, int offset)
        {
            if (!IsYkcmp(data, offset))
                throw new InvalidOperationException("Not a YKCMP_V1 blob.");

            int version = GetVersion(data, offset);
            int totalSize = GetTotalSize(data, offset);
            int decompressedSize = GetDecompressedSize(data, offset);

            int payloadSize = Math.Min(totalSize, data.Length - offset) - HeaderSize;
            var payload = data.AsSpan(offset + HeaderSize, payloadSize);

            switch (version)
            {
                case 4:
                    return DecompressV4(payload, decompressedSize);

                case 9:
                    var output = new byte[decompressedSize];
                    int written = LZ4Codec.Decode(payload, output);
                    if (written < 0)
                        throw new InvalidOperationException("Invalid LZ4 data in YKCMP blob.");
                    return output;

                default:
                    throw new InvalidOperationException($"Unsupported YKCMP version {version}.");
            }
        }

        public static byte[] Compress(byte[] data, int version)
        {
            byte[] payload;
            switch (version)
            {
                case 4:
                    payload = CompressV4(data);
                    break;

                case 9:
                    var buffer = new byte[LZ4Codec.MaximumOutputSize(data.Length)];
                    int length = LZ4Codec.Encode(data, buffer, LZ4Level.L12_MAX);
                    payload = buffer.AsSpan(0, length).ToArray();
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported YKCMP version {version}.");
            }

            var result = new byte[HeaderSize + payload.Length];
            Magic.CopyTo(result, 0);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), version);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), result.Length);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), data.Length);
            payload.CopyTo(result, HeaderSize);

            return result;
        }

        private static byte[] DecompressV4(ReadOnlySpan<byte> comp, int decompressedSize)
        {
            var output = new byte[decompressedSize];
            int ip = 0, op = 0;

            while (op < decompressedSize && ip < comp.Length)
            {
                int token = comp[ip++];
                if (token < 0x80)
                {
                    int count = Math.Min(token, decompressedSize - op);
                    comp.Slice(ip, count).CopyTo(output.AsSpan(op));
                    ip += token;
                    op += count;
                    continue;
                }

                int size, behind;
                if (token < 0xC0)
                {
                    size = (token >> 4) - 7;
                    behind = (token & 0xF) + 1;
                }
                else if (token < 0xE0)
                {
                    size = token - 0xBE;
                    behind = comp[ip++] + 1;
                }
                else
                {
                    int t2 = comp[ip++];
                    int t3 = comp[ip++];
                    size = (token << 4) + (t2 >> 4) - 0xDFD;
                    behind = ((t2 & 0xF) << 8) + t3 + 1;
                }

                int src = op - behind;
                for (int i = 0; i < size && op < decompressedSize; i++)
                    output[op++] = output[src++];
            }

            return output;
        }

        // Greedy hash-chain compressor; same token encoding and cost model as fadIm.cpp.
        private static byte[] CompressV4(byte[] data)
        {
            const int window = 0x1000;
            const int maxMatch = 0x202;
            const int maxDepth = 48;

            int n = data.Length;
            var output = new List<byte>(n / 2 + 16);
            var head = new int[1 << 16];
            var prev = new int[n];
            Array.Fill(head, -1);

            int Hash(int pos) => ((data[pos] << 8) ^ (data[pos + 1] << 4) ^ data[pos + 2]) & 0xFFFF;

            void Insert(int pos)
            {
                if (pos + 3 > n)
                    return;
                int h = Hash(pos);
                prev[pos] = head[h];
                head[h] = pos;
            }

            void FlushLiterals(int start, int end)
            {
                while (start < end)
                {
                    int count = Math.Min(0x7F, end - start);
                    output.Add((byte)count);
                    for (int i = 0; i < count; i++)
                        output.Add(data[start + i]);
                    start += count;
                }
            }

            int dp = 0, literalStart = 0;
            while (dp < n)
            {
                int bestSize = 0, bestBehind = 0;
                if (dp + 3 <= n)
                {
                    int limit = Math.Min(maxMatch, n - dp);
                    int candidate = head[Hash(dp)];
                    int depth = 0;
                    while (candidate >= 0 && dp - candidate <= window && depth++ < maxDepth)
                    {
                        int j = 0;
                        while (j < limit && data[candidate + j] == data[dp + j])
                            j++;

                        if (j > bestSize)
                        {
                            bestSize = j;
                            bestBehind = dp - candidate;
                            if (j >= limit)
                                break;
                        }

                        candidate = prev[candidate];
                    }
                }

                int emit = 0;
                if (bestSize >= 2 && bestSize <= 4 && bestBehind <= 0x10)
                    emit = 1;
                else if (bestSize >= 3 && bestSize <= 0x21 && bestBehind <= 0x100)
                    emit = 2;
                else if (bestSize >= 4)
                    emit = 3;

                if (emit == 0)
                {
                    Insert(dp);
                    dp++;
                    continue;
                }

                FlushLiterals(literalStart, dp);

                int b = bestBehind - 1;
                switch (emit)
                {
                    case 1:
                        output.Add((byte)((bestSize << 4) + 0x70 + b));
                        break;

                    case 2:
                        output.Add((byte)(bestSize + 0xBE));
                        output.Add((byte)b);
                        break;

                    default:
                        int tmp = bestSize + 0xE00 - 3;
                        output.Add((byte)(tmp >> 4));
                        output.Add((byte)(((tmp & 0xF) << 4) + (b >> 8)));
                        output.Add((byte)(b & 0xFF));
                        break;
                }

                int end = dp + bestSize;
                for (int pos = dp; pos < end; pos++)
                    Insert(pos);

                dp = end;
                literalStart = dp;
            }

            FlushLiterals(literalStart, n);
            return output.ToArray();
        }
    }
}
