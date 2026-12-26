using System.Buffers.Binary;
using Kanvas;
using Kanvas.Contract.Encoding;
using Kanvas.Encoding;
using Kanvas.Swizzle;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Image;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Image;
using Konnect.Extensions;
using Konnect.Plugin.File.Image;
using SixLabors.ImageSharp;

namespace plugin_gotouchi_tetsudou.Images
{
    /// <summary>
    /// "_SubTEX" textures (.bftex): a small header followed by a Switch BNTX texture info block (BRTI)
    /// and its data (BRTD). Supports RGBA8, BGRA8 and BC1-BC5/BC7 with block linear swizzle and mip maps.
    /// </summary>
    class BftexTexture
    {
        public byte[] Data;
        public int Brti;
        public int Format;
        public int Width, Height, MipCount, BlockHeightLog2;
        public byte[] ChannelSelect;
        public long[] MipOffsets;

        public int FormatType => Format >> 8;
        public int BlockDim => FormatType is >= 0x1A and <= 0x20 ? 4 : 1;
        public int UnitBytes => FormatType switch
        {
            0x1A or 0x1D => 8,
            0x1B or 0x1C or 0x1E or 0x1F or 0x20 => 16,
            0x0B or 0x0C => 4,
            _ => 0
        };

        public static int FindBrti(byte[] data)
        {
            if (data.Length < 0x100 || !data.AsSpan(0, 8).SequenceEqual("_SubTEX "u8))
                return -1;
            int brti = data.AsSpan(0, 0x100).IndexOf("BRTI"u8);
            return brti;
        }

