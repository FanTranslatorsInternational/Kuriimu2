using Konnect.Extensions;
using System.Buffers.Binary;
using System.Text;
using Komponent.Streams;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Archive;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Archive;
using Konnect.Plugin.File.Archive;
using plugin_nis_switch.Images;
using plugin_nis_switch.Text;

namespace plugin_nis_switch.Archives
{
    class NisArchiveFile : ArchiveFile
    {
        public ulong Field0;
        public ulong NameOffset;
        public ulong Timestamp;
        public long OriginalOffset;

        public NisArchiveFile(ArchiveFileInfo fileInfo) : base(fileInfo)
        {
        }
    }

    /// <summary>
    /// Shared state for the NIS file system archives. Unchanged archives are copied back byte for byte.
    /// </summary>
    abstract class NisArchiveState : ILoadFiles, ISaveFiles, IReplaceFiles, IArchiveFilePluginState
    {
        protected Stream Input;
        protected List<IArchiveFile> FileList;

        public IReadOnlyList<IArchiveFile> Files => FileList;
        public bool ContentChanged => FileList.Any(x => x.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            Input = await fileSystem.OpenFileAsync(filePath);
            FileList = Read(Input);
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);

            if (!ContentChanged)
            {
                Input.Position = 0;
                await Input.CopyToAsync(output);
                return;
            }

            Write(output, FileList.Cast<NisArchiveFile>().ToList());
        }

        public void ReplaceFile(IArchiveFile afi, Stream fileData) => afi.SetFileData(fileData);

        protected abstract List<IArchiveFile> Read(Stream input);
        protected abstract void Write(Stream output, IList<NisArchiveFile> files);

        protected static void Pad(Stream output, int alignment)
        {
            long padding = (alignment - output.Position % alignment) % alignment;
            for (long i = 0; i < padding; i++)
                output.WriteByte(0);
        }

        protected static byte[] ReadBytes(Stream input, long offset, int count)
        {
            var buffer = new byte[count];
            input.Position = offset;
            input.ReadExactly(buffer);
            return buffer;
        }

        /// <summary>Suggests a plugin for well known file types inside the archives.</summary>
        public static Guid[] GuessPlugins(string path)
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            string ext = Path.GetExtension(name);

