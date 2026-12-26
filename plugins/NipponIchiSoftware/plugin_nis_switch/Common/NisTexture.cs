using System.Buffers.Binary;

namespace plugin_nis_switch.Common
{
    enum NisTextureFormat
    {
        Rgba8 = 0,
        Bc1 = 1,
        Bc2 = 2,
        Bc3 = 3,
        Bc7 = 4
    }

    enum NisTextureLayout
    {
        /// <summary>NMPLTEX1 header with size fields at 0x2C/0x30, header size at 0x34, swizzle at 0x38 (newer engine).</summary>
        Nmpl,

        /// <summary>NMPLTEX1 header with swizzle at 0x30 and data at 0x80 (Shin Hayarigami .nltx).</summary>
        NmplLegacy,

        /// <summary>Inline texture header inside a .fad entry, data at 0x30 (Shin Hayarigami .fad).</summary>
        FadInline
    }

    /// <summary>
    /// A single NIS texture blob: header + YKCMP compressed, GOB swizzled pixel data.
    /// Holds the original bytes so unchanged textures are written back untouched.
    /// </summary>
    class NisTexture
    {
        private static readonly byte[] NmplMagic = "NMPLTEX1"u8.ToArray();

        /// <summary>The complete original blob (for .fad entries: the whole entry).</summary>
        public byte[] Blob { get; private set; }

        /// <summary>Offset of the texture header inside <see cref="Blob"/>.</summary>
        public int Base { get; }

        public NisTextureLayout Layout { get; }
        public NisTextureFormat Format { get; }
        public int Width { get; }
        public int Height { get; }
        public int SwizzleType { get; }
        public int SwizzleExpand { get; }

        public int DataOffset { get; private set; }

        // Derived layout
        public int BlockDim => Format == NisTextureFormat.Rgba8 ? 1 : 4;
        public int UnitBytes => Format switch
        {
            NisTextureFormat.Rgba8 => 4,
            NisTextureFormat.Bc1 => 8,
            _ => 16
        };

        public int ImageWidth { get; }
        public int ImageHeight { get; }
        private readonly int _gridWidthUnits;

        private NisTexture(byte[] blob, int baseOffset, NisTextureLayout layout, NisTextureFormat format, int width, int height,
            int swizzleType, int swizzleExpand, int dataOffset)
        {
            Blob = blob;
            Base = baseOffset;
            Layout = layout;
            Format = format;
            Width = width;
            Height = height;
            SwizzleType = swizzleType;
            SwizzleExpand = swizzleExpand;
            DataOffset = dataOffset;

            int bl = BlockDim;
            int blockSize = swizzleExpand * 64;

            if (layout == NisTextureLayout.Nmpl)
            {
                int sww = width, swh = height;
                if (swizzleType >= 3 && blockSize > 0 && format != NisTextureFormat.Rgba8)
                {
                    sww = AlignUp(sww, blockSize);
                    swh = AlignUp(swh, blockSize);
                }

                sww = AlignUp(sww, bl);
                _gridWidthUnits = sww / bl;

                ImageWidth = width;
                ImageHeight = height;
            }
            else
            {
                // fadEx.cpp / nltxEx.cpp rules: the stored texture covers a rounded-up size.
                int w = width, h = height;
                if (layout == NisTextureLayout.FadInline)
                {
                    w = AlignUp(w, 16);
                    h = AlignUp(h, 16);
                }

                h = RoundHeight(h, layout == NisTextureLayout.FadInline ? swizzleExpand : -1);
                w = RoundWidth(w, swizzleExpand);

                int sww = w;
                if (swizzleType >= 3 && blockSize > 0 && format != NisTextureFormat.Rgba8)
                    sww = AlignUp(sww, blockSize);

                _gridWidthUnits = sww / bl;
                ImageWidth = w;
                ImageHeight = h;
            }
        }

        public int OutWidthUnits => (ImageWidth + BlockDim - 1) / BlockDim;
        public int OutHeightUnits => (ImageHeight + BlockDim - 1) / BlockDim;
        public int BlockHeight => 1 << SwizzleType;

        #region Parsing

        public static bool IsNmpl(byte[] blob, int offset) =>
            offset + 0x40 <= blob.Length && blob.AsSpan(offset, 8).SequenceEqual(NmplMagic);

