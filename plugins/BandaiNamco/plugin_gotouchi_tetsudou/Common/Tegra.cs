using Kanvas;
using Kanvas.Contract.Encoding;

namespace plugin_gotouchi_tetsudou.Common
{
    /// <summary>
    /// Switch (Tegra X1) block linear swizzle and texture format details shared by BNTX, _SubTEX and BFFNT.
    /// </summary>
    static class Tegra
    {
        // Format type is the high byte of the BNTX format (low byte is UNORM/SRGB/...).
        public static int BlockDim(int formatType) => formatType is >= 0x1A and <= 0x20 ? 4 : 1;

        public static int UnitBytes(int formatType) => formatType switch
        {
            0x02 => 1,
            0x1A or 0x1D => 8,
            0x1B or 0x1C or 0x1E or 0x1F or 0x20 => 16,
            0x0B or 0x0C => 4,
            _ => 0
        };

        /// <summary>
        /// Channel select bytes are in R, G, B, A order: 0 zero, 1 one, 2 R, 3 G, 4 B, 5 A.
        /// </summary>
        public static IColorEncoding GetEncoding(int formatType, byte[] channelSelect)
        {
            byte[] c = channelSelect;
            bool lumAlpha = c[0] == 2 && c[1] == 2 && c[2] == 2;

            return formatType switch
            {
                0x02 => new Kanvas.Encoding.La(8, 0),
                0x0B => new Kanvas.Encoding.Rgba(8, 8, 8, 8, "ABGR"),
                0x0C => new Kanvas.Encoding.Rgba(8, 8, 8, 8, "ARGB"),
                0x1A => ImageFormats.Dxt1(),
                0x1B => ImageFormats.Dxt3(),
                0x1C => ImageFormats.Dxt5(),
                0x1D => lumAlpha ? ImageFormats.Ati1L() : c[3] == 2 ? ImageFormats.Ati1A() : ImageFormats.Ati1(),
                0x1E => lumAlpha && c[3] == 3 ? ImageFormats.Ati2AL() : ImageFormats.Ati2(),
                0x20 => ImageFormats.Bc7(),
                _ => throw new InvalidOperationException($"Unsupported texture format type 0x{formatType:X2}.")
            };
        }

        /// <summary>
        /// Per mip: (width units, height units, block height) following the Tegra X1 rules.
        /// </summary>
        public static IEnumerable<(int widthUnits, int heightUnits, int blockHeight)> MipLayouts(int width, int height, int mipCount, int blockDim, int blockHeightLog2)
        {
            int linesPerBlockHeight = (1 << blockHeightLog2) * 8;
            int shift = 0;
            for (int m = 0; m < Math.Max(1, mipCount); m++)
            {
                int w = Math.Max(1, width >> m), h = Math.Max(1, height >> m);
                int wu = (w + blockDim - 1) / blockDim, hu = (h + blockDim - 1) / blockDim;
                if (m > 0 && Pow2RoundUp(hu) < linesPerBlockHeight)
                    shift++;
                yield return (wu, hu, 1 << Math.Max(0, blockHeightLog2 - shift));
            }
        }

        public static int SwizzledSize(int wu, int hu, int bh, int unitBytes)
        {
            int widthInGobs = (wu * unitBytes + 63) / 64;
            int heightInBlocks = (hu + bh * 8 - 1) / (bh * 8);
            return widthInGobs * heightInBlocks * 512 * bh;
        }

        public static byte[] Deswizzle(byte[] source, long offset, int wu, int hu, int bh, int unitBytes)
        {
            var linear = new byte[wu * hu * unitBytes];
            for (int y = 0; y < hu; y++)
                for (int x = 0; x < wu; x++)
                {
                    long src = offset + GobOffset(x, y, wu, bh, unitBytes);
                    if (src + unitBytes <= source.Length)
                        Buffer.BlockCopy(source, (int)src, linear, (y * wu + x) * unitBytes, unitBytes);
                }
            return linear;
        }

        public static byte[] Swizzle(byte[] linear, int wu, int hu, int bh, int unitBytes)
        {
            var swizzled = new byte[SwizzledSize(wu, hu, bh, unitBytes)];
            for (int y = 0; y < hu; y++)
                for (int x = 0; x < wu; x++)
                {
                    int src = (y * wu + x) * unitBytes;
                    if (src + unitBytes <= linear.Length)
                        Buffer.BlockCopy(linear, src, swizzled, GobOffset(x, y, wu, bh, unitBytes), unitBytes);
                }
            return swizzled;
        }

        private static int GobOffset(int x, int y, int wu, int bh, int unitBytes)
        {
            int widthInGobs = (wu * unitBytes + 63) / 64;
            int xb = x * unitBytes;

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

        private static int Pow2RoundUp(int v)
        {
            int r = 1;
            while (r < v)
                r <<= 1;
            return r;
        }
    }
}
