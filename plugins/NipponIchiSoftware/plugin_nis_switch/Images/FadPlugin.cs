using Konnect.Extensions;
using System.Buffers.Binary;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Image;

namespace plugin_nis_switch.Images
{
    public class FadPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b01");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Image;
        public string[] FileExtensions => ["*.fad"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "FAD",
            Author = ["Inochi", "iltrof", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "NIS animation/texture pack (.fad).",
            LongDescription = "Textures in .fad packs from Shin Hayarigami and newer NIS Switch games (YKCMP v4/LZ4, Switch swizzle, RGBA8/BC1/BC2/BC3/BC7)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            if (!(filePath.GetExtensionWithDot() ?? "").Equals(".fad", StringComparison.OrdinalIgnoreCase))
                return false;

            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 0x60)
                return false;

            var header = new byte[0x40];
            stream.ReadExactly(header);

            long total = 0;
            for (int i = 0; i < 4; i++)
                total += BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x08 + i * 4));
            if (total <= 0 || 0x40 + total * 0x20 > stream.Length)
                return false;

            var head = new byte[0x40 + total * 0x20];
            stream.Position = 0;
            stream.ReadExactly(head);

            return Fad.Identify(head, stream.Length);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new FadState();
    }

    class FadState : ILoadFiles, ISaveFiles, IImageFilePluginState
    {
        private readonly Fad _fad = new();
        private List<NisImageFile> _images;

        public IReadOnlyList<IImageFile> Images => _images;
        public bool ContentChanged => _images.Any(x => x.ImageInfo.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            _images = _fad.Load(stream);
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            _fad.Save(output);
        }
    }
}
