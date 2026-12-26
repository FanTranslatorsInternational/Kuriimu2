using System.Text;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Text;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Text;

namespace plugin_nis_switch.Text
{
    /// <summary>
    /// Base for the NIS text tables. Entries are exposed as UTF-8 text; files without edits are written back untouched.
    /// </summary>
    abstract class NisTextState : ILoadFiles, ISaveFiles, ITextFilePluginState
    {
        protected byte[] Original;
        protected List<TextEntry> Entries = [];

        public IReadOnlyList<TextEntry> Texts => Entries;
        public IReadOnlyList<Guid> PreviewGuids => null;
        public virtual ITextEntryPager Pager => null;

        public bool ContentChanged => Entries.Any(e => e.ContentChanged);

        public async Task Load(IFileSystem fileSystem, UPath filePath, LoadContext loadContext)
        {
            using (Stream stream = await fileSystem.OpenFileAsync(filePath))
            {
                Original = new byte[stream.Length];
                stream.ReadExactly(Original);
            }

            Entries = [];
            Parse(Original, filePath);
        }

        public async Task Save(IFileSystem fileSystem, UPath savePath, SaveContext saveContext)
        {
            byte[] data = ContentChanged ? Build() : Original;

            using Stream output = await fileSystem.OpenFileAsync(savePath, FileMode.Create, FileAccess.Write);
            output.Write(data);
        }

        protected abstract void Parse(byte[] data, UPath filePath);
        protected abstract byte[] Build();

        protected static TextEntry CreateEntry(string name, string text) => new()
        {
            Name = name,
            Encoding = Encoding.UTF8,
            TextData = Encoding.UTF8.GetBytes(text)
        };

        protected static string GetText(TextEntry entry) => entry.Encoding.GetString(entry.TextData);
    }

    /// <summary>Groups entries into pages by the part of their name before the first '/'.</summary>
    class PrefixPager : ITextEntryPager
    {
        public TextEntryPage[] Page(IReadOnlyList<TextEntry> entries)
        {
            return entries
                .GroupBy(e => e.Name?.Split('/')[0] ?? string.Empty)
                .Select(g => new TextEntryPage { Name = g.Key, Entries = g.ToList() })
                .ToArray();
        }
    }
}
