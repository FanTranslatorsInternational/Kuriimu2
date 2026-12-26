using System.Buffers.Binary;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.DataClasses.Plugin.File.Text;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Text;

namespace plugin_nis_switch.Text
{
    class AnimeToken
    {
        public bool IsString;
        public string Value;
        public byte[] Raw;
    }

    class AnimeRecord
    {
        public uint Id;
        public List<AnimeToken> Tokens = [];
        public byte[] Tail = [];
    }

    /// <summary>
    /// anime.dat: u32 record count; each record is u32 size (covering the rest), u32 id, then a mix of
    /// u32 values and length prefixed strings, tokenized the same way as the NIS archive tool.
    /// </summary>
    static class AnimeDat
    {
        public static List<AnimeRecord> Parse(byte[] d, out int end)
        {
            if (d.Length < 12)
                throw new InvalidOperationException("File too small.");

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(d);
            if (count is 0 or >= 100000)
                throw new InvalidOperationException("Not an anime table.");

            var records = new List<AnimeRecord>();
            int pos = 4;
            while (pos + 8 <= d.Length && records.Count < count)
            {
                int size = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(pos));
                if (size < 4 || pos + 4L + size > d.Length)
                    throw new InvalidOperationException($"Bad record size at 0x{pos:X}.");

                var record = new AnimeRecord { Id = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 4)) };
                int recordEnd = pos + 4 + size;
                int p = pos + 8;

                while (p < recordEnd)
                {
                    if (p + 4 > recordEnd)
                    {
                        record.Tail = d.AsSpan(p, recordEnd - p).ToArray();
                        break;
                    }

                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p));
                    int sp = p;
                    if (v > 0 && v <= recordEnd - p - 4 && d[p + 4 + v - 1] == 0
                        && LpString.TryRead(d, ref sp, out string s) && s.All(c => c >= ' ' || c is '\n' or '\r' or '\t')
                        && !(s.Length == 1 && s[0] < 0x80))
                    {
                        record.Tokens.Add(new AnimeToken { IsString = true, Value = s });
                        p = sp;
                    }
                    else
                    {
                        record.Tokens.Add(new AnimeToken { Raw = d.AsSpan(p, 4).ToArray() });
                        p += 4;
                    }
                }

                records.Add(record);
                pos = recordEnd;
            }

            if (records.Count != count)
                throw new InvalidOperationException($"Expected {count} records, got {records.Count}.");

            end = pos;
            return records;
        }

        public static byte[] Build(IList<AnimeRecord> records, byte[] trailing)
        {
            var output = new MemoryStream();
            LpString.WriteU32(output, (uint)records.Count);

            foreach (AnimeRecord r in records)
            {
                var body = new MemoryStream();
                foreach (AnimeToken t in r.Tokens)
                {
                    if (t.IsString)
                        LpString.Write(body, t.Value);
                    else
                        body.Write(t.Raw);
                }
                body.Write(r.Tail);

                LpString.WriteU32(output, (uint)body.Length + 4);
                LpString.WriteU32(output, r.Id);
                body.Position = 0;
                body.CopyTo(output);
            }

            output.Write(trailing);
            return output.ToArray();
        }
    }

    public class AnimeDatPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b11");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "NIS anime.dat",
            Author = ["Inochi"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "NIS animation id/string table (anime.dat)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length is < 12 or > 64 * 1024 * 1024)
                return false;

            var data = new byte[stream.Length];
            stream.ReadExactly(data);

            try
            {
                // msg.dat uses the same record chain; it has its own plugin.
                if (MsgDat.Parse(data.AsSpan(0, Math.Min(data.Length, 0x1000)).ToArray(), headerOnly: true).Count == 1)
                    return false;
            }
            catch
            {
                // Not a msg table.
            }

            try
            {
                var records = AnimeDat.Parse(data, out int end);
                return end == data.Length && records.Any(r => r.Tokens.Any(t => t.IsString && t.Value.Length > 0));
            }
            catch
            {
                return false;
            }
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new AnimeDatState();
    }

    class AnimeDatState : NisTextState
    {
        private List<AnimeRecord> _records;
        private byte[] _trailing;
        private readonly List<AnimeToken> _entryTokens = [];

        public override ITextEntryPager Pager { get; } = new PrefixPager();

        protected override void Parse(byte[] data, UPath filePath)
        {
            _entryTokens.Clear();
            _records = AnimeDat.Parse(data, out int end);
            _trailing = data.AsSpan(end).ToArray();

            for (int i = 0; i < _records.Count; i++)
            {
                int si = 0;
                foreach (AnimeToken token in _records[i].Tokens.Where(t => t.IsString))
                {
                    if (IsText(token.Value))
                    {
                        Entries.Add(CreateEntry($"{i:0000} (id {_records[i].Id})/{si}", token.Value));
                        _entryTokens.Add(token);
                    }
                    si++;
                }
            }
        }

        // Skip ids like TALK_ID_0000_002_00 and file names; they are not meant to be translated.
        private static readonly System.Text.RegularExpressions.Regex Identifier = new(@"^([A-Z0-9_]+|[A-Za-z0-9_\-]+(/[A-Za-z0-9_\-.]+)+|[A-Za-z0-9_\-]+\.[a-z0-9]{2,4})$");

        private static bool IsText(string value) => value.Length > 0 && !Identifier.IsMatch(value);

        protected override byte[] Build()
        {
            for (int i = 0; i < Entries.Count; i++)
                _entryTokens[i].Value = GetText(Entries[i]);

            return AnimeDat.Build(_records, _trailing);
        }
    }
}
