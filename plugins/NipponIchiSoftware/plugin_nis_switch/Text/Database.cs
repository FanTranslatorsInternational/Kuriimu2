using System.Buffers.Binary;
using System.Text;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Text;

namespace plugin_nis_switch.Text
{
    /// <summary>
    /// Shin Hayarigami database tables (database/*.dat).
    /// Header: u32 entry count, u32 entry size, u32 string blob offset, u32 header size; then one u32 type
    /// per 4 byte field (1 = string offset into the blob), 16 byte aligned. Entries are entry size bytes.
    /// Strings are UTF-8 followed by four zero bytes (Inject_database_strings.py).
    /// </summary>
    static class Database
    {
        public const int StringType = 1;

        public static bool TryReadHeader(byte[] d, out int count, out int entrySize, out int blobOffset, out int headerSize)
        {
            count = entrySize = blobOffset = headerSize = 0;
            if (d.Length < 0x18)
                return false;

            count = BinaryPrimitives.ReadInt32LittleEndian(d);
            entrySize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(4));
            blobOffset = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(8));
            headerSize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(12));

            if (count <= 0 || entrySize <= 0 || entrySize % 4 != 0 || entrySize > 0x1000)
                return false;
            if (headerSize != Align16(0x10 + entrySize) || headerSize > d.Length)
                return false;
            if (blobOffset != Align16(headerSize + (long)count * entrySize))
                return false;

            for (int i = 0; i < entrySize / 4; i++)
                if (BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x10 + i * 4)) > 0x10)
                    return false;

            return true;
        }

        private static long Align16(long value) => (value + 15) & ~15L;

        /// <summary>Indices of the 4 byte fields that hold string offsets.</summary>
        public static int[] GetStringFields(byte[] d, int entrySize)
        {
            return Enumerable.Range(0, entrySize / 4)
                .Where(i => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0x10 + i * 4)) == StringType)
                .ToArray();
        }

        public static string ReadString(byte[] d, int offset)
        {
            int end = offset;
            while (end < d.Length && d[end] != 0)
                end++;
            return Encoding.UTF8.GetString(d, offset, end - offset);
        }
    }

    public class DatabasePlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b12");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "NIS database table",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "String tables from database.dat (characterdatabase, gamestring, keyword, selectinfo, ...)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var head = new byte[Math.Min(stream.Length, 0x1100)];
            stream.ReadExactly(head);

            if (!Database.TryReadHeader(head, out int count, out int entrySize, out int blobOffset, out _))
                return false;

            return blobOffset <= stream.Length && Database.GetStringFields(head, entrySize).Length > 0;
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new DatabaseState();
    }

    class DatabaseState : NisTextState
    {
        private int _count, _entrySize, _blobOffset, _headerSize;
        private int[] _stringFields;

        public override ITextEntryPager Pager => _stringFields.Length > 1 ? new PrefixPager() : null;

        protected override void Parse(byte[] data, UPath filePath)
        {
            if (!Database.TryReadHeader(data, out _count, out _entrySize, out _blobOffset, out _headerSize))
                throw new InvalidOperationException("Not a database table.");

            _stringFields = Database.GetStringFields(data, _entrySize);

            for (int i = 0; i < _count; i++)
            {
                int entry = _headerSize + i * _entrySize;
                ulong id = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(entry));

                foreach (int field in _stringFields)
                {
                    long offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(entry + field * 4));
                    string text = _blobOffset + offset < data.Length ? Database.ReadString(data, (int)(_blobOffset + offset)) : string.Empty;

                    string name = _stringFields.Length > 1 ? $"{i:0000} (id {id})/field {field}" : $"{i:0000} (id {id})";
                    Entries.Add(CreateEntry(name, text));
                }
            }
        }

        protected override byte[] Build()
        {
            var output = new MemoryStream();
            output.Write(Original, 0, _blobOffset);
            byte[] table = output.ToArray();

            var blob = new MemoryStream();
            int k = 0;
            for (int i = 0; i < _count; i++)
            {
                int entry = _headerSize + i * _entrySize;
                foreach (int field in _stringFields)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(entry + field * 4), (uint)blob.Length);
                    blob.Write(Entries[k++].TextData);
                    blob.Write(new byte[4]);
                }
            }

            var result = new MemoryStream();
            result.Write(table);
            blob.Position = 0;
            blob.CopyTo(result);
            return result.ToArray();
        }
    }
}
