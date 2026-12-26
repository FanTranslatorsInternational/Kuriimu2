using System.Buffers.Binary;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Text;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Text;
using plugin_nis_switch.Common;

namespace plugin_nis_switch.Text
{
    /// <summary>
    /// Hayarigami 1-3 keyword table (keyword1.dat, keyword1_unpacker.py): u32 count, then 28 byte entries:
    /// u16 id, u16 size1, u32 offset1, u32 data, u16 size2, u16 size3, u32 offset2, u32 offset3, u32 data.
    /// Strings are Shift-JIS. Edited strings are written in place when they fit, otherwise appended.
    /// </summary>
    public class KeywordPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b15");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "Hayarigami keyword table",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "keyword1.dat from Hayarigami 1-3."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            if (!filePath.FullName.Contains("keyword", StringComparison.OrdinalIgnoreCase) || filePath.FullName.Contains("database", StringComparison.OrdinalIgnoreCase) && !filePath.FullName.Contains("keyword1", StringComparison.OrdinalIgnoreCase))
                return false;

            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length is < 32 or > 32 * 1024 * 1024)
                return false;

            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return KeywordState.TryParse(data, out _);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new KeywordState();
    }

    class KeywordState : NisTextState
    {
        private const int EntrySize = 28;
        private List<(int sizeField, int offsetField)> _slots;

        public override ITextEntryPager Pager { get; } = new PrefixPager();

        public static bool TryParse(byte[] d, out List<(int id, int sizeField, int offsetField)> slots)
        {
            slots = null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(d);
            int tableEnd = 4 + count * EntrySize;
            if (count is <= 0 or > 100000 || tableEnd > d.Length)
                return false;

            var result = new List<(int, int, int)>();
            for (int i = 0; i < count; i++)
            {
                int e = 4 + i * EntrySize;
                int id = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(e));
                (int size, int off)[] fields =
                [
                    (e + 2, e + 4),
                    (e + 12, e + 16),
                    (e + 14, e + 20)
                ];

                foreach ((int sizeField, int offsetField) in fields)
                {
                    int size = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(sizeField));
                    int offset = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(offsetField));
                    if (size > 0 && (offset < tableEnd || offset + size > d.Length))
                        return false;
                    result.Add((id, sizeField, offsetField));
                }
            }

            slots = result;
            return true;
        }

        protected override void Parse(byte[] data, UPath filePath)
        {
            if (!TryParse(data, out var slots))
                throw new InvalidOperationException("Not a keyword table.");

            _slots = [];
            int i = 0;
            foreach ((int id, int sizeField, int offsetField) in slots)
            {
                int size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(sizeField));
                int offset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offsetField));

                Entries.Add(new TextEntry
                {
                    Name = $"{i / 3:0000} (id {id})/{i % 3 + 1}",
                    Encoding = SjisText.Encoding,
                    TextData = size > 0 ? data.AsSpan(offset, size).ToArray() : []
                });
                _slots.Add((sizeField, offsetField));
                i++;
            }
        }

        protected override byte[] Build()
        {
            var output = new MemoryStream();
            output.Write(Original);
            byte[] table = (byte[])Original.Clone();

            for (int i = 0; i < Entries.Count; i++)
            {
                if (!Entries[i].ContentChanged)
                    continue;

                (int sizeField, int offsetField) = _slots[i];
                int oldSize = BinaryPrimitives.ReadUInt16LittleEndian(Original.AsSpan(sizeField));
                int oldOffset = BinaryPrimitives.ReadInt32LittleEndian(Original.AsSpan(offsetField));
                byte[] text = SjisText.Encoding.GetBytes(SjisText.Encoding.GetString(Entries[i].TextData));

                int offset;
                if (text.Length <= oldSize && oldSize > 0)
                {
                    offset = oldOffset;
                    Array.Clear(table, oldOffset, oldSize);
                    text.CopyTo(table, oldOffset);
                }
                else
                {
                    offset = (int)output.Length;
                    output.Position = output.Length;
                    output.Write(text);
                    output.WriteByte(0);
                    while (output.Length % 4 != 0)
                        output.WriteByte(0);
                }

                BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(sizeField), (ushort)text.Length);
                BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(offsetField), offset);
            }

            byte[] result = output.ToArray();
            table.CopyTo(result, 0);
            return result;
        }
    }
}
