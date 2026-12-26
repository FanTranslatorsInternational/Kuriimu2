namespace plugin_nis_switch.Common
{
    /// <summary>
    /// Nintendo Switch block-linear (GOB) layout, as used by fadEx/fadIm and the NIS archive tool.
    /// Works on "units": pixels for uncompressed formats, 4x4 blocks for BC formats.
    /// </summary>
    class GobSwizzle
    {
        private readonly int _bhMask;
        private readonly int _bhShift;
        private readonly int _bppShift;
        private readonly int _gobStride;
        private readonly int _xShift;

        public GobSwizzle(int widthUnits, int unitBytes, int blockHeight)
        {
            _bhMask = blockHeight * 8 - 1;
            _bhShift = Log2(blockHeight * 8);
            _bppShift = Log2(unitBytes);

            int widthInGobs = (widthUnits * unitBytes + 63) / 64;
            _gobStride = 512 * blockHeight * widthInGobs;
            _xShift = Log2(blockHeight * 512);
        }

        public int GetOffset(int x, int y)
        {
            x <<= _bppShift;

            int off = (y >> _bhShift) * _gobStride;
            off += (x >> 6) << _xShift;
            off += ((y & _bhMask) >> 3) << 9;
            off += ((x & 0x3F) >> 5) << 8;
            off += ((y & 0x07) >> 1) << 6;
            off += ((x & 0x1F) >> 4) << 5;
            off += (y & 0x01) << 4;
            off += x & 0x0F;

            return off;
        }

        public static byte[] Deswizzle(byte[] swizzled, int gridWidthUnits, int unitBytes, int blockHeight, int outWidthUnits, int outHeightUnits)
        {
            var swizzle = new GobSwizzle(gridWidthUnits, unitBytes, blockHeight);
            var linear = new byte[outWidthUnits * outHeightUnits * unitBytes];

            int dst = 0;
            for (int y = 0; y < outHeightUnits; y++)
            {
                for (int x = 0; x < outWidthUnits; x++)
                {
                    int src = swizzle.GetOffset(x, y);
                    if (src + unitBytes <= swizzled.Length)
                        Buffer.BlockCopy(swizzled, src, linear, dst, unitBytes);
                    dst += unitBytes;
                }
            }

            return linear;
        }

        public static byte[] Swizzle(byte[] linear, int outputSize, int gridWidthUnits, int unitBytes, int blockHeight, int inWidthUnits, int inHeightUnits)
        {
            var swizzle = new GobSwizzle(gridWidthUnits, unitBytes, blockHeight);
            var output = new byte[outputSize];

            int src = 0;
            for (int y = 0; y < inHeightUnits; y++)
            {
                for (int x = 0; x < inWidthUnits; x++)
                {
                    int dst = swizzle.GetOffset(x, y);
                    if (dst + unitBytes <= output.Length && src + unitBytes <= linear.Length)
                        Buffer.BlockCopy(linear, src, output, dst, unitBytes);
                    src += unitBytes;
                }
            }

            return output;
        }

        private static int Log2(int value)
        {
            int result = 0;
            while ((value >> result & 1) == 0 && result < 31)
                result++;
            return result;
        }
    }
}