            return ext switch
            {
                ".fad" => [FadPlugin.Id],
                ".nltx" => [NltxPlugin.Id],
                ".dat" when name.StartsWith("msg") => [MsgDatPlugin.Id],
                ".dat" when name.StartsWith("anime") => [AnimeDatPlugin.Id],
                ".dat" when name == "story.dat" || name == "common_story.dat" => [StoryPlugin.Id],
                ".dat" when name is "00_tree.dat" => [TreePlugin.Id],
                ".dat" when name is "logic1.dat" or "00_logic.dat" => [IdTablePlugin.Id],
                ".dat" when name.StartsWith("keyword1") => [KeywordPlugin.Id],
                ".dat" when name.StartsWith("story") => [StoryPlugin.Id],
                ".bin" when name.StartsWith("font") => [Fonts.NisFontPlugin.Id],
                _ => null
            };
        }
    }

    /// <summary>
    /// "FAFULLFS" file system archive (newer engine): magic, u32 count, u32 unk, u64 name table offset,
    /// u64 name table size, u64 entry table offset. 48 byte entries: u64 id, u64 name offset, u64 zero,
    /// u64 size, u64 data offset (0x200 aligned), u64 timestamp.
    /// </summary>
    class FafullfsState : NisArchiveState
    {
        private uint _unk;
        private byte[] _nameTable;

        protected override List<IArchiveFile> Read(Stream input)
        {
            byte[] header = ReadBytes(input, 0, 0x28);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            _unk = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            long nameOffset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
            long nameSize = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24));
            long entryOffset = BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(input, 0x20, 8));

            _nameTable = ReadBytes(input, nameOffset, (int)nameSize);
            byte[] table = ReadBytes(input, entryOffset, count * 48);

            var result = new List<IArchiveFile>(count);
            for (int i = 0; i < count; i++)
            {
                var span = table.AsSpan(i * 48);
                ulong field0 = BinaryPrimitives.ReadUInt64LittleEndian(span);
                ulong nameOff = BinaryPrimitives.ReadUInt64LittleEndian(span[8..]);
                long size = BinaryPrimitives.ReadInt64LittleEndian(span[24..]);
                long offset = BinaryPrimitives.ReadInt64LittleEndian(span[32..]);
                ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(span[40..]);

                int end = Array.IndexOf(_nameTable, (byte)0, (int)nameOff);
                string name = Encoding.UTF8.GetString(_nameTable, (int)nameOff, (end < 0 ? _nameTable.Length : end) - (int)nameOff);

                result.Add(new NisArchiveFile(new ArchiveFileInfo
                {
                    FilePath = "/" + name.TrimStart('/'),
                    FileData = new SubStream(input, offset, size),
                    PluginIds = GuessPlugins(name)
                })
                {
                    Field0 = field0,
                    NameOffset = nameOff,
                    Timestamp = timestamp,
                    OriginalOffset = offset
                });
            }

            return result;
        }

        protected override void Write(Stream output, IList<NisArchiveFile> files)
        {
            const int align = 0x200;

            output.Write(new byte[align]);
            var offsets = new long[files.Count];

            foreach (int i in Enumerable.Range(0, files.Count).OrderBy(i => files[i].OriginalOffset))
            {
                offsets[i] = output.Position;
                files[i].WriteFileData(output, false);
                Pad(output, align);
            }

            long entryOffset = output.Position;
            var entry = new byte[48];
            for (int i = 0; i < files.Count; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(entry, files[i].Field0);
                BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(8), files[i].NameOffset);
                BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(16), 0);
                BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(24), files[i].FileSize);
                BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(32), offsets[i]);
                BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(40), files[i].Timestamp);
                output.Write(entry);
            }

            long nameOffset = output.Position;
            output.Write(_nameTable);

            var header = new byte[0x28];
            "FAFULLFS"u8.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), files.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), _unk);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), nameOffset);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), _nameTable.Length);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), entryOffset);

            output.Position = 0;
            output.Write(header);
        }
    }

    /// <summary>
    /// "PS_FS_V1" file system archive (Hayarigami): magic, u64 count, then 0x40 byte entries:
    /// char[0x30] name, u64 size, u64 offset. Data is 512 byte aligned.
    /// </summary>
    class PsFsState : NisArchiveState
    {
        private long _dataStart;

        protected override List<IArchiveFile> Read(Stream input)
        {
            int count = (int)BinaryPrimitives.ReadInt64LittleEndian(ReadBytes(input, 8, 8));
            byte[] table = ReadBytes(input, 0x10, count * 0x40);

            var result = new List<IArchiveFile>(count);
            for (int i = 0; i < count; i++)
            {
                var span = table.AsSpan(i * 0x40, 0x40);
                int nameLength = span[..0x30].IndexOf((byte)0);
                string name = Encoding.UTF8.GetString(span[..(nameLength < 0 ? 0x30 : nameLength)]);
                long size = BinaryPrimitives.ReadInt64LittleEndian(span[0x30..]);
                long offset = BinaryPrimitives.ReadInt64LittleEndian(span[0x38..]);

                result.Add(new NisArchiveFile(new ArchiveFileInfo
                {
                    FilePath = "/" + name,
                    FileData = new SubStream(input, offset, size),
                    PluginIds = GuessPlugins(name)
                })
                {
                    OriginalOffset = offset
                });
            }

            _dataStart = result.Count > 0 ? result.Cast<NisArchiveFile>().Min(f => f.OriginalOffset) : 0x10 + 0x40L * count;
            return result;
        }

        protected override void Write(Stream output, IList<NisArchiveFile> files)
        {
            // Keep the original data start (Hayarigami 1-3 aligns the table to 0x200,
            // Shin Hayarigami uses dat_packer.py's 0xA00 rule).
            long headerSize = _dataStart;
            if (headerSize < 0x10 + 0x40L * files.Count)
                headerSize = (0x10 + 0x40L * files.Count + 0x1FF) & ~0x1FFL;

            output.Position = headerSize;
            var offsets = new long[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                offsets[i] = output.Position;
                files[i].WriteFileData(output, false);
                Pad(output, 512);
            }

            output.Position = 0;
            output.Write("PS_FS_V1"u8);
            var buffer = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buffer, files.Count);
            output.Write(buffer);

            for (int i = 0; i < files.Count; i++)
            {
                var entry = new byte[0x40];
                byte[] name = Encoding.UTF8.GetBytes(files[i].FilePath.ToRelative().FullName);
                name.AsSpan(0, Math.Min(name.Length, 0x2F)).CopyTo(entry);
                BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(0x30), files[i].FileSize);
                BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(0x38), offsets[i]);
                output.Write(entry);
            }
        }
    }
}
