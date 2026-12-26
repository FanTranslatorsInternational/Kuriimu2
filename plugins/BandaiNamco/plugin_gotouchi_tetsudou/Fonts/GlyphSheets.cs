using Kanvas.Contract.DataClasses;
using Kanvas.Contract.Encoding;
using Kanvas.Encoding;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace plugin_gotouchi_tetsudou.Fonts
{
    /// <summary>
    /// Pixel access to font glyph sheets stored as linear (unswizzled) texture data.
    /// Only the 4x4 blocks touched by an edit are encoded again, so glyphs that weren't edited keep
    /// their exact original data.
    /// </summary>
    class GlyphSheets
    {
        private readonly IColorEncoding _encoding;
        private readonly int _blockDim;
        private readonly int _unitBytes;
        private readonly bool _whiteAlpha;
        private readonly bool _flipY;
        private readonly List<byte[]> _linear;
        private readonly List<Rgba32[]> _pixels = [];
        private readonly List<HashSet<int>> _dirty = [];

        public int Width { get; }
        public int Height { get; }
        public int Count => _linear.Count;

        private int BlocksX => (Width + _blockDim - 1) / _blockDim;
        private int BlocksY => (Height + _blockDim - 1) / _blockDim;

        /// <param name="whiteAlpha">Single channel alpha sheets: show them as white glyphs.</param>
        /// <param name="flipY">The sheets are stored upside down (Switch fonts).</param>
        public GlyphSheets(IColorEncoding encoding, int width, int height, int blockDim, int unitBytes, bool whiteAlpha, bool flipY, IEnumerable<byte[]> linearSheets)
        {
            _flipY = flipY;
            _encoding = encoding;
            Width = width;
            Height = height;
            _blockDim = blockDim;
            _unitBytes = unitBytes;
            _whiteAlpha = whiteAlpha;
            _linear = linearSheets.ToList();
            foreach (byte[] _ in _linear)
            {
                _pixels.Add(null);
                _dirty.Add([]);
            }
        }

        public byte[] GetLinear(int sheet) => _linear[sheet];

        // Stored row <-> shown row (the mapping is its own inverse).
        private int RowOf(int y) => _flipY ? Height - 1 - y : y;

        public void AddBlankSheet()
        {
            _linear.Add(new byte[BlocksX * BlocksY * _unitBytes]);
            var pixels = new Rgba32[Width * Height];
            Array.Fill(pixels, _whiteAlpha ? new Rgba32(255, 255, 255, 0) : new Rgba32(0, 0, 0, 0));
            _pixels.Add(pixels);

            // A new sheet is encoded completely.
            var all = new HashSet<int>(Enumerable.Range(0, BlocksX * BlocksY));
            _dirty.Add(all);
        }

        public Rgba32[] Pixels(int sheet)
        {
            if (_pixels[sheet] != null)
                return _pixels[sheet];

            var options = new EncodingOptions { Size = new Size(Width, Height), TaskCount = Environment.ProcessorCount };
            Rgba32[] decoded = _encoding.Load(_linear[sheet], options).ToArray();
            var pixels = new Rgba32[Width * Height];

            if (_blockDim == 1)
            {
                for (int y = 0; y < Height; y++)
                    Array.Copy(decoded, y * Width, pixels, RowOf(y) * Width, Math.Min(Width, Math.Max(0, decoded.Length - y * Width)));
            }
            else
            {
                int blocksX = BlocksX;
                for (int i = 0; i < decoded.Length; i++)
                {
                    int block = i / 16, inBlock = i % 16;
                    int x = (block % blocksX) * 4 + inBlock % 4;
                    int y = (block / blocksX) * 4 + inBlock / 4;
                    if (x < Width && y < Height)
                        pixels[RowOf(y) * Width + x] = decoded[i];
                }
            }

            if (_whiteAlpha)
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = new Rgba32(255, 255, 255, pixels[i].A);

            return _pixels[sheet] = pixels;
        }

        public Image<Rgba32> Crop(int sheet, Rectangle rect)
        {
            Rgba32[] pixels = Pixels(sheet);
            var image = new Image<Rgba32>(Math.Max(1, rect.Width), Math.Max(1, rect.Height));
            for (int y = 0; y < rect.Height; y++)
                for (int x = 0; x < rect.Width; x++)
                {
                    int sx = rect.X + x, sy = rect.Y + y;
                    image[x, y] = sx >= 0 && sy >= 0 && sx < Width && sy < Height ? pixels[sy * Width + sx] : new Rgba32(255, 255, 255, 0);
                }
            return image;
        }

        /// <summary>
        /// Clears <paramref name="cell"/> and draws <paramref name="glyph"/> into it at <paramref name="offset"/>.
        /// </summary>
        public void DrawCell(int sheet, Rectangle cell, Image<Rgba32> glyph, Point offset)
        {
            Rgba32[] pixels = Pixels(sheet);
            var empty = _whiteAlpha ? new Rgba32(255, 255, 255, 0) : new Rgba32(0, 0, 0, 0);

            for (int y = 0; y < cell.Height; y++)
                for (int x = 0; x < cell.Width; x++)
                {
                    int px = cell.X + x, py = cell.Y + y;
                    if (px < 0 || py < 0 || px >= Width || py >= Height)
                        continue;

                    Rgba32 color = empty;
                    int gx = x - offset.X, gy = y - offset.Y;
                    if (glyph != null && gx >= 0 && gy >= 0 && gx < glyph.Width && gy < glyph.Height)
                    {
                        color = glyph[gx, gy];
                        if (_whiteAlpha)
                            color = new Rgba32(255, 255, 255, color.A);
                    }

                    pixels[py * Width + px] = color;
                    _dirty[sheet].Add(RowOf(py) / _blockDim * BlocksX + px / _blockDim);
                }
        }

        /// <summary>
        /// Encodes the blocks changed since loading.
        /// </summary>
        public void Commit()
        {
            for (int sheet = 0; sheet < _linear.Count; sheet++)
            {
                if (_dirty[sheet].Count == 0)
                    continue;

                Rgba32[] pixels = Pixels(sheet);
                if (_blockDim == 1)
                {
                    var options = new EncodingOptions { Size = new Size(Width, Height), TaskCount = Environment.ProcessorCount };
                    var stored = new Rgba32[pixels.Length];
                    for (int y = 0; y < Height; y++)
                        Array.Copy(pixels, RowOf(y) * Width, stored, y * Width, Width);
                    _linear[sheet] = _encoding.Save(stored, options);
                    _dirty[sheet].Clear();
                    continue;
                }

                int[] blocks = _dirty[sheet].Order().ToArray();
                var colors = new Rgba32[blocks.Length * 16];
                for (int b = 0; b < blocks.Length; b++)
                {
                    int bx = blocks[b] % BlocksX * 4, by = blocks[b] / BlocksX * 4;
                    for (int i = 0; i < 16; i++)
                    {
                        int x = Math.Min(Width - 1, bx + i % 4), y = Math.Min(Height - 1, by + i / 4);
                        colors[b * 16 + i] = pixels[RowOf(y) * Width + x];
                    }
                }

                var blockOptions = new EncodingOptions { Size = new Size(4, 4 * blocks.Length), TaskCount = Environment.ProcessorCount };
                byte[] encoded = _encoding.Save(colors, blockOptions);
                for (int b = 0; b < blocks.Length; b++)
                    Array.Copy(encoded, b * _unitBytes, _linear[sheet], blocks[b] * _unitBytes, _unitBytes);

                _dirty[sheet].Clear();
            }
        }
    }
}
