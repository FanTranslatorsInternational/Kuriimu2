using System.Buffers.Binary;
using System.Text;
using Kanvas.Contract.Encoding;
using Konnect.Contract.DataClasses.Plugin.File.Font;
using plugin_nis_switch.Common;
using plugin_nis_switch.Images;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace plugin_nis_switch.Fonts
{
    class NisFontCharacter : CharacterInfo
    {
        /// <summary>Position in the table, -1 for characters added in this session.</summary>
        public int Entry = -1;
    }

    /// <summary>
    /// Hayarigami / Shin Hayarigami font_*.bin (font_extractor.py, extractFontTable.py):
    /// u16 texture width, height, cell width, height; u32 version; u32 table size (0x18 + count * 24);
    /// u64 0; u64 count; 8 bytes; then 24 byte entries sorted by character:
    /// u64 cell index, u64 UTF-8 bytes (big endian in a little endian number), u8 x offset in the cell,
    /// u8 width, 6 more bytes (Shin Hayarigami: u16 baseline, u32 glyph height).
    /// The glyph texture follows: u32 0, u32 texture size, u32 1, u32, NMPLTEX1 texture.
    /// </summary>
    class NisFont
    {
        private const int EntrySize = 24;
        private const int TableStart = 0x28;

        private byte[] _data;
        private NisTexture _texture;
        private GlyphSheets _sheet;
        private int _textureHeader;
        private int _cellWidth, _cellHeight, _columns, _rows;
        private bool _outlined;
        private int _outlineRadius;

        private readonly List<byte[]> _entries = [];

        public List<CharacterInfo> Characters { get; } = [];
        public int CellHeight => _cellHeight;
        public int DefaultWidth { get; private set; }

        public static bool IsNisFont(byte[] data)
        {
            if (data.Length < 0x80)
                return false;

            int width = BinaryPrimitives.ReadUInt16LittleEndian(data);
            int height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
            int cellWidth = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            int cellHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6));
            uint tableSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0xC));
            long count = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0x18));

            if (width is < 64 or > 16384 || height is < 64 or > 16384 || cellWidth is < 4 or > 512 || cellHeight is < 4 or > 512)
                return false;
            if (count is <= 0 or > 100000 || tableSize != 0x18 + count * EntrySize)
                return false;

            long texture = TableStart + count * EntrySize + 0x10;
            return texture + 8 <= data.Length && NisTexture.IsNmpl(data, (int)texture);
        }

        public void Load(byte[] data)
        {
            if (!IsNisFont(data))
                throw new InvalidOperationException("Not a Hayarigami font.");

            _data = data;
            Characters.Clear();
            _entries.Clear();

            int width = BinaryPrimitives.ReadUInt16LittleEndian(data);
            _cellWidth = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            _cellHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6));
            int count = (int)BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0x18));

            _textureHeader = TableStart + count * EntrySize;
            _texture = NisTexture.TryParse(data.AsSpan(_textureHeader + 0x10).ToArray(), 0)
                       ?? throw new InvalidOperationException("The font texture couldn't be read.");

            _columns = Math.Max(1, _texture.ImageWidth / _cellWidth);
            _rows = Math.Max(1, _texture.ImageHeight / _cellHeight);
            if (width != _texture.Width)
                _columns = Math.Max(1, width / _cellWidth);

            _sheet = new GlyphSheets(GetEncoding(_texture.Format), _texture.ImageWidth, _texture.ImageHeight, _texture.BlockDim, _texture.UnitBytes,
                false, false, [_texture.GetLinearData()]);

            var seen = new HashSet<string>();
            var widthCounts = new Dictionary<int, int>();
            for (int i = 0; i < count; i++)
            {
                byte[] entry = data.AsSpan(TableStart + i * EntrySize, EntrySize).ToArray();
                _entries.Add(entry);

                string text = DecodeCharacter(BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(8)));
                // Characters outside the BMP and duplicate entries are kept but not shown.
                if (text.Length != 1 || !seen.Add(text))
                    continue;

                int cell = (int)BinaryPrimitives.ReadInt64LittleEndian(entry);
                int offsetX = entry[16], glyphWidth = entry[17];
                widthCounts[glyphWidth] = widthCounts.GetValueOrDefault(glyphWidth) + 1;

                Characters.Add(new NisFontCharacter
                {
                    CodePoint = text[0],
                    Entry = i,
                    BoundingBox = new Size(glyphWidth, _cellHeight),
                    GlyphPosition = Point.Empty,
                    Glyph = glyphWidth > 0 ? _sheet.Crop(0, CellRect(cell) with { X = CellRect(cell).X + offsetX, Width = glyphWidth }) : null
                });
            }

            DefaultWidth = widthCounts.Count > 0 ? widthCounts.MaxBy(w => w.Value).Key : _cellWidth;
            MeasureOutline();
        }

        public byte[] Save()
        {
            var characters = Characters.Cast<NisFontCharacter>().ToList();
            var keep = new HashSet<int>(characters.Where(c => c.Entry >= 0).Select(c => c.Entry));

            // Entries that aren't shown (duplicates, non BMP) always stay.
            var shown = new HashSet<int>();
            var seen = new HashSet<string>();
            for (int i = 0; i < _entries.Count; i++)
            {
                string text = DecodeCharacter(BinaryPrimitives.ReadUInt64LittleEndian(_entries[i].AsSpan(8)));
                if (text.Length == 1 && seen.Add(text))
                    shown.Add(i);
            }

            var rows = new List<byte[]>();
            var cellUse = new Dictionary<long, int>();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (shown.Contains(i) && !keep.Contains(i))
                    continue;
                long cell = BinaryPrimitives.ReadInt64LittleEndian(_entries[i]);
                cellUse[cell] = cellUse.GetValueOrDefault(cell) + 1;
            }

            int capacity = _columns * _rows;
            var freeCells = new SortedSet<long>(Enumerable.Range(0, capacity).Select(c => (long)c).Where(c => !cellUse.ContainsKey(c)));
            byte[] template = _entries.FirstOrDefault(e => e[17] > 0) ?? new byte[EntrySize];

            // Sorted by character; entries for the same character keep their original order.
            var output = new List<(ulong code, int order, byte[] entry)>();
            for (int i = 0; i < _entries.Count; i++)
                if (!shown.Contains(i))
                    output.Add((BinaryPrimitives.ReadUInt64LittleEndian(_entries[i].AsSpan(8)), i, _entries[i]));

            foreach (NisFontCharacter c in characters)
            {
                byte[] entry = c.Entry >= 0 ? (byte[])_entries[c.Entry].Clone() : (byte[])template.Clone();
                if (c.Entry < 0)
                    BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(8), EncodeCharacter(c.CodePoint));

                if (c.Entry < 0 || c.ContentChanged)
                {
                    long cell = c.Entry >= 0 ? BinaryPrimitives.ReadInt64LittleEndian(entry) : -1;
                    if (cell < 0 || cellUse.GetValueOrDefault(cell) > 1)
                    {
                        if (cell >= 0)
                            cellUse[cell]--;
                        if (freeCells.Count == 0)
                            throw new InvalidOperationException($"The font texture has no free cell left for '{c.CodePoint}'.");
                        cell = freeCells.Min;
                        freeCells.Remove(cell);
                        cellUse[cell] = 1;
                    }

                    // Glyphs made in Kuriimu2 are one plain color (black on the light theme): draw them white,
                    // with the font's border when it has one.
                    Image<Rgba32> glyph = c.Glyph;
                    if (glyph != null && IsPlain(glyph))
                    {
                        glyph = Recolor(glyph);
                        if (_outlined)
                            glyph = AddOutline(glyph, _outlineRadius);
                    }

                    int grown = glyph != null && c.Glyph != null && glyph.Width > c.Glyph.Width ? _outlineRadius : 0;
                    int x = c.GlyphPosition.X - grown;
                    int y = c.GlyphPosition.Y - grown;
                    _sheet.DrawCell(0, CellRect((int)cell), glyph, new Point(x, y));

                    BinaryPrimitives.WriteInt64LittleEndian(entry, cell);
                    entry[16] = 0;
                    entry[17] = (byte)Math.Clamp(c.BoundingBox.Width, 0, Math.Min(255, _cellWidth));

                    // Shin Hayarigami keeps the glyph height after the baseline.
                    if (BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(18)) > 0 && entry[22] == 0 && entry[23] == 0)
                        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(20), InkHeight(glyph));
                }

                output.Add((BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(8)), c.Entry >= 0 ? c.Entry : int.MaxValue, entry));
            }

            // The game looks characters up by binary search.
            output = output.OrderBy(e => e.code).ThenBy(e => e.order).ToList();

            _sheet.Commit();
            _texture.SetLinearData(_sheet.GetLinear(0));
            byte[] texture = _texture.Blob;

            var result = new MemoryStream();
            result.Write(_data, 0, TableStart);
            foreach ((ulong _, int _, byte[] entry) in output)
                result.Write(entry);
            byte[] textureHeader = _data.AsSpan(_textureHeader, 0x10).ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(textureHeader.AsSpan(4), texture.Length);
            result.Write(textureHeader);
            result.Write(texture);

            byte[] bytes = result.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0xC), (uint)(0x18 + output.Count * EntrySize));
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0x18), output.Count);
            return bytes;
        }

        private Rectangle CellRect(int cell) =>
            new(cell % _columns * _cellWidth, cell / _columns * _cellHeight, _cellWidth, _cellHeight);

        private static IColorEncoding GetEncoding(NisTextureFormat format) =>
            NisImageSupport.EncodingDefinition.GetColorEncoding((int)format)
            ?? throw new InvalidOperationException($"Unsupported font texture format {format}.");

        public static string DecodeCharacter(ulong packed)
        {
            if (packed == 0)
                return "\0";
            var bytes = new List<byte>();
            for (ulong v = packed; v != 0; v >>= 8)
                bytes.Insert(0, (byte)v);
            return Encoding.UTF8.GetString(bytes.ToArray());
        }

        public static ulong EncodeCharacter(char c)
        {
            ulong packed = 0;
            foreach (byte b in Encoding.UTF8.GetBytes(c.ToString()))
                packed = packed << 8 | b;
            return packed;
        }

        #region Outline

        // Outlined fonts (white glyphs with a dark border): glyphs made in Kuriimu2 are plain, so they get the same border.
        private void MeasureOutline()
        {
            long dark = 0, edge = 0;
            foreach (CharacterInfo c in Characters.Where(c => c.Glyph != null).Take(200))
            {
                Image<Rgba32> g = c.Glyph!;
                for (int y = 0; y < g.Height; y++)
                    for (int x = 0; x < g.Width; x++)
                    {
                        Rgba32 p = g[x, y];
                        if (p.A < 128)
                            continue;
                        if (IsDark(p))
                            dark++;
                        else if (IsLight(p) && HasDarkNeighbour(g, x, y))
                            edge++;
                    }
            }

            _outlined = dark > 0 && edge > 0 && dark > edge / 2;
            _outlineRadius = _outlined ? (int)Math.Clamp(Math.Round((double)dark / edge), 1, 6) : 0;
        }

        private static bool IsDark(Rgba32 p) => p.R + p.G + p.B < 150;
        private static bool IsLight(Rgba32 p) => p.R + p.G + p.B > 600;

        private static bool HasDarkNeighbour(Image<Rgba32> g, int x, int y)
        {
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx >= 0 && ny >= 0 && nx < g.Width && ny < g.Height && g[nx, ny].A >= 128 && IsDark(g[nx, ny]))
                        return true;
                }
            return false;
        }

        private static bool IsPlain(Image<Rgba32> g)
        {
            int minSum = int.MaxValue, maxSum = int.MinValue;
            for (int y = 0; y < g.Height; y++)
                for (int x = 0; x < g.Width; x++)
                {
                    Rgba32 p = g[x, y];
                    if (p.A < 64)
                        continue;
                    int sum = p.R + p.G + p.B;
                    minSum = Math.Min(minSum, sum);
                    maxSum = Math.Max(maxSum, sum);
                }
            return minSum == int.MaxValue || maxSum - minSum < 60;
        }

        private static Image<Rgba32> Recolor(Image<Rgba32> g)
        {
            var result = new Image<Rgba32>(g.Width, g.Height);
            for (int y = 0; y < g.Height; y++)
                for (int x = 0; x < g.Width; x++)
                    result[x, y] = new Rgba32(255, 255, 255, g[x, y].A);
            return result;
        }

        private static Image<Rgba32> AddOutline(Image<Rgba32> glyph, int radius)
        {
            var result = new Image<Rgba32>(glyph.Width + radius * 2, glyph.Height + radius * 2);
            for (int y = 0; y < result.Height; y++)
                for (int x = 0; x < result.Width; x++)
                {
                    // Border: the strongest alpha within the radius.
                    int alpha = 0;
                    for (int dy = -radius; dy <= radius && alpha < 255; dy++)
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            if (dx * dx + dy * dy > radius * radius + radius)
                                continue;
                            int gx = x - radius + dx, gy = y - radius + dy;
                            if (gx >= 0 && gy >= 0 && gx < glyph.Width && gy < glyph.Height)
                                alpha = Math.Max(alpha, glyph[gx, gy].A);
                        }

                    var border = new Rgba32(0, 0, 0, (byte)alpha);
                    int ox = x - radius, oy = y - radius;
                    if (ox >= 0 && oy >= 0 && ox < glyph.Width && oy < glyph.Height && glyph[ox, oy].A > 0)
                    {
                        Rgba32 fill = glyph[ox, oy];
                        float a = fill.A / 255f;
                        border = new Rgba32((byte)(255 * a), (byte)(255 * a), (byte)(255 * a), (byte)Math.Max(alpha, (int)fill.A));
                    }
                    result[x, y] = border;
                }
            return result;
        }

        private int InkHeight(Image<Rgba32> glyph)
        {
            if (glyph == null)
                return 0x100;
            int top = -1, bottom = -1;
            for (int gy = 0; gy < glyph.Height; gy++)
                for (int gx = 0; gx < glyph.Width; gx++)
                    if (glyph[gx, gy].A > 0)
                    {
                        if (top < 0)
                            top = gy;
                        bottom = gy;
                        break;
                    }
            return top < 0 ? 0x100 : Math.Clamp(bottom - top + 1, 1, _cellHeight);
        }

        #endregion
    }
}
