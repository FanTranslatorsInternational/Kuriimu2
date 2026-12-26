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

namespace plugin_gotouchi_tetsudou.Fonts
{
    public class BffntPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("8d1e7c52-3a9b-4f60-b2c4-6e5d4f3a2b30");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Font;
        public string[] FileExtensions => ["*.bffnt"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "BFFNT (Switch)",
            Author = ["Inochi"],
            Developer = "Nintendo",
            Publisher = "Bandai Namco",
            Platform = ["Switch"],
            ShortDescription = "Switch NintendoWare fonts (FFNT 4.x with BNTX glyph sheets)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var head = new byte[Math.Min(stream.Length, 0x60)];
            stream.ReadExactly(head);
            return Bffnt.IsBffnt(head);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new BffntState();
    }

    class BffntState : ILoadFiles, ISaveFiles, IAddCharacters, IRemoveCharacters
    {
        private readonly Bffnt _font = new();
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

        public CharacterInfo CreateCharacterInfo(char codePoint) => new BffntCharacter
        {
            CodePoint = codePoint,
            BoundingBox = new Size(_font.DefaultCharWidth, _font.CellHeight),
            GlyphPosition = Point.Empty
        };

        public bool AddCharacter(FontSet set, CharacterInfo characterInfo)
        {
            if (characterInfo is not BffntCharacter || _font.Characters.Any(c => c.CodePoint == characterInfo.CodePoint))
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
