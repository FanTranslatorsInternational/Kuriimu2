using System.Buffers.Binary;
using System.Text;
using plugin_gotouchi_tetsudou.Common;

namespace plugin_gotouchi_tetsudou.Images
{
    /// <summary>
    /// One texture (BRTI) of a BNTX container. Offsets are absolute in <see cref="BntxFile.Data"/>.
    /// </summary>
    class BntxTexture
    {
        public int Brti;
        public string Name;
        public int Format;
        public int Width, Height, MipCount, ArrayLength, BlockHeightLog2;
        public byte[] ChannelSelect;
        public long[] MipOffsets;
        public long ImageSize;

        public int FormatType => Format >> 8;
        public int BlockDim => Tegra.BlockDim(FormatType);
        public int UnitBytes => Tegra.UnitBytes(FormatType);
        public long LayerStride => ArrayLength <= 1 ? ImageSize : ImageSize / ArrayLength;

        public List<(int wu, int hu, int bh)> Mips() =>
            Tegra.MipLayouts(Width, Height, MipCount, BlockDim, BlockHeightLog2).ToList();

        public int SwizzledLayerSize(int mip)
        {
            (int wu, int hu, int bh) = Mips()[mip];
            return Tegra.SwizzledSize(wu, hu, bh, UnitBytes);
        }
    }

    /// <summary>
    /// Switch BNTX texture container ("BNTX", "NX  ", BRTI texture infos, BRTD data, _RLT relocations).
    /// The container can sit inside another file (BFFNT glyph sheets); all pointers in it are relative
    /// to its own start.
    /// </summary>
    class BntxFile
    {
        public byte[] Data;
        public int Base;
        public int Length;
        public List<BntxTexture> Textures = [];

        public static bool IsBntx(ReadOnlySpan<byte> data) =>
            data.Length >= 0x40 && data[..4].SequenceEqual("BNTX"u8) && data.Slice(0x20, 4).SequenceEqual("NX  "u8);

        public static BntxFile Parse(byte[] data, int baseOffset = 0)
        {
            if (!IsBntx(data.AsSpan(baseOffset)))
                throw new InvalidOperationException("Not a BNTX texture container.");
            if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(baseOffset + 0xC)) != 0xFEFF)
                throw new InvalidOperationException("Big endian BNTX files aren't supported.");

            var file = new BntxFile
            {
                Data = data,
                Base = baseOffset,
                Length = (int)ReadU32(data, baseOffset + 0x1C)
            };

