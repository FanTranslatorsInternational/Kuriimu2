using System.Buffers.Binary;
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

namespace plugin_nis_switch.Archives
{
    /// <summary>
    /// Id/offset table (logic1.dat, 00_logic.dat): u32 count, then (u32 id, u32 offset) pairs.
    /// Each block runs until the next offset.
    /// </summary>
    public class IdTablePlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b22");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Archive;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "NIS id table",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "Id/offset tables like logic1.dat (Hayarigami 1-3) and 00_logic.dat (Shin Hayarigami)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 12)
                return false;

            var head = new byte[4];
            stream.ReadExactly(head);
            int count = BinaryPrimitives.ReadInt32LittleEndian(head);
            if (count is <= 0 or > 100000 || 4 + count * 8L > stream.Length)
                return false;

            var table = new byte[count * 8];
            stream.ReadExactly(table);

            int previous = 4 + count * 8;
            if (BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(4)) != previous)
                return false;

            for (int i = 0; i < count; i++)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(i * 8 + 4));
                if (offset < previous || offset > stream.Length)
                    return false;
                previous = offset;
            }

            return true;
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new IdTableState();
    }

    class IdTableState : ILoadFiles, ISaveFiles, IReplaceFiles, IArchiveFilePluginState
    {
        private byte[] _original;
        private List<IArchiveFile> _files;
        private List<uint> _ids;

        public IReadOnlyList<IArchiveFile> Files => _files;
        public bool ContentChanged => _files.Any(f => f.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                _original = new byte[stream.Length];
                stream.ReadExactly(_original);
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(_original);
            _files = new List<IArchiveFile>(count);
            _ids = new List<uint>(count);

            for (int i = 0; i < count; i++)
            {
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(_original.AsSpan(4 + i * 8));
                int offset = BinaryPrimitives.ReadInt32LittleEndian(_original.AsSpan(8 + i * 8));
                int end = i + 1 < count ? BinaryPrimitives.ReadInt32LittleEndian(_original.AsSpan(16 + i * 8)) : _original.Length;

                _ids.Add(id);
                _files.Add(new ArchiveFile(new ArchiveFileInfo
                {
                    FilePath = $"/{i:0000}_{id}.bin",
                    FileData = new MemoryStream(_original, offset, end - offset, false)
                }));
            }
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            byte[] data = _original;
            if (ContentChanged)
            {
                var output = new MemoryStream();
                int headerSize = 4 + _files.Count * 8;
                output.Write(_original, 0, headerSize);

                var offsets = new List<int>();
                foreach (IArchiveFile file in _files)
                {
                    offsets.Add((int)output.Position);
                    file.WriteFileData(output, false);
                    while (output.Position % 4 != 0)
                        output.WriteByte(0);
                }

                data = output.ToArray();
                for (int i = 0; i < offsets.Count; i++)
                    BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + i * 8), offsets[i]);
            }

            using Stream stream = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            stream.Write(data);
        }

        public void ReplaceFile(IArchiveFile afi, Stream fileData) => afi.SetFileData(fileData);
    }
}
