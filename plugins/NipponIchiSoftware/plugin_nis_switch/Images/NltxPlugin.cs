using Konnect.Extensions;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Image;
using plugin_nis_switch.Common;

namespace plugin_nis_switch.Images
{
    public class NltxPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b02");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Image;
        public string[] FileExtensions => ["*.nltx"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "NMPLTEX1",
            Author = ["Inochi", "iltrof", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "NIS texture (.nltx).",
            LongDescription = "Standalone NMPLTEX1 textures from Hayarigami and newer NIS Switch games."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 0x80 + Ykcmp.HeaderSize)
                return false;

            var head = new byte[Math.Min(stream.Length, 0x200)];
            stream.ReadExactly(head);

            return NisTexture.IsNmpl(head, 0);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new NltxState();
    }

    class NltxState : ILoadFiles, ISaveFiles, IImageFilePluginState
    {
        private List<NisImageFile> _images;

        public IReadOnlyList<IImageFile> Images => _images;
        public bool ContentChanged => _images.Any(x => x.ImageInfo.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            byte[] data;
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                data = new byte[stream.Length];
                stream.ReadExactly(data);
            }

            NisTexture texture = NisTexture.TryParse(data, 0)
                ?? throw new InvalidOperationException("Unsupported NMPLTEX1 texture.");

            _images = [NisImageSupport.CreateImage(texture, filePath.GetNameWithoutExtension())];
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            NisImageFile image = _images[0];
            image.Commit();

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(image.Texture.Blob);
        }
    }
}
