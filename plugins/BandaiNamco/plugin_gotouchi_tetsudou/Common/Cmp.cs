using System.Buffers.Binary;
using System.IO.Compression;
using Kompression;

namespace plugin_gotouchi_tetsudou.Common
{
    /// <summary>
    /// "cmp\0" compression wrapper: magic, char[4] type ("zlib" / "lzma"), u32 compressed size, u32 decompressed size, data.
    /// LZMA data is raw: 1 byte properties, u32 dictionary size, stream.
    /// </summary>
    static class Cmp
    {
        public static bool IsCompressed(ReadOnlySpan<byte> data) => data.Length >= 16 && data[..4].SequenceEqual("cmp\0"u8);

        public static string GetType(byte[] data) => System.Text.Encoding.ASCII.GetString(data, 4, 4);

        public static byte[] Compress(string type, byte[] data)
        {
            byte[] payload;
            switch (type)
            {
                case "zlib":
                    var zlibOutput = new MemoryStream();
                    using (var zlib = new ZLibStream(zlibOutput, CompressionLevel.SmallestSize, true))
                        zlib.Write(data);
                    payload = zlibOutput.ToArray();
                    break;

                case "lzma":
                    // The encoder writes a .lzma stream (props, dictionary size, u64 size); the game stores it without the size.
                    var lzmaOutput = new MemoryStream();
                    Compressions.Lzma.Build().Compress(new MemoryStream(data), lzmaOutput);
                    byte[] lzma = lzmaOutput.ToArray();
                    payload = new byte[lzma.Length - 8];
                    lzma.AsSpan(0, 5).CopyTo(payload);
                    lzma.AsSpan(13).CopyTo(payload.AsSpan(5));
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported cmp compression '{type.TrimEnd('\0')}'.");
            }

            var result = new byte[16 + payload.Length];
            "cmp\0"u8.CopyTo(result);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), data.Length);
            payload.CopyTo(result, 16);
            return result;
        }

        public static byte[] Decompress(byte[] data)
        {
            string type = System.Text.Encoding.ASCII.GetString(data, 4, 4);
            int compressedSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
            int decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12));
            var payload = new MemoryStream(data, 16, Math.Min(compressedSize, data.Length - 16));

            var output = new MemoryStream(decompressedSize);
            switch (type)
            {
                case "zlib":
                    using (var zlib = new ZLibStream(payload, CompressionMode.Decompress))
                        zlib.CopyTo(output);
                    break;

                case "lzma":
                    // Turn the raw stream into a .lzma stream (props, dictionary size, u64 size) for the decoder.
                    var lzma = new MemoryStream();
                    lzma.Write(data, 16, 5);
                    Span<byte> size = stackalloc byte[8];
                    BinaryPrimitives.WriteInt64LittleEndian(size, decompressedSize);
                    lzma.Write(size);
                    lzma.Write(data, 21, Math.Min(compressedSize, data.Length - 16) - 5);
                    lzma.Position = 0;
                    Compressions.Lzma.Build().Decompress(lzma, output);
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported cmp compression '{type.TrimEnd('\0')}'.");
            }

            byte[] result = output.ToArray();
            if (result.Length != decompressedSize)
                Array.Resize(ref result, decompressedSize);
            return result;
        }
    }
}
