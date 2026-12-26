using Kanvas;
using Kanvas.Encoding;
using Kanvas.Swizzle;
using Konnect.Contract.DataClasses.Plugin.File.Image;
using Konnect.Contract.Plugin.File.Image;
using Konnect.Plugin.File.Image;
using plugin_nis_switch.Common;
using SixLabors.ImageSharp;

namespace plugin_nis_switch.Images
{
    /// <summary>
    /// An image backed by a <see cref="NisTexture"/>. Dimensions and format are locked to the original.
    /// </summary>
    class NisImageFile : ImageFile
    {
        public NisTexture Texture { get; }

        public NisImageFile(ImageFileInfo imageInfo, NisTexture texture)
            : base(imageInfo, true, NisImageSupport.EncodingDefinition)
        {
            Texture = texture;
        }

        /// <summary>Writes the edited pixels back into the texture blob, if the image was changed.</summary>
        public void Commit()
        {
            if (!ImageInfo.ContentChanged)
                return;

            Texture.SetLinearData(ImageInfo.ImageData);
        }
    }

    static class NisImageSupport
    {
        public static EncodingDefinition EncodingDefinition { get; } = CreateDefinition();

        private static EncodingDefinition CreateDefinition()
        {
            var definition = new EncodingDefinition();
            definition.AddColorEncoding((int)NisTextureFormat.Rgba8, new Rgba(8, 8, 8, 8, "ABGR"));
            definition.AddColorEncoding((int)NisTextureFormat.Bc1, ImageFormats.Dxt1());
            definition.AddColorEncoding((int)NisTextureFormat.Bc2, ImageFormats.Dxt3());
            definition.AddColorEncoding((int)NisTextureFormat.Bc3, ImageFormats.Dxt5());
            definition.AddColorEncoding((int)NisTextureFormat.Bc7, ImageFormats.Bc7());
            return definition;
        }

        public static NisImageFile CreateImage(NisTexture texture, string name)
        {
            byte[] linear = texture.GetLinearData();

            var info = new ImageFileInfo
            {
                Name = name,
                BitDepth = texture.UnitBytes * 8 / (texture.BlockDim * texture.BlockDim),
                ImageFormat = (int)texture.Format,
                ImageSize = new Size(texture.ImageWidth, texture.ImageHeight),
                ImageData = linear
            };

            if (texture.BlockDim > 1)
            {
                info.PadSize = builder => builder.ToMultiple(texture.BlockDim);
                info.RemapPixels = context => new BcSwizzle(context);
            }

            return new NisImageFile(info, texture);
        }

        public static string FormatName(NisTextureFormat format) => format switch
        {
            NisTextureFormat.Rgba8 => "RGBA8",
            NisTextureFormat.Bc1 => "BC1",
            NisTextureFormat.Bc2 => "BC2",
            NisTextureFormat.Bc3 => "BC3",
            _ => "BC7"
        };
    }
}