        public static BftexTexture Parse(byte[] data)
        {
            int b = FindBrti(data);
            if (b < 0)
                throw new InvalidOperationException("Not a _SubTEX texture.");

            var tex = new BftexTexture
            {
                Data = data,
                Brti = b,
                MipCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(b + 0x16)),
                Format = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(b + 0x1C)),
                Width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(b + 0x24)),
                Height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(b + 0x28)),
                BlockHeightLog2 = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(b + 0x34)) & 7,
                ChannelSelect = data.AsSpan(b + 0x58, 4).ToArray()
            };

            long ptrs = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(b + 0x70));
            tex.MipOffsets = new long[Math.Max(1, tex.MipCount)];
            for (int i = 0; i < tex.MipOffsets.Length; i++)
                tex.MipOffsets[i] = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan((int)ptrs + i * 8));

            if (tex.UnitBytes == 0)
                throw new InvalidOperationException($"Unsupported texture format 0x{tex.Format:X4}.");

            return tex;
        }

        public IColorEncoding GetEncoding()
        {
            byte[] c = ChannelSelect;
            bool lumAlpha = c[0] == 2 && c[1] == 2 && c[2] == 2;

            return FormatType switch
            {
                0x0B => new Rgba(8, 8, 8, 8, "ABGR"),
                0x0C => new Rgba(8, 8, 8, 8, "ARGB"),
                0x1A => ImageFormats.Dxt1(),
                0x1B => ImageFormats.Dxt3(),
                0x1C => ImageFormats.Dxt5(),
                0x1D => lumAlpha ? ImageFormats.Ati1L() : c[3] == 2 ? ImageFormats.Ati1A() : ImageFormats.Ati1(),
                0x1E => lumAlpha && c[3] == 3 ? ImageFormats.Ati2AL() : ImageFormats.Ati2(),
                0x20 => ImageFormats.Bc7(),
                _ => throw new InvalidOperationException($"Unsupported texture format 0x{Format:X4}.")
            };
        }

        // Per mip: (width units, height units, block height) following the Tegra X1 rules.
        public IEnumerable<(int widthUnits, int heightUnits, int blockHeight)> MipLayouts()
        {
            int linesPerBlockHeight = (1 << BlockHeightLog2) * 8;
            int shift = 0;
            for (int m = 0; m < MipOffsets.Length; m++)
            {
                int w = Math.Max(1, Width >> m), h = Math.Max(1, Height >> m);
                int wu = (w + BlockDim - 1) / BlockDim, hu = (h + BlockDim - 1) / BlockDim;
                if (m > 0 && Pow2RoundUp(hu) < linesPerBlockHeight)
                    shift++;
                yield return (wu, hu, 1 << Math.Max(0, BlockHeightLog2 - shift));
            }
        }

        private static int Pow2RoundUp(int v)
        {
            int r = 1;
            while (r < v)
                r <<= 1;
            return r;
        }

        public List<byte[]> GetLinearMips()
        {
            var result = new List<byte[]>();
            int m = 0;
            foreach ((int wu, int hu, int bh) in MipLayouts())
            {
                int size = SwizzledSize(wu, hu, bh);
                int offset = (int)MipOffsets[m++];
                var swizzled = new byte[size];
                Array.Copy(Data, offset, swizzled, 0, Math.Min(size, Data.Length - offset));
                result.Add(Deswizzle(swizzled, wu, hu, bh));
            }
            return result;
        }

        public void SetLinearMips(IList<byte[]> mips)
        {
            int m = 0;
            foreach ((int wu, int hu, int bh) in MipLayouts())
            {
                if (m >= mips.Count)
                    break;

                byte[] swizzled = Swizzle(mips[m], wu, hu, bh);
                int offset = (int)MipOffsets[m++];
                Array.Copy(swizzled, 0, Data, offset, Math.Min(swizzled.Length, Data.Length - offset));
            }
        }

        private int SwizzledSize(int wu, int hu, int bh)
        {
            int widthInGobs = (wu * UnitBytes + 63) / 64;
            int heightInBlocks = (hu + bh * 8 - 1) / (bh * 8);
            return widthInGobs * heightInBlocks * 512 * bh;
        }

        private byte[] Deswizzle(byte[] swizzled, int wu, int hu, int bh)
        {
            var linear = new byte[wu * hu * UnitBytes];
            for (int y = 0; y < hu; y++)
                for (int x = 0; x < wu; x++)
                {
                    int src = GobOffset(x, y, wu, bh);
                    if (src + UnitBytes <= swizzled.Length)
                        Buffer.BlockCopy(swizzled, src, linear, (y * wu + x) * UnitBytes, UnitBytes);
                }
            return linear;
        }

        private byte[] Swizzle(byte[] linear, int wu, int hu, int bh)
        {
            var swizzled = new byte[SwizzledSize(wu, hu, bh)];
            for (int y = 0; y < hu; y++)
                for (int x = 0; x < wu; x++)
                {
                    int src = (y * wu + x) * UnitBytes;
                    if (src + UnitBytes <= linear.Length)
                        Buffer.BlockCopy(linear, src, swizzled, GobOffset(x, y, wu, bh), UnitBytes);
                }
            return swizzled;
        }

        private int GobOffset(int x, int y, int wu, int bh)
        {
            int widthInGobs = (wu * UnitBytes + 63) / 64;
            int xb = x * UnitBytes;

            int off = (y / (bh * 8)) * widthInGobs * bh * 512;
            off += (xb / 64) * bh * 512;
            off += ((y % (bh * 8)) / 8) * 512;
            off += ((xb % 64) / 32) * 256;
            off += ((y % 8) / 2) * 64;
            off += ((xb % 32) / 16) * 32;
            off += (y % 2) * 16;
            off += xb % 16;
            return off;
        }
    }

    public class BftexPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("8d1e7c52-3a9b-4f60-b2c4-6e5d4f3a2b20");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Image;
        public string[] FileExtensions => ["*.bftex"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "_SubTEX (Gotouchi Tetsudou)",
            Author = ["Inochi"],
            Developer = "Bandai Namco",
            Publisher = "Bandai Namco",
            Platform = ["Switch"],
            ShortDescription = "Gotouchi Tetsudou textures (_SubTEX with a BNTX BRTI block)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var head = new byte[Math.Min(stream.Length, 0x100)];
            stream.ReadExactly(head);
            return BftexTexture.FindBrti(head) >= 0;
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new BftexState();
    }

    class BftexState : ILoadFiles, ISaveFiles, IImageFilePluginState
    {
        private BftexTexture _texture;
        private List<IImageFile> _images;

        public IReadOnlyList<IImageFile> Images => _images;
        public bool ContentChanged => _images.Any(i => i.ImageInfo.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            byte[] data;
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                data = new byte[stream.Length];
                stream.ReadExactly(data);
            }

            _texture = BftexTexture.Parse(data);
            List<byte[]> mips = _texture.GetLinearMips();

            var definition = new EncodingDefinition();
            definition.AddColorEncoding(0, _texture.GetEncoding());

            var info = new ImageFileInfo
            {
                Name = filePath.GetNameWithoutExtension(),
                BitDepth = _texture.UnitBytes * 8 / (_texture.BlockDim * _texture.BlockDim),
                ImageFormat = 0,
                ImageSize = new Size(_texture.Width, _texture.Height),
                ImageData = mips[0],
                MipMapData = mips.Count > 1 ? mips.Skip(1).ToList() : null
            };

            if (_texture.BlockDim > 1)
            {
                info.PadSize = builder => builder.ToMultiple(4);
                info.RemapPixels = context => new BcSwizzle(context);
            }

            _images = [new ImageFile(info, true, definition)];
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            IImageFile image = _images[0];
            if (image.ImageInfo.ContentChanged)
            {
                var mips = new List<byte[]> { image.ImageInfo.ImageData };
                if (image.ImageInfo.MipMapData != null)
                    mips.AddRange(image.ImageInfo.MipMapData);
                _texture.SetLinearMips(mips);
            }

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(_texture.Data);
        }
    }
}
