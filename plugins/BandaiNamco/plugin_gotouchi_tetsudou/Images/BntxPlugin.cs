using Kanvas.Swizzle;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Image;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Image;
using Konnect.Plugin.File.Image;
using plugin_gotouchi_tetsudou.Common;
using SixLabors.ImageSharp;

namespace plugin_gotouchi_tetsudou.Images
{
    public class BntxPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("8d1e7c52-3a9b-4f60-b2c4-6e5d4f3a2b21");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Image;
        public string[] FileExtensions => ["*.bntx"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "BNTX (Switch)",
            Author = ["Inochi"],
            Developer = "Nintendo",
            Publisher = "Bandai Namco",
            Platform = ["Switch"],
            ShortDescription = "Switch BNTX texture containers: every texture and array layer, with mip maps."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var head = new byte[Math.Min(stream.Length, 0x40)];
            stream.ReadExactly(head);
            return BntxFile.IsBntx(head);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new BntxState();
    }

    class BntxState : ILoadFiles, ISaveFiles, IImageFilePluginState
    {
        private BntxFile _file;
        private List<IImageFile> _images;
        private List<(BntxTexture texture, int layer)> _sources;

        public IReadOnlyList<IImageFile> Images => _images;
        public bool ContentChanged => _images.Any(i => i.ImageInfo.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            byte[] data;
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                data = new byte[stream.Length];
                stream.ReadExactly(data);
            }

            _file = BntxFile.Parse(data);
            _images = [];
            _sources = [];

            foreach (BntxTexture tex in _file.Textures)
            {
                for (int layer = 0; layer < tex.ArrayLength; layer++)
                {
                    var mips = new List<byte[]>();
                    for (int m = 0; m < tex.MipCount; m++)
                        mips.Add(_file.GetLinear(tex, layer, m));

                    var definition = new EncodingDefinition();
                    definition.AddColorEncoding(0, Tegra.GetEncoding(tex.FormatType, tex.ChannelSelect));

                    var info = new ImageFileInfo
                    {
                        Name = tex.ArrayLength > 1 ? $"{tex.Name} [{layer}]" : tex.Name,
                        BitDepth = tex.UnitBytes * 8 / (tex.BlockDim * tex.BlockDim),
                        ImageFormat = 0,
                        ImageSize = new Size(tex.Width, tex.Height),
                        ImageData = mips[0],
                        MipMapData = mips.Count > 1 ? mips.Skip(1).ToList() : null
                    };

                    if (tex.BlockDim > 1)
                    {
                        info.PadSize = builder => builder.ToMultiple(4);
                        info.RemapPixels = context => new BcSwizzle(context);
                    }

                    _images.Add(new ImageFile(info, true, definition));
                    _sources.Add((tex, layer));
                }
            }
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            for (int i = 0; i < _images.Count; i++)
            {
                IImageFile image = _images[i];
                if (!image.ImageInfo.ContentChanged)
                    continue;

                (BntxTexture tex, int layer) = _sources[i];
                if (image.ImageInfo.ImageSize != new Size(tex.Width, tex.Height))
                    throw new InvalidOperationException($"'{image.ImageInfo.Name}' has to stay {tex.Width}x{tex.Height}.");

                var mips = new List<byte[]> { image.ImageInfo.ImageData };
                if (image.ImageInfo.MipMapData != null)
                    mips.AddRange(image.ImageInfo.MipMapData);

                for (int m = 0; m < Math.Min(mips.Count, tex.MipCount); m++)
                    _file.SetLinear(tex, layer, m, mips[m]);
            }

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(_file.Data);
        }
    }
}