            int nx = baseOffset + 0x20;
            int count = (int)ReadU32(data, nx + 4);
            long infoArray = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(nx + 8));

            for (int i = 0; i < count; i++)
            {
                int b = baseOffset + (int)BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(baseOffset + (int)infoArray + i * 8));
                if (!data.AsSpan(b, 4).SequenceEqual("BRTI"u8))
                    throw new InvalidOperationException($"Texture {i} has no BRTI block.");

                var tex = new BntxTexture
                {
                    Brti = b,
                    MipCount = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(b + 0x16))),
                    Format = (int)ReadU32(data, b + 0x1C),
                    Width = (int)ReadU32(data, b + 0x24),
                    Height = (int)ReadU32(data, b + 0x28),
                    ArrayLength = Math.Max(1, (int)ReadU32(data, b + 0x30)),
                    BlockHeightLog2 = (int)ReadU32(data, b + 0x34) & 7,
                    ImageSize = ReadU32(data, b + 0x50),
                    ChannelSelect = data.AsSpan(b + 0x58, 4).ToArray()
                };

                long nameOffset = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(b + 0x60));
                tex.Name = ReadName(data, baseOffset + (int)nameOffset) ?? $"texture_{i}";

                long pointers = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(b + 0x70));
                tex.MipOffsets = new long[tex.MipCount];
                for (int m = 0; m < tex.MipCount; m++)
                    tex.MipOffsets[m] = baseOffset + BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(baseOffset + (int)pointers + m * 8));

                if (tex.UnitBytes == 0)
                    throw new InvalidOperationException($"Texture '{tex.Name}' uses unsupported format 0x{tex.Format:X4}.");

                file.Textures.Add(tex);
            }

            return file;
        }

        public byte[] GetLinear(BntxTexture tex, int layer, int mip)
        {
            (int wu, int hu, int bh) = tex.Mips()[mip];
            return Tegra.Deswizzle(Data, tex.MipOffsets[mip] + layer * tex.LayerStride, wu, hu, bh, tex.UnitBytes);
        }

        public void SetLinear(BntxTexture tex, int layer, int mip, byte[] linear)
        {
            (int wu, int hu, int bh) = tex.Mips()[mip];
            byte[] swizzled = Tegra.Swizzle(linear, wu, hu, bh, tex.UnitBytes);
            long offset = tex.MipOffsets[mip] + layer * tex.LayerStride;
            Array.Copy(swizzled, 0, Data, offset, Math.Min(swizzled.Length, Data.Length - offset));
        }

        /// <summary>
        /// Rebuilds a single texture container with a new number of array layers (used for BFFNT sheets).
        /// Each layer is the swizzled data of one sheet; only single-mip textures are supported.
        /// </summary>
        public byte[] RebuildLayers(IList<byte[]> swizzledLayers)
        {
            if (Textures.Count != 1 || Textures[0].MipCount != 1)
                throw new InvalidOperationException("Only single texture, single mip containers can change their layer count.");

            BntxTexture tex = Textures[0];
            int dataStart = (int)(tex.MipOffsets[0] - Base);
            int layerSize = (int)tex.LayerStride;
            int brtd = dataStart - 0x10;
            int rlt = (int)ReadU32(Data, Base + 0x18);
            int rltLength = Length - rlt;

            if (!Data.AsSpan(Base + brtd, 4).SequenceEqual("BRTD"u8) || !Data.AsSpan(Base + rlt, 4).SequenceEqual("_RLT"u8))
                throw new InvalidOperationException("Unexpected BNTX layout.");

            int newDataSize = layerSize * swizzledLayers.Count;
            int newRlt = dataStart + newDataSize;
            var output = new byte[newRlt + rltLength];

            Array.Copy(Data, Base, output, 0, dataStart);
            for (int i = 0; i < swizzledLayers.Count; i++)
                Array.Copy(swizzledLayers[i], 0, output, dataStart + i * layerSize, Math.Min(layerSize, swizzledLayers[i].Length));
            Array.Copy(Data, Base + rlt, output, newRlt, rltLength);

            int brti = tex.Brti - Base;
            WriteU32(output, brti + 0x30, (uint)swizzledLayers.Count);
            WriteU32(output, brti + 0x50, (uint)newDataSize);
            BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(brtd + 8), newDataSize + 0x10);
            WriteU32(output, 0x18, (uint)newRlt);
            WriteU32(output, 0x1C, (uint)output.Length);

            // Relocation table: its own offset, and the size of the section holding BRTD.
            WriteU32(output, newRlt + 4, (uint)newRlt);
            int sectionCount = (int)ReadU32(output, newRlt + 8);
            for (int i = 0; i < sectionCount; i++)
            {
                int section = newRlt + 0x10 + i * 0x18;
                int sectionOffset = (int)ReadU32(output, section + 8);
                if (sectionOffset == brtd)
                    WriteU32(output, section + 12, (uint)(newDataSize + 0x10));
            }

            return output;
        }

        private static string ReadName(byte[] data, int offset)
        {
            if (offset <= 0 || offset + 2 > data.Length)
                return null;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
            if (length == 0 || offset + 2 + length > data.Length)
                return null;
            return Encoding.UTF8.GetString(data, offset + 2, length);
        }

        private static uint ReadU32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
        private static void WriteU32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
    }
}
