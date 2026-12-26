using System.Buffers.Binary;
using System.Text;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Text;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Text;

namespace plugin_gotouchi_tetsudou.Text
{
    /// <summary>
    /// Message entry .pac (message_entry_text_dumper.py / packer.py):
    /// [u32 size] "ARC\0", u16 BE 1, u16 count, u16 count, name at 0x14, u32 offsets (relative to base) at 0x34,
    /// 0x20 byte "bin\0" metadata per entry (0x20 aligned), then text records:
    /// u32 size, u32 4, u32 0, u32 0x10, u16 char count, u16 byte length, u32 0, UTF-8 text, NUL (if not empty), 4 byte alignment.
    /// </summary>
    static class MessagePac
    {
        /// <summary>Offset of "ARC\0": 0 for files cut out by RRpactool, 4 for files with the u32 size prefix.</summary>
        public static int ArcStart(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 4 && data[..4].SequenceEqual("ARC\0"u8))
                return 0;
            if (data.Length >= 8 && data.Slice(4, 4).SequenceEqual("ARC\0"u8))
                return 4;
            return -1;
        }

        public static bool IsMessagePac(ReadOnlySpan<byte> data)
        {
            int a = ArcStart(data);
            if (a < 0 || data.Length < a + 0x34)
                return false;
            if (BinaryPrimitives.ReadUInt16BigEndian(data[(a + 4)..]) != 1)
                return false;

            int count = BinaryPrimitives.ReadUInt16LittleEndian(data[(a + 6)..]);
            int count2 = BinaryPrimitives.ReadUInt16LittleEndian(data[(a + 8)..]);
            if (count != count2 || count == 0)
                return false;

            int metaStart = MetadataStart(a, count);
            if (metaStart + 4 > data.Length || !data.Slice(metaStart, 4).SequenceEqual("bin\0"u8))
                return false;

            // The first record has to be a text record (type 4).
            int first = BinaryPrimitives.ReadInt32LittleEndian(data[(a + 0x30)..]) + a;
            return first + 8 > data.Length || BinaryPrimitives.ReadInt32LittleEndian(data[(first + 4)..]) == 4;
        }

        public static int MetadataStart(int arcStart, int count)
        {
            int afterOffsets = arcStart + 0x30 + count * 4;
            int remainder = (afterOffsets - arcStart) % 0x20;
            return remainder == 0 ? afterOffsets : afterOffsets + (0x20 - remainder);
        }
    }

    public class MessagePacPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("8d1e7c52-3a9b-4f60-b2c4-6e5d4f3a2b10");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.pac"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "Message ARC (Gotouchi Tetsudou)",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Bandai Namco",
            Publisher = "Bandai Namco",
            Platform = ["Switch"],
            ShortDescription = "Message entry .pac files from Gotouchi Tetsudou."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var head = new byte[Math.Min(stream.Length, 0x10000)];
            stream.ReadExactly(head);
            return MessagePac.IsMessagePac(head);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new MessagePacState();
    }

    class MessagePacState : ILoadFiles, ISaveFiles, ITextFilePluginState
    {
        private byte[] _original;
        private int _base, _count, _metaStart;
        private byte[] _tail = [];
        private readonly List<TextEntry> _entries = [];

        public IReadOnlyList<TextEntry> Texts => _entries;
        public IReadOnlyList<Guid> PreviewGuids => null;
        public ITextEntryPager Pager => null;
        public bool ContentChanged => _entries.Any(e => e.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                _original = new byte[stream.Length];
                stream.ReadExactly(_original);
            }

            _entries.Clear();
            _base = MessagePac.ArcStart(_original);
            _count = BinaryPrimitives.ReadUInt16LittleEndian(_original.AsSpan(_base + 6));
            _metaStart = MessagePac.MetadataStart(_base, _count);

            for (int i = 0; i < _count; i++)
            {
                int meta = _metaStart + i * 0x20;
                int globalId = BinaryPrimitives.ReadUInt16LittleEndian(_original.AsSpan(meta + 4));
                int internalId = BinaryPrimitives.ReadUInt16LittleEndian(_original.AsSpan(meta + 6));

                int offset = BinaryPrimitives.ReadInt32LittleEndian(_original.AsSpan(_base + 0x30 + i * 4)) + _base;
                int type = BinaryPrimitives.ReadInt32LittleEndian(_original.AsSpan(offset + 4));
                if (type != 4)
                    throw new InvalidOperationException($"Unexpected record type {type} in entry {i}.");

                int length = BinaryPrimitives.ReadUInt16LittleEndian(_original.AsSpan(offset + 0x12));
                byte[] text = _original.AsSpan(offset + 0x18, length).ToArray();

                if (i == _count - 1)
                {
                    int end = offset + ((0x18 + length + (length > 0 ? 1 : 0) + 3) & ~3);
                    _tail = end < _original.Length ? _original.AsSpan(end).ToArray() : [];
                }

                _entries.Add(new TextEntry
                {
                    Name = $"{i:0000} (id {globalId}/{internalId})",
                    Encoding = Encoding.UTF8,
                    TextData = text
                });
            }
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            byte[] data = ContentChanged ? Build() : _original;

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(data);
        }

        private byte[] Build()
        {
            int dataStart = _metaStart + _count * 0x20;

            var output = new MemoryStream();
            output.Write(_original, 0, dataStart);
            byte[] header = output.ToArray();

            var records = new MemoryStream();
            for (int i = 0; i < _count; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(_base + 0x30 + i * 4), dataStart + (int)records.Length - _base);

                byte[] text = _entries[i].TextData;
                string str = Encoding.UTF8.GetString(text);
                int charCount = str.EnumerateRunes().Count();
                int nullTerminator = text.Length > 0 ? 1 : 0;
                int totalSize = 0x18 + text.Length + nullTerminator;

                var record = new byte[(totalSize + 3) & ~3];
                BinaryPrimitives.WriteInt32LittleEndian(record, 0x10 + text.Length + nullTerminator);
                BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), 4);
                BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(12), 0x10);
                BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(16), (ushort)charCount);
                BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(18), (ushort)text.Length);
                text.CopyTo(record, 0x18);

                records.Write(record);
            }

            var result = new MemoryStream();
            result.Write(header);
            records.Position = 0;
            records.CopyTo(result);
            result.Write(_tail);
            return result.ToArray();
        }
    }
}
