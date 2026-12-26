using System.Buffers.Binary;
using System.Text;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Archive;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Archive;
using Konnect.Plugin.File.Archive;
using plugin_gotouchi_tetsudou.Common;
using plugin_gotouchi_tetsudou.Text;

namespace plugin_gotouchi_tetsudou.Archives
{
    class PacArchiveFile : ArchiveFile
    {
        public uint PayloadAlignment;
        public byte[] OriginalPayload;
        public byte[] OriginalVisible;
        public string CompressionType;

        public PacArchiveFile(ArchiveFileInfo fileInfo) : base(fileInfo)
        {
        }
    }

    /// <summary>
    /// "ARC\0" .pac archive (RRpactool.py). Header: magic, u16 endian marker, u16 count, u16 count,
    /// char[0x20] name at 0x10, u32 offsets at 0x30, then a name table of 0x20/0x40 byte entries.
    /// Each entry starts with u32 payload size and u32 payload alignment; the payload follows at the
    /// next multiple of that alignment after the 8 byte header. Entries are aligned like the originals.
    /// Payloads wrapped in "cmp\0" (zlib/lzma) are shown decompressed and recompressed the same way on save.
    /// </summary>
    class Pac
    {
        private byte[] _data;
        private bool _bigEndian;
        private int _firstDataOffset;
        private int _entryAlignment;
        private int _endAlignment;

        public static bool IsArc(ReadOnlySpan<byte> data) => data.Length >= 0x30 && data[..4].SequenceEqual("ARC\0"u8);

        public List<IArchiveFile> Load(byte[] data)
        {
            _data = data;
            if (!IsArc(data))
                throw new InvalidOperationException("Not an ARC archive.");

            ushort marker = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            _bigEndian = marker == 0x0001;
            int count = ReadU16(0x6);

            var offsets = new int[count];
            int pos = 0x30;
            for (int i = 0; i < count; i++, pos += 4)
                offsets[i] = (int)ReadU32(pos);

            while (pos < data.Length && data[pos] == 0)
                pos++;
            pos = (pos + 0xF) & ~0xF;

            var names = new List<(string descriptor, string fileName)>();
            for (int i = 0; i < count; i++)
            {
                int nameLength = IndexOfZero(data, pos + 0x14);
                int entrySize = nameLength < 0xC ? 0x20 : 0x40;

                string descriptor = ReadCString(data, pos, 4);
                string fileName = ReadCString(data, pos + 0x14, entrySize - 0x14);
                names.Add((descriptor, fileName));
                pos += entrySize;
            }

            _firstDataOffset = count > 0 ? offsets.Min() : data.Length;
            _entryAlignment = count > 0 ? offsets.Select(PowerOfTwoAlignment).Min() : 4;
            _endAlignment = PowerOfTwoAlignment(data.Length);

            var result = new List<IArchiveFile>();
            var usedNames = new HashSet<string>();
            for (int i = 0; i < count; i++)
            {
                int stored = offsets[i];
                int size = (int)ReadU32(stored);
                uint alignment = ReadU32(stored + 4);
                int start = (int)Align(stored + 8, alignment);
                int end = i + 1 < count ? offsets[i + 1] : data.Length;
                if (start > end || start + size > end)
                    throw new InvalidOperationException($"Entry {i} at 0x{stored:X} doesn't fit in the archive.");

                byte[] payload = data.AsSpan(start, size).ToArray();
                string compression = Cmp.IsCompressed(payload) ? Cmp.GetType(payload) : null;
                byte[] visible = compression != null ? Cmp.Decompress(payload) : payload;

                // Message archives have no names in the table, but each one carries its own at 0x10.
                string fileName = names[i].fileName;
                if (string.IsNullOrEmpty(fileName) && IsArc(visible))
                    fileName = ReadCString(visible, 0x10, 0x20);

                string name = BuildName(fileName, names[i].descriptor, i);
                if (!usedNames.Add(name))
                {
                    name = $"{Path.GetFileNameWithoutExtension(name)}_{i:0000}{Path.GetExtension(name)}";
                    usedNames.Add(name);
                }

                result.Add(new PacArchiveFile(new ArchiveFileInfo
                {
                    FilePath = "/" + name,
                    FileData = new MemoryStream(visible),
                    PluginIds = GuessPlugins(visible)
                })
                {
                    PayloadAlignment = alignment,
                    OriginalPayload = payload,
                    OriginalVisible = visible,
                    CompressionType = compression
                });
            }

            return result;
        }

        public byte[] Save(IList<PacArchiveFile> files)
        {
            var output = new MemoryStream();
            output.Write(_data, 0, _firstDataOffset);

            var offsets = new List<int>();
            foreach (PacArchiveFile file in files)
            {
                // Entries start on their own payload alignment (0x4000 for effects, 0x1000 for most, 4 for messages).
                PadTo(output, Align((int)output.Length, Math.Max((uint)_entryAlignment, file.PayloadAlignment)));
                int offset = (int)output.Length;
                offsets.Add(offset);

                byte[] payload = GetPayload(file);
                var header = new byte[8];
                WriteU32(header, 0, (uint)payload.Length);
                WriteU32(header, 4, file.PayloadAlignment);
                output.Write(header);
                PadTo(output, Align(offset + 8, file.PayloadAlignment));
                output.Write(payload);
            }

            uint maxAlignment = files.Count > 0 ? files.Max(f => f.PayloadAlignment) : 0x1000;
            PadTo(output, Align((int)output.Length, Math.Min((uint)_endAlignment, Math.Max(maxAlignment, (uint)_entryAlignment))));

            byte[] result = output.ToArray();
            for (int i = 0; i < offsets.Count; i++)
                WriteU32(result, 0x30 + i * 4, (uint)offsets[i]);

            return result;
        }

