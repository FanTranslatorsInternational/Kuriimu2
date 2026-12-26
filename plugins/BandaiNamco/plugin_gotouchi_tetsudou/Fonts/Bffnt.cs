using System.Buffers.Binary;
using Konnect.Contract.DataClasses.Plugin.File.Font;
using plugin_gotouchi_tetsudou.Common;
using plugin_gotouchi_tetsudou.Images;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace plugin_gotouchi_tetsudou.Fonts
{
    class BffntCharacter : CharacterInfo
    {
        /// <summary>Glyph index in the file, -1 for characters added in this session.</summary>
        public int Index = -1;
    }

    /// <summary>
    /// Switch NintendoWare font (FFNT version 4.1): FINF, TGLP (glyph sheets as an embedded BNTX array texture),
    /// CWDH (widths) and CMAP (code to glyph index). Glyph cells are (cell width + 1) x (cell height + 1)
    /// apart, starting at the sheet origin.
    /// </summary>
    class Bffnt
    {
        private const int FinfOffset = 0x14;
        private const int TglpOffset = 0x34;

        private byte[] _data;
        private BntxFile _bntx;
        private GlyphSheets _sheets;

        private int _cellWidth, _cellHeight, _cellsPerRow, _cellsPerColumn, _sheetDataOffset;
        private (sbyte left, byte glyph, byte character)[] _widths;
        private readonly Dictionary<int, int> _extraCodes = [];
        private byte[] _kerning;
        private int _alterIndex;

        public List<CharacterInfo> Characters { get; } = [];
        public int CellHeight => _cellHeight;
        public int DefaultCharWidth { get; private set; }

        public static bool IsBffnt(ReadOnlySpan<byte> data) =>
            data.Length >= 0x54 && data[..4].SequenceEqual("FFNT"u8) && data.Slice(FinfOffset, 4).SequenceEqual("FINF"u8)
            && data.Slice(TglpOffset, 4).SequenceEqual("TGLP"u8);

        private int CellsPerSheet => _cellsPerRow * _cellsPerColumn;

        private Rectangle CellRect(int index, out int sheet)
        {
            sheet = index / CellsPerSheet;
            int cell = index % CellsPerSheet;
            return new Rectangle(cell % _cellsPerRow * (_cellWidth + 1), cell / _cellsPerRow * (_cellHeight + 1), _cellWidth, _cellHeight);
        }

        public void Load(byte[] data)
        {
            if (!IsBffnt(data))
                throw new InvalidOperationException("Not a BFFNT font.");
            if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4)) != 0xFEFF)
                throw new InvalidOperationException("Big endian (Wii U) BFFNT fonts aren't supported.");

            _data = data;
            Characters.Clear();
            _extraCodes.Clear();

            _alterIndex = ReadU16(FinfOffset + 0xE);
            DefaultCharWidth = data[FinfOffset + 0x12];
            int cwdhPointer = (int)ReadU32(FinfOffset + 0x18);
            int cmapPointer = (int)ReadU32(FinfOffset + 0x1C);

            _cellWidth = data[TglpOffset + 8];
            _cellHeight = data[TglpOffset + 9];
            int sheetCount = data[TglpOffset + 10];
            int format = ReadU16(TglpOffset + 0x12);
            _cellsPerRow = ReadU16(TglpOffset + 0x14);
            _cellsPerColumn = ReadU16(TglpOffset + 0x16);
            _sheetDataOffset = (int)ReadU32(TglpOffset + 0x1C);

            _bntx = BntxFile.Parse(data, _sheetDataOffset);
            if (_bntx.Textures.Count != 1)
                throw new InvalidOperationException("Expected one glyph sheet texture.");
            BntxTexture tex = _bntx.Textures[0];
            if (tex.ArrayLength != sheetCount)
                throw new InvalidOperationException($"Sheet count mismatch ({sheetCount} vs {tex.ArrayLength} layers, format {format}).");

            bool whiteAlpha = tex.FormatType == 0x1D || tex.FormatType == 0x02;
            _sheets = new GlyphSheets(Tegra.GetEncoding(tex.FormatType, tex.ChannelSelect), tex.Width, tex.Height, tex.BlockDim, tex.UnitBytes,
                whiteAlpha, true, Enumerable.Range(0, tex.ArrayLength).Select(layer => _bntx.GetLinear(tex, layer, 0)));

            // Widths
            var widths = new List<(sbyte, byte, byte)>();
            for (int pointer = cwdhPointer; pointer != 0;)
            {
                int start = ReadU16(pointer), end = ReadU16(pointer + 2);
                int next = (int)ReadU32(pointer + 4);
                for (int i = start; i <= end; i++)
                {
                    while (widths.Count <= i)
                        widths.Add((0, 0, 0));
                    int e = pointer + 8 + (i - start) * 3;
                    widths[i] = ((sbyte)data[e], data[e + 1], data[e + 2]);
                }
                pointer = next;
            }
            _widths = widths.ToArray();

            // Code map
            var codes = new SortedDictionary<int, int>();
            for (int pointer = cmapPointer; pointer != 0;)
            {
                int begin = (int)ReadU32(pointer), end = (int)ReadU32(pointer + 4);
                int method = ReadU16(pointer + 8);
                int next = (int)ReadU32(pointer + 12);
                int map = pointer + 16;

                switch (method)
                {
                    case 0:
                        int first = ReadU16(map);
                        for (int c = begin; c <= end; c++)
                            codes[c] = first + c - begin;
                        break;
                    case 1:
                        for (int c = begin; c <= end; c++)
                        {
                            int index = ReadU16(map + (c - begin) * 2);
                            if (index != 0xFFFF)
                                codes[c] = index;
                        }
                        break;
                    case 2:
                        int count = ReadU16(map);
                        for (int i = 0; i < count; i++)
                        {
                            int c = (int)ReadU32(map + 4 + i * 8);
                            int index = ReadU16(map + 8 + i * 8);
                            if (index != 0xFFFF)
                                codes[c] = index;
                        }
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown CMAP mapping method {method}.");
                }

                pointer = next;
            }

            // Kerning is kept as it is.
            int sectionCount = ReadU16(0x10);
            _kerning = null;
            for (int pos = FinfOffset, s = 0; s < sectionCount && pos + 8 <= data.Length; s++)
            {
                int size = (int)ReadU32(pos + 4);
                if (data.AsSpan(pos, 4).SequenceEqual("KRNG"u8))
                    _kerning = data.AsSpan(pos, size).ToArray();
                if (size <= 0)
                    break;
                pos += size;
            }

            foreach ((int code, int index) in codes)
            {
                if (code > 0xFFFF || index >= _widths.Length)
                {
                    _extraCodes[code] = index;
                    continue;
                }

                (sbyte left, byte glyphWidth, byte charWidth) = _widths[index];
                Rectangle cell = CellRect(index, out int sheet);
                Image<Rgba32> glyph = glyphWidth > 0 && sheet < _sheets.Count
                    ? _sheets.Crop(sheet, cell with { Width = Math.Min(glyphWidth, _cellWidth) })
                    : null;

                Characters.Add(new BffntCharacter
                {
                    CodePoint = (char)code,
                    Index = index,
                    BoundingBox = new Size(charWidth, _cellHeight),
                    GlyphPosition = new Point(left, 0),
                    Glyph = glyph
                });
            }
        }

        public byte[] Save()
        {
            byte[] data = _data;
            var characters = Characters.Cast<BffntCharacter>().ToList();

            // Which glyph slots are still referenced.
            var references = new Dictionary<int, int>();
            void Reference(int index)
            {
                if (index >= 0)
                    references[index] = references.GetValueOrDefault(index) + 1;
            }
            foreach (BffntCharacter c in characters)
                Reference(c.Index);
            foreach (int index in _extraCodes.Values)
                Reference(index);
            Reference(_alterIndex);

            var widths = _widths.ToList();
            var free = new SortedSet<int>(Enumerable.Range(0, widths.Count).Where(i => !references.ContainsKey(i)));
            foreach (int index in free)
                widths[index] = (0, 0, 0);

            foreach (BffntCharacter c in characters.Where(c => c.Index < 0 || c.ContentChanged).OrderBy(c => c.CodePoint))
            {
                // Edit in place when the slot belongs to this character alone, otherwise take a free slot.
                if (c.Index < 0 || references[c.Index] > 1)
                {
                    if (c.Index >= 0)
                        references[c.Index]--;

                    if (free.Count > 0)
                    {
                        c.Index = free.Min;
                        free.Remove(c.Index);
                    }
                    else
                    {
                        c.Index = widths.Count;
                        widths.Add((0, 0, 0));
                    }
                    references[c.Index] = 1;
                }

                Rectangle cell = CellRect(c.Index, out int sheet);
                while (_sheets.Count <= sheet)
                    _sheets.AddBlankSheet();

                Image<Rgba32> glyph = c.Glyph;
                _sheets.DrawCell(sheet, cell, glyph, new Point(0, c.GlyphPosition.Y));

                int glyphWidth = Math.Min(glyph?.Width ?? 0, _cellWidth);
                widths[c.Index] = ((sbyte)Math.Clamp(c.GlyphPosition.X, sbyte.MinValue, sbyte.MaxValue), (byte)glyphWidth,
                    (byte)Math.Clamp(c.BoundingBox.Width, 0, 255));
            }

            int glyphCount = widths.Count;
            int sheetCount = (glyphCount + CellsPerSheet - 1) / CellsPerSheet;
            if (sheetCount > 255)
                throw new InvalidOperationException("Too many glyphs for one font.");
            while (_sheets.Count < sheetCount)
                _sheets.AddBlankSheet();
            _sheets.Commit();

            // Glyph sheets
            BntxTexture tex = _bntx.Textures[0];
            (int wu, int hu, int bh) = tex.Mips()[0];
            var layers = Enumerable.Range(0, sheetCount).Select(i => Tegra.Swizzle(_sheets.GetLinear(i), wu, hu, bh, tex.UnitBytes)).ToList();
            byte[] bntx = _bntx.RebuildLayers(layers);

            // Header, FINF and TGLP up to the sheet data are kept.
            var output = new MemoryStream();
            output.Write(data, 0, _sheetDataOffset);
            output.Write(bntx);
            Pad(output, 4);

            int cwdh = (int)output.Length;
            output.Write("CWDH"u8);
            WriteU32(output, 0);
            WriteU16(output, 0);
            WriteU16(output, (ushort)(glyphCount - 1));
            WriteU32(output, 0);
            foreach ((sbyte left, byte glyphWidth, byte charWidth) in widths)
            {
                output.WriteByte((byte)left);
                output.WriteByte(glyphWidth);
                output.WriteByte(charWidth);
            }
            Pad(output, 4);
            int cwdhSize = (int)output.Length - cwdh;

            var mappings = characters.Select(c => ((int)c.CodePoint, c.Index))
                .Concat(_extraCodes.Select(e => (e.Key, e.Value)))
                .OrderBy(m => m.Item1).ToList();

            int cmap = (int)output.Length;
            output.Write("CMAP"u8);
            WriteU32(output, 0);
            WriteU32(output, mappings.Count > 0 ? (uint)mappings[0].Item1 : 0);
            WriteU32(output, mappings.Count > 0 ? (uint)mappings[^1].Item1 : 0);
            WriteU16(output, 2);
            WriteU16(output, 0);
            WriteU32(output, 0);
            WriteU16(output, (ushort)mappings.Count);
            WriteU16(output, 0);
            foreach ((int code, int index) in mappings)
            {
                WriteU32(output, (uint)code);
                WriteU16(output, (ushort)index);
                WriteU16(output, 0);
            }
            Pad(output, 4);
            int cmapSize = (int)output.Length - cmap;

            int sections = 4;
            if (_kerning != null)
            {
                output.Write(_kerning);
                Pad(output, 4);
                sections++;
            }

            byte[] result = output.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cwdh + 4), (uint)cwdhSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cmap + 4), (uint)cmapSize);

            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0xC), (uint)result.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x10), (ushort)sections);

            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(FinfOffset + 0x18), (uint)(cwdh + 8));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(FinfOffset + 0x1C), (uint)(cmap + 8));

            result[TglpOffset + 10] = (byte)sheetCount;
            result[TglpOffset + 11] = (byte)Math.Max(result[TglpOffset + 11], widths.Max(w => w.Item2));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(TglpOffset + 4), (uint)(_sheetDataOffset - TglpOffset + bntx.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(TglpOffset + 0xC), (uint)(bntx.Length / sheetCount));

            return result;
        }

        private static void Pad(MemoryStream stream, int alignment)
        {
            while (stream.Length % alignment != 0)
                stream.WriteByte(0);
        }

        private static void WriteU16(Stream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            s.Write(b);
        }

        private static void WriteU32(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }

        private int ReadU16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset));
        private uint ReadU32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset));
    }
}
