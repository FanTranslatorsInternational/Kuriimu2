using System.Buffers.Binary;
using plugin_nis_switch.Common;

namespace plugin_nis_switch.Images
{
    class FadEntry
    {
        public int Index;
        public int TableOffset;
        public string Name;
        public int Size;
        public int Type;
        public int Offset;

        public byte[] Data;
        public NisImageFile Image;
    }

    /// <summary>
    /// .fad animation/texture pack. Header has four u32 entry counts at 0x08; the entry table
    /// starts at 0x30 (Shin Hayarigami) or 0x40 (newer engine), 0x20 bytes per entry:
    /// char[8] name, u32 size, u32 type, u32 offset, 12 bytes extra. Type 0 = texture.
    /// </summary>
    class Fad
    {
        private byte[] _file;
        private List<FadEntry> _entries;

        public IReadOnlyList<FadEntry> Entries => _entries;

        public static bool Identify(byte[] head, long fileLength)
        {
            if (head.Length < 0x40)
                return false;

            return FindTableOffset(head, fileLength, out _) >= 0;
        }

        public List<NisImageFile> Load(Stream input)
        {
            _file = new byte[input.Length];
            input.Position = 0;
            input.ReadExactly(_file);

            int tableOffset = FindTableOffset(_file, _file.Length, out int count);
            if (tableOffset < 0)
                throw new InvalidOperationException("Not a supported .fad file.");

            _entries = new List<FadEntry>(count);
            for (int i = 0; i < count; i++)
            {
                int pos = tableOffset + i * 0x20;
                var entry = new FadEntry
                {
                    Index = i,
                    TableOffset = pos,
                    Name = ReadName(_file, pos),
                    Size = BinaryPrimitives.ReadInt32LittleEndian(_file.AsSpan(pos + 0x08)),
                    Type = BinaryPrimitives.ReadInt32LittleEndian(_file.AsSpan(pos + 0x0C)),
                    Offset = BinaryPrimitives.ReadInt32LittleEndian(_file.AsSpan(pos + 0x10))
                };
                entry.Data = _file.AsSpan(entry.Offset, entry.Size).ToArray();
                _entries.Add(entry);
            }

            var images = new List<NisImageFile>();
            int textureIndex = 0;
            foreach (FadEntry entry in _entries)
            {
                if (entry.Type != 0)
                    continue;

                NisTexture texture = NisTexture.TryParseFadEntry(entry.Data);
                if (texture == null)
                    continue;

                string name = $"tex_{textureIndex++:000}";
                if (!string.IsNullOrWhiteSpace(entry.Name))
                    name += "_" + entry.Name;

                entry.Image = NisImageSupport.CreateImage(texture, name);
                images.Add(entry.Image);
            }

            return images;
        }

        public void Save(Stream output)
        {
            foreach (FadEntry entry in _entries)
            {
                if (entry.Image == null || !entry.Image.ImageInfo.ContentChanged)
                    continue;

                entry.Image.Commit();
                entry.Data = entry.Image.Texture.Blob;
            }

            // Rebuild keeping the original layout: entries stay in their original order and
            // every byte between them is kept, so an unchanged file is written back identically.
            var result = new MemoryStream();
            var newOffsets = new Dictionary<int, int>();
            int cursor = 0;

            foreach (FadEntry entry in _entries.OrderBy(e => e.Offset).ThenBy(e => e.Index))
            {
                if (newOffsets.ContainsKey(entry.Offset))
                    continue;

                if (entry.Offset > cursor)
                    result.Write(_file, cursor, entry.Offset - cursor);

                newOffsets[entry.Offset] = (int)result.Position;
                result.Write(entry.Data);

                bool resized = entry.Data.Length != entry.Size;
                if (resized)
                    while (result.Position % 16 != 0)
                        result.WriteByte(0);

                cursor = Math.Max(cursor, entry.Offset + entry.Size);
            }

            if (cursor < _file.Length)
                result.Write(_file, cursor, _file.Length - cursor);

            byte[] data = result.ToArray();
            foreach (FadEntry entry in _entries)
            {
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(entry.TableOffset + 0x08), entry.Data.Length);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(entry.TableOffset + 0x10), newOffsets[entry.Offset]);
            }

            output.Write(data);
        }

        private static int FindTableOffset(byte[] data, long fileLength, out int count)
        {
            count = 0;
            long total = 0;
            for (int i = 0; i < 4; i++)
                total += BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x08 + i * 4));

            if (total <= 0 || total > 100000)
                return -1;

            foreach (int tableOffset in new[] { 0x40, 0x30 })
            {
                long tableEnd = tableOffset + total * 0x20;
                if (tableEnd > data.Length)
                    continue;

                bool valid = true;
                for (int i = 0; i < total && valid; i++)
                {
                    int pos = tableOffset + i * 0x20;
                    uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 0x08));
                    uint type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 0x0C));
                    uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 0x10));

                    valid = type < 0x100 && offset >= tableEnd && offset + (long)size <= fileLength;
                }

                if (valid)
                {
                    count = (int)total;
                    return tableOffset;
                }
            }

            return -1;
        }

        private static string ReadName(byte[] data, int pos)
        {
            int length = 0;
            while (length < 8 && data[pos + length] != 0)
                length++;

            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = data[pos + i] is >= 0x20 and < 0x7F ? (char)data[pos + i] : '_';
            return new string(chars);
        }
    }
}
