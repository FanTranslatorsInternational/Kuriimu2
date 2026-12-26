using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Font;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Font;
using Konnect.Extensions;
using SixLabors.ImageSharp;

namespace plugin_nis_switch.Fonts
{
    public class NisFontPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b16");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Font;
        public string[] FileExtensions => ["*.bin"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "Hayarigami font",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "font_*.bin from Hayarigami 1-3 and Shin Hayarigami (glyph table + NMPLTEX1 texture)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 0x80)
                return false;

            var head = new byte[0x28];
            stream.ReadExactly(head);
            long count = BitConverter.ToInt64(head, 0x18);
            if (count is <= 0 or > 100000)
                return false;

            long need = 0x28 + count * 24 + 0x10 + 0x40;
            if (need > stream.Length)
                return false;

            var data = new byte[need];
            stream.Position = 0;
            stream.ReadExactly(data);
            return NisFont.IsNisFont(data);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new NisFontState();
    }

    class NisFontState : ILoadFiles, ISaveFiles, IAddCharacters, IRemoveCharacters
    {
        private readonly NisFont _font = new();
        private byte[] _original;
        private bool _listChanged;
        private List<FontSet> _sets;

        public IReadOnlyList<FontSet> Sets => _sets;
        public bool ContentChanged => _listChanged || _font.Characters.Any(c => c.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                _original = new byte[stream.Length];
                stream.ReadExactly(_original);
            }

            _font.Load(_original);
            _listChanged = false;
            _sets = [new FontSet { Name = filePath.GetNameWithoutExtension(), Characters = _font.Characters }];
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            byte[] data = ContentChanged ? _font.Save() : _original;

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(data);
        }

        public CharacterInfo CreateCharacterInfo(char codePoint) => new NisFontCharacter
        {
            CodePoint = codePoint,
            BoundingBox = new Size(_font.DefaultWidth, _font.CellHeight),
            GlyphPosition = Point.Empty
        };

        public bool AddCharacter(FontSet set, CharacterInfo characterInfo)
        {
            if (characterInfo is not NisFontCharacter || _font.Characters.Any(c => c.CodePoint == characterInfo.CodePoint))
                return false;

            int index = _font.Characters.FindIndex(c => c.CodePoint > characterInfo.CodePoint);
            _font.Characters.Insert(index < 0 ? _font.Characters.Count : index, characterInfo);
            characterInfo.ContentChanged = true;
            _listChanged = true;
            return true;
        }

        public bool RemoveCharacter(FontSet set, CharacterInfo characterInfo)
        {
            bool removed = _font.Characters.Remove(characterInfo);
            _listChanged |= removed;
            return removed;
        }

        public void RemoveAll(FontSet set)
        {
            if (_font.Characters.Count > 0)
                _listChanged = true;
            _font.Characters.Clear();
        }
    }
}