        /// <summary>Try to parse a texture whose header starts at <paramref name="offset"/>.</summary>
        public static NisTexture TryParse(byte[] blob, int offset)
        {
            if (IsNmpl(blob, offset))
                return ParseNmpl(blob, offset);

            return null;
        }

        /// <summary>Parse a .fad texture entry (type 0).</summary>
        public static NisTexture TryParseFadEntry(byte[] blob)
        {
            // Newer engine: 0x40 byte outer header, NMPLTEX1 follows.
            if (IsNmpl(blob, 0x40))
                return ParseNmpl(blob, 0x40);

            // Shin Hayarigami: inline header, YKCMP at 0x30.
            if (blob.Length > 0x30 + Ykcmp.HeaderSize && Ykcmp.IsYkcmp(blob, 0x30))
            {
                int width = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(0x18));
                int height = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(0x1A));
                int textureType = blob[0x20];
                int swizzleType = blob[0x28];
                int swizzleExpand = blob[0x29];

                NisTextureFormat? format = textureType switch
                {
                    0 => NisTextureFormat.Rgba8,
                    4 => NisTextureFormat.Bc1,
                    5 => NisTextureFormat.Bc2,
                    6 => NisTextureFormat.Bc3,
                    7 => NisTextureFormat.Bc7,
                    _ => null
                };

                if (format is null || swizzleType is < 0 or > 5 || width == 0 || height == 0)
                    return null;

                return new NisTexture(blob, 0, NisTextureLayout.FadInline, format.Value, width, height, swizzleType, swizzleExpand, 0x30);
            }