        private static byte[] GetPayload(PacArchiveFile file)
        {
            if (!file.ContentChanged)
                return file.OriginalPayload;

            var buffer = new MemoryStream();
            file.WriteFileData(buffer, false);
            byte[] visible = buffer.ToArray();

            if (visible.AsSpan().SequenceEqual(file.OriginalVisible))
                return file.OriginalPayload;

            return file.CompressionType != null ? Cmp.Compress(file.CompressionType, visible) : visible;
        }

        private static int PowerOfTwoAlignment(int value)
        {
            int alignment = 0x10000;
            while (alignment > 1 && value % alignment != 0)
                alignment >>= 1;
            return alignment;
        }

        private static int Align(int value, uint alignment) =>
            alignment <= 1 ? value : (int)((value + alignment - 1) / alignment * alignment);

        private static void PadTo(MemoryStream output, int length)
        {
            while (output.Length < length)
                output.WriteByte(0);
        }

        public static Guid[] GuessPlugins(byte[] data)
        {
            if (MessagePac.IsMessagePac(data))
                return [MessagePacPlugin.Id, PacPlugin.Id];
            if (Images.BftexTexture.FindBrti(data) >= 0)
                return [Images.BftexPlugin.Id];
            if (Images.BntxFile.IsBntx(data))
                return [Images.BntxPlugin.Id];
            if (Fonts.Bffnt.IsBffnt(data))
                return [Fonts.BffntPlugin.Id];
            if (Cmp.IsCompressed(data) || IsArc(data))
                return [PacPlugin.Id];
            return null;
        }

        private static string BuildName(string fileName, string descriptor, int index)
        {
            string name = string.IsNullOrEmpty(fileName) ? $"entry_{index:0000}" : SafeName(fileName);
            if (!name.Contains('.'))
            {
                string desc = SafeName(descriptor).Trim('.');
                name += string.IsNullOrEmpty(desc) || desc == "unnamed" ? ".bin" : "." + desc.ToLowerInvariant();
            }
            return name;
        }

        private static string SafeName(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in name.Replace('\\', '_').Replace('/', '_').Replace(':', '_'))
                sb.Append(c is >= ' ' and < (char)127 ? c : '_');
            string result = sb.ToString().Trim(' ', '.');
            return result.Length == 0 ? "unnamed" : result;
        }

        private static int IndexOfZero(byte[] data, int start)
        {
            int index = Array.IndexOf(data, (byte)0, start);
            return index < 0 ? int.MaxValue : index - start;
        }

        private static string ReadCString(byte[] data, int offset, int max)
        {
            int length = 0;
            while (length < max && offset + length < data.Length && data[offset + length] != 0)
                length++;
            return Encoding.ASCII.GetString(data, offset, length).Trim();
        }

        private int ReadU16(int offset) => _bigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(offset))
            : BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset));

        private uint ReadU32(int offset) => _bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(offset))
            : BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset));

        private void WriteU32(byte[] buffer, int offset, uint value)
        {
            if (_bigEndian)
                BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset), value);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);
        }
    }

    public class PacPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("8d1e7c52-3a9b-4f60-b2c4-6e5d4f3a2b01");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Archive;
        public string[] FileExtensions => ["*.pac"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "ARC (Gotouchi Tetsudou)",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Bandai Namco",
            Publisher = "Bandai Namco",
            Platform = ["Switch", "Wii U"],
            ShortDescription = "ARC .pac archives from Gotouchi Tetsudou, including cmp zlib/lzma compressed ones."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 0x30)
                return false;

            var head = new byte[Math.Min(stream.Length, 0x40)];
            stream.ReadExactly(head);

            if (Pac.IsArc(head))
            {
                // Message archives open in the text editor instead.
                var more = new byte[Math.Min(stream.Length, 0x10000)];
                stream.Position = 0;
                stream.ReadExactly(more);
                return !MessagePac.IsMessagePac(more);
            }

            if (!Cmp.IsCompressed(head) || stream.Length > 256 * 1024 * 1024)
                return false;

            var data = new byte[stream.Length];
            stream.Position = 0;
            stream.ReadExactly(data);

            try
            {
                return Pac.IsArc(Cmp.Decompress(data));
            }
            catch
            {
                return false;
            }
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new PacState();
    }

    class PacState : ILoadFiles, ISaveFiles, IReplaceFiles, IArchiveFilePluginState
    {
        private readonly Pac _pac = new();
        private byte[] _original;
        private List<IArchiveFile> _files;

        public IReadOnlyList<IArchiveFile> Files => _files;
        public bool ContentChanged => _files.Any(f => f.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                _original = new byte[stream.Length];
                stream.ReadExactly(_original);
            }

            byte[] data = Cmp.IsCompressed(_original) ? Cmp.Decompress(_original) : _original;
            _files = _pac.Load(data);
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            byte[] data = _original;
            if (ContentChanged)
            {
                data = _pac.Save(_files.Cast<PacArchiveFile>().ToList());
                if (Cmp.IsCompressed(_original))
                    data = Cmp.Compress(Cmp.GetType(_original), data);
            }

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(data);
        }

        public void ReplaceFile(IArchiveFile afi, Stream fileData) => afi.SetFileData(fileData);
    }
}
