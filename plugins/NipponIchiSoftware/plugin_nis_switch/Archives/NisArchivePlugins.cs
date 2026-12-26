using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;

namespace plugin_nis_switch.Archives
{
    public class FafullfsPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b20");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Archive;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "FAFULLFS",
            Author = ["Inochi"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "NIS file system archive (FAFULLFS .dat)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var magic = new byte[8];
            return stream.Read(magic) == 8 && magic.AsSpan().SequenceEqual("FAFULLFS"u8);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new FafullfsState();
    }

    public class PsFsPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b21");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Archive;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "PS_FS_V1",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "NIS file system archive (PS_FS_V1 .dat) from the Hayarigami games."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var magic = new byte[8];
            return stream.Read(magic) == 8 && magic.AsSpan().SequenceEqual("PS_FS_V1"u8);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new PsFsState();
    }
}