            return null;
        }

        private static NisTexture ParseNmpl(byte[] blob, int b)
        {
            int formatId = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(b + 0x14));
            int width = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(b + 0x18));
            int height = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(b + 0x1C));

            NisTextureFormat? format = formatId switch
            {
                1 => NisTextureFormat.Rgba8,
                2 => NisTextureFormat.Bc2,
                4 => NisTextureFormat.Bc1,
                5 => NisTextureFormat.Bc3,
                6 => NisTextureFormat.Bc7,
                _ => null
            };

            if (format is null || width <= 0 || height <= 0)
                return null;

            // Newer layout: header size at 0x34 points to the YKCMP data.
            int headerSize = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(b + 0x34));
            int swt = blob[b + 0x38];
            int swe = blob[b + 0x39];
            if (headerSize is > 0 and < 0x1000 && Ykcmp.IsYkcmp(blob, b + headerSize) && swt <= 5)
            {
                // The format id is not always reliable (e.g. Bar Stella Abyss uses id 2 for 32 bit textures),
                // so prefer the format whose swizzled size matches the decompressed size.
                int decompressedSize = Ykcmp.GetDecompressedSize(blob, b + headerSize);
                NisTextureFormat best = format.Value;
                if (NmplSwizzledSize(best, width, height, swt, swe) != decompressedSize)
                {
                    foreach (NisTextureFormat candidate in new[] { NisTextureFormat.Rgba8, NisTextureFormat.Bc7, NisTextureFormat.Bc3, NisTextureFormat.Bc1 })
                    {
                        if (NmplSwizzledSize(candidate, width, height, swt, swe) == decompressedSize)
                        {
                            best = candidate;
                            break;
                        }
                    }
                }

                return new NisTexture(blob, b, NisTextureLayout.Nmpl, best, width, height, swt, swe, b + headerSize);
            }

            // Legacy layout (nltxEx.cpp): swizzle at 0x30, data at 0x80.
            swt = blob[b + 0x30];
            swe = blob[b + 0x31];
            int data = Ykcmp.IsYkcmp(blob, b + 0x80) ? b + 0x80 : Ykcmp.FindYkcmp(blob, b + 0x40);
            if (data < 0 || swt > 5)
                return null;

            return new NisTexture(blob, b, NisTextureLayout.NmplLegacy, format.Value, width, height, swt, swe, data);
        }

        #endregion

        /// <summary>Size of the swizzled data for the newer NMPLTEX1 layout (the NIS archive tool's _tex_grid).</summary>
        private static long NmplSwizzledSize(NisTextureFormat format, int width, int height, int swizzleType, int swizzleExpand)
        {
            int bl = format == NisTextureFormat.Rgba8 ? 1 : 4;
            int unit = format switch { NisTextureFormat.Rgba8 => 4, NisTextureFormat.Bc1 => 8, _ => 16 };
            int blockSize = swizzleExpand * 64;

            int sww = width, swh = height;
            if (swizzleType >= 3 && blockSize > 0 && format != NisTextureFormat.Rgba8)
            {
                sww = AlignUp(sww, blockSize);
                swh = AlignUp(swh, blockSize);
            }

            int gw = AlignUp(sww, bl) / bl;
            int gh = AlignUp(swh, bl) / bl;
            int blockHeight = 1 << swizzleType;
            int gobHeight = blockHeight * 8;
            long ghFull = (long)AlignUp(gh, gobHeight);
            long widthInGobs = (gw * (long)unit + 63) / 64;

            return 512L * blockHeight * widthInGobs * (ghFull / gobHeight);
        }

        #region Pixel data

        /// <summary>Returns the deswizzled pixel/block data, row-major, OutWidthUnits x OutHeightUnits.</summary>
        public byte[] GetLinearData()
        {
            byte[] swizzled = Ykcmp.Decompress(Blob, DataOffset);
            return GobSwizzle.Deswizzle(swizzled, _gridWidthUnits, UnitBytes, BlockHeight, OutWidthUnits, OutHeightUnits);
        }

        /// <summary>Re-swizzles and recompresses <paramref name="linear"/>, rebuilding <see cref="Blob"/>.</summary>
        public void SetLinearData(byte[] linear)
        {
            int version = Ykcmp.GetVersion(Blob, DataOffset);
            int swizzledSize = Ykcmp.GetDecompressedSize(Blob, DataOffset);

            byte[] swizzled = GobSwizzle.Swizzle(linear, swizzledSize, _gridWidthUnits, UnitBytes, BlockHeight, OutWidthUnits, OutHeightUnits);
            byte[] compressed = Ykcmp.Compress(swizzled, version);

            byte[] head = Blob.AsSpan(0, DataOffset).ToArray();
            byte[] result;

            switch (Layout)
            {
                case NisTextureLayout.Nmpl:
                    // NMPLTEX1: +0x2C decompressed size, +0x30 YKCMP size.
                    result = Concat(head, compressed, 0);
                    BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(Base + 0x2C), swizzled.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(Base + 0x30), compressed.Length);

                    if (Base == 0x40)
                    {
                        // .fad outer header: +0x08 total entry size, +0x20 NMPL section size.
                        int sectionSize = result.Length - Base;
                        result = Concat(result, [], AlignUp(result.Length, 16) - result.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x08), result.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x20), sectionSize);
                    }
                    break;

                case NisTextureLayout.FadInline:
                    // fadIm.cpp: +0x08 entry size (16 aligned), +0x10 YKCMP size.
                    int entrySize = AlignUp(compressed.Length + 0x30, 16);
                    result = Concat(head, compressed, entrySize - head.Length - compressed.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x08), entrySize);
                    BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0x10), compressed.Length);
                    break;

                default:
                    // nltxIm.cpp keeps the 0x80 byte header as is.
                    result = Concat(head, compressed, 0);
                    break;
            }

            Blob = result;
        }

        #endregion

        #region Helpers

        private static byte[] Concat(byte[] a, byte[] b, int padding)
        {
            var result = new byte[a.Length + b.Length + Math.Max(0, padding)];
            a.CopyTo(result, 0);
            b.CopyTo(result, a.Length);
            return result;
        }

        private static int AlignUp(int value, int alignment) => alignment <= 0 ? value : (value + alignment - 1) / alignment * alignment;

        private static int UpToPowerOf2(int v)
        {
            v--;
            v |= v >> 1;
            v |= v >> 2;
            v |= v >> 4;
            v |= v >> 8;
            v |= v >> 16;
            return v + 1;
        }

        private static int RoundHeight(int height, int swizzleExpand)
        {
            if (swizzleExpand == 3)
                return AlignUp(height, 128);
            if (height <= 256)
                return UpToPowerOf2(height);
            return AlignUp(height, 256);
        }

        private static int RoundWidth(int width, int swizzleExpand)
        {
            if (swizzleExpand == 0 || width < 256)
                return width;
            return AlignUp(width, 256);
        }

        #endregion
    }
}
