using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;
using Konnect.Contract.Plugin.File.Text;
using plugin_nis_switch.Common;

namespace plugin_nis_switch.Text
{
    enum StoryTokenKind
    {
        Command,
        String,
        Padding
    }

    class StoryToken
    {
        public StoryTokenKind Kind;

        /// <summary>The raw bytes of the token, including any trailing alignment padding.</summary>
        public byte[] Raw;

        public int CommandId;
        public byte[] Args;

        /// <summary>For strings: the inverted Shift-JIS bytes without terminator/padding.</summary>
        public byte[] StringBytes;
    }

    class StoryRun
    {
        public int Start;
        public int End;
        public string Speaker;
    }

    class StoryScript
    {
        public uint Id;
        public List<StoryToken> Tokens;
        public List<StoryRun> Runs = [];
        public byte[] Original;
    }

    /// <summary>
    /// Hayarigami story scripts (story.dat / story1.dat ...): u32 header size, u32 count, then (u32 id, u32 offset) pairs.
    /// Every script is a stream of commands (0xFF, u8 size, u16 id, args, padded to 4) and text
    /// (inverted Shift-JIS, padded to 4). Text plus the inline commands between it (line breaks, ruby,
    /// keywords, font changes, ...) is exposed as one entry, inline commands as &lt;NAME:hex&gt; tags.
    /// </summary>
    static class Story
    {
        // Commands that can appear inside a line of text.
        private static readonly HashSet<int> InlineCommands = [201, 202, 203, 204, 205, 206, 207, 208, 209, 210, 211, 212, 213, 214, 215, 216, 217, 218, 219, 2001];

        public const int LineBreak = 204;
        public const int Ruby = 208;

        public static readonly Dictionary<int, string> Names = new()
        {
            [1] = "DEMO", [2] = "DEMOtm", [3] = "PAGE", [4] = "PAGEtm", [99] = "EXTEND", [101] = "JUMP", [102] = "SELECT", [103] = "SELECTtm",
            [104] = "SI", [105] = "SItm", [106] = "IF", [107] = "IFtm", [108] = "IFPARAM", [109] = "IFPARAMtm", [114] = "IFRV", [115] = "IFRVtm",
            [116] = "SELECT_ITEM", [117] = "SELECT_ITEMtm", [201] = "WAIT", [202] = "BWAIT", [203] = "TWAIT", [204] = "BR", [205] = "FONT",
            [206] = "FONTtm", [207] = "MSPEED", [208] = "RUBY", [209] = "RUBYtm", [210] = "TEXT_LEFT", [211] = "TEXT_RIGHT", [212] = "TEXT_TOP",
            [213] = "EMBED", [214] = "SPACE", [215] = "CURSOR", [216] = "TEXT_FADE", [217] = "ICON", [218] = "EMBED_PARAM", [219] = "TEXT_MODE",
            [255] = "NML", [1310] = "YES_NO_DLG", [2001] = "KEYWORD", [2013] = "DATABASE", [2014] = "SPEAKER"
        };

        private static readonly Dictionary<string, int> Ids = Names.ToDictionary(x => x.Value, x => x.Key, StringComparer.OrdinalIgnoreCase);

        #region Table

        public static bool TryReadTable(byte[] d, out List<(uint id, int offset)> table)
        {
            table = null;
            if (d.Length < 16)
                return false;

            int headerSize = BinaryPrimitives.ReadInt32LittleEndian(d);
            int count = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(4));
            if (count <= 0 || count > 100000 || headerSize != 8 + count * 8 || headerSize > d.Length)
                return false;

            table = new List<(uint, int)>(count);
            int previous = headerSize;
            for (int i = 0; i < count; i++)
            {
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(8 + i * 8));
                int offset = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(12 + i * 8));
                if (offset < previous || offset > d.Length)
                    return false;

                table.Add((id, offset));
                previous = offset;
            }

            // The first script has to start with a command.
            return table[0].offset == d.Length || d[table[0].offset] == 0xFF;
        }

        #endregion

        #region Tokenizing

        public static List<StoryToken> Tokenize(byte[] d)
        {
            var tokens = new List<StoryToken>();
            int pos = 0;

            while (pos < d.Length)
            {
                byte b = d[pos];
                if (b == 0xFF && pos + 4 <= d.Length)
                {
                    int size = d[pos + 1];
                    int id = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(pos + 2));
                    if (size < 4)
                        size = 4;

                    int end = Math.Min(pos + size, d.Length);
                    var args = d.AsSpan(pos + 4, end - pos - 4).ToArray();

                    // Hayarigami 1-3: MSG_UNK_913 has 6 bytes that are not counted in its size.
                    if (id == 913 && size == 6)
                        end = Math.Min(end + 6, d.Length);

                    end = AlignZeros(d, end);
                    tokens.Add(new StoryToken { Kind = StoryTokenKind.Command, CommandId = id, Args = args, Raw = d.AsSpan(pos, end - pos).ToArray() });
                    pos = end;
                }
                else if (b == 0x00)
                {
                    int end = pos;
                    while (end < d.Length && d[end] == 0)
                        end++;
                    tokens.Add(new StoryToken { Kind = StoryTokenKind.Padding, Raw = d.AsSpan(pos, end - pos).ToArray() });
                    pos = end;
                }
                else
                {
                    int end = pos;
                    while (end < d.Length && d[end] != 0x00 && d[end] != 0xFF)
                        end++;

                    var str = d.AsSpan(pos, end - pos).ToArray();
                    end = AlignZeros(d, end);
                    tokens.Add(new StoryToken { Kind = StoryTokenKind.String, StringBytes = str, Raw = d.AsSpan(pos, end - pos).ToArray() });
                    pos = end;
                }
            }

            return tokens;
        }

        // Consumes zero bytes up to the next 4 byte boundary.
        private static int AlignZeros(byte[] d, int pos)
        {
            while (pos < d.Length && pos % 4 != 0 && d[pos] == 0)
                pos++;
            return pos;
        }

        public static List<StoryRun> FindRuns(List<StoryToken> tokens)
        {
            var runs = new List<StoryRun>();
            string speaker = null;

            int i = 0;
            while (i < tokens.Count)
            {
                StoryToken t = tokens[i];
                if (t.Kind == StoryTokenKind.Command)
                {
                    if (t.CommandId == 2014 && t.Args.Length >= 6)
                        speaker = BinaryPrimitives.ReadUInt16LittleEndian(t.Args.AsSpan(4)).ToString();
                    else if (t.CommandId == 3)
                        speaker = null;
                }

                if (t.Kind != StoryTokenKind.String)
                {
                    i++;
                    continue;
                }

                int start = i, lastString = i;
                int j = i + 1;
                while (j < tokens.Count)
                {
                    StoryToken n = tokens[j];
                    if (n.Kind == StoryTokenKind.String)
                        lastString = j;
                    else if (n.Kind == StoryTokenKind.Command && !InlineCommands.Contains(n.CommandId))
                        break;
                    j++;
                }

                runs.Add(new StoryRun { Start = start, End = lastString + 1, Speaker = speaker });
                i = lastString + 1;
            }

            return runs;
        }

        #endregion

        #region Text conversion

        public static string ToText(List<StoryToken> tokens, StoryRun run)
        {
            var sb = new StringBuilder();
            bool previousWasString = false;
            for (int i = run.Start; i < run.End; i++)
            {
                StoryToken t = tokens[i];
                switch (t.Kind)
                {
                    case StoryTokenKind.String:
                        // Two separate strings in a row (e.g. select choices) keep their boundary.
                        if (previousWasString)
                            sb.Append("<SPLIT>");
                        sb.Append(EscapeText(SjisText.DecodeInverted(t.StringBytes)));
                        break;

                    case StoryTokenKind.Command:
                        sb.Append(CommandToTag(t));
                        if (t.CommandId == LineBreak)
                            sb.Append('\n');
                        break;
                }

                if (t.Kind != StoryTokenKind.Padding)
                    previousWasString = t.Kind == StoryTokenKind.String;
            }

            return sb.ToString();
        }

        private static string CommandToTag(StoryToken t)
        {
            string name = Names.TryGetValue(t.CommandId, out string n) ? n : $"CMD_{t.CommandId}";

            // Ruby: u8 length, inverted text, NUL.
            if (t.CommandId == Ruby && t.Args.Length >= 2 && t.Args[0] == t.Args.Length - 2 && t.Args[^1] == 0)
                return $"<RUBY \"{SjisText.DecodeInverted(t.Args.AsSpan(1, t.Args[0]))}\">";

            return t.Args.Length == 0 ? $"<{name}>" : $"<{name}:{Convert.ToHexString(t.Args)}>";
        }

        private static string EscapeText(string text) => text.Replace("<", "<<");

        /// <summary>Serializes edited text back into tokens. Bare line breaks become <paramref name="defaultBreak"/>.</summary>
        public static byte[] FromText(string text, byte[] defaultBreak)
        {
            var output = new MemoryStream();
            var str = new StringBuilder();

            void FlushString()
            {
                if (str.Length == 0)
                    return;

                byte[] bytes = SjisText.EncodeInverted(str.ToString());
                output.Write(bytes);
                Pad(output);
                str.Clear();
            }

            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '<' && i + 1 < text.Length && text[i + 1] == '<')
                {
                    str.Append('<');
                    i += 2;
                    continue;
                }

                if (c == '<')
                {
                    int close = FindTagEnd(text, i);
                    if (close < 0)
                        throw new InvalidOperationException($"Unclosed tag in \"{text}\".");

                    FlushString();
                    string tagText = text.Substring(i + 1, close - i - 1);
                    if (tagText.Equals("SPLIT", StringComparison.OrdinalIgnoreCase))
                    {
                        // A string that fills its 4 bytes exactly needs a terminator before the next one.
                        if (output.Length > 0 && output.Length % 4 == 0 && output.GetBuffer()[output.Length - 1] != 0)
                            output.Write(new byte[4]);
                        i = close + 1;
                        continue;
                    }

                    byte[] command = ParseTag(tagText, out int commandId);
                    output.Write(command);
                    Pad(output);
                    i = close + 1;

                    // The newline shown after a line break tag belongs to the tag.
                    if (commandId == LineBreak)
                    {
                        if (i < text.Length && text[i] == '\r') i++;
                        if (i < text.Length && text[i] == '\n') i++;
                    }
                    continue;
                }

                if (c == '\n' || c == '\r')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    FlushString();
                    output.Write(defaultBreak);
                    Pad(output);
                    i++;
                    continue;
                }

                str.Append(c);
                i++;
            }

            FlushString();
            return output.ToArray();
        }

        private static int FindTagEnd(string text, int start)
        {
            bool quoted = false;
            for (int i = start + 1; i < text.Length; i++)
            {
                if (text[i] == '"')
                    quoted = !quoted;
                else if (text[i] == '>' && !quoted)
                    return i;
            }
            return -1;
        }

        private static byte[] ParseTag(string tag, out int commandId)
        {
            string name = tag, value = null;

            int space = tag.IndexOf(' ');
            int colon = tag.IndexOf(':');
            if (space > 0 && (colon < 0 || space < colon))
            {
                name = tag[..space];
                value = tag[(space + 1)..].Trim();
            }
            else if (colon > 0)
            {
                name = tag[..colon];
                value = tag[(colon + 1)..].Trim();
            }

            if (Ids.TryGetValue(name, out int id))
                commandId = id;
            else if (name.StartsWith("CMD_", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                commandId = id;
            else
                throw new InvalidOperationException($"Unknown tag <{tag}>.");

            byte[] args;
            if (commandId == Ruby && value != null && value.StartsWith('"'))
            {
                byte[] ruby = SjisText.EncodeInverted(value.Trim('"'));
                if (ruby.Length > 250)
                    throw new InvalidOperationException("Ruby text too long.");
                args = new byte[ruby.Length + 2];
                args[0] = (byte)ruby.Length;
                ruby.CopyTo(args, 1);
            }
            else
            {
                args = string.IsNullOrEmpty(value) ? [] : Convert.FromHexString(value);
            }

            if (args.Length + 4 > 0xFF)
                throw new InvalidOperationException($"Tag <{tag}> is too long.");

            var command = new byte[4 + args.Length];
            command[0] = 0xFF;
            command[1] = (byte)command.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(command.AsSpan(2), (ushort)commandId);
            args.CopyTo(command, 4);
            return command;
        }

        private static void Pad(Stream output)
        {
            while (output.Position % 4 != 0)
                output.WriteByte(0);
        }

        #endregion
    }

    public class StoryPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b14");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "NIS story script",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "Story scripts (story.dat) from Hayarigami 1-3, Shin Hayarigami and Shin Hayarigami 2.",
            LongDescription = "Text with inline commands shown as <NAME:hex> tags. A plain line break inserts the file's most common <BR>. Write << for a literal <."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 16)
                return false;

            var head = new byte[8];
            stream.ReadExactly(head);
            int headerSize = BinaryPrimitives.ReadInt32LittleEndian(head);
            int count = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
            if (count <= 0 || count > 100000 || headerSize != 8 + count * 8 || headerSize > stream.Length)
                return false;

            var table = new byte[headerSize];
            stream.Position = 0;
            stream.ReadExactly(table);

            int previous = headerSize;
            for (int i = 0; i < count; i++)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(12 + i * 8));
                if (offset < previous || offset > stream.Length)
                    return false;
                previous = offset;
            }

            int first = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(12));
            if (first >= stream.Length)
                return false;

            stream.Position = first;
            return stream.ReadByte() == 0xFF;
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new StoryState();
    }

    class StoryState : NisTextState
    {
        private List<StoryScript> _scripts;
        private int _headerSize;
        private byte[] _defaultBreak;
        private readonly List<(StoryScript script, StoryRun run)> _entryRuns = [];

        public override ITextEntryPager Pager { get; } = new PrefixPager();

        protected override void Parse(byte[] data, UPath filePath)
        {
            if (!Story.TryReadTable(data, out var table))
                throw new InvalidOperationException("Not a story script table.");

            _entryRuns.Clear();
            _headerSize = BinaryPrimitives.ReadInt32LittleEndian(data);
            _scripts = new List<StoryScript>(table.Count);

            var breaks = new Dictionary<string, (int count, byte[] raw)>();
            for (int i = 0; i < table.Count; i++)
            {
                int start = table[i].offset;
                int end = i + 1 < table.Count ? table[i + 1].offset : data.Length;
                byte[] scriptData = data.AsSpan(start, end - start).ToArray();

                var script = new StoryScript { Id = table[i].id, Original = scriptData, Tokens = Story.Tokenize(scriptData) };
                script.Runs = Story.FindRuns(script.Tokens);
                _scripts.Add(script);

                foreach (StoryToken t in script.Tokens.Where(t => t.Kind == StoryTokenKind.Command && t.CommandId == Story.LineBreak))
                {
                    string key = Convert.ToHexString(t.Args);
                    breaks[key] = breaks.TryGetValue(key, out var v) ? (v.count + 1, v.raw) : (1, t.Raw.AsSpan(0, 4 + t.Args.Length).ToArray());
                }

                for (int r = 0; r < script.Runs.Count; r++)
                {
                    StoryRun run = script.Runs[r];
                    string name = $"{script.Id}/{r:000}" + (run.Speaker != null ? $" (speaker {run.Speaker})" : string.Empty);
                    Entries.Add(CreateEntry(name, Story.ToText(script.Tokens, run)));
                    _entryRuns.Add((script, run));
                }
            }

            _defaultBreak = breaks.Count > 0
                ? breaks.Values.OrderByDescending(v => v.count).First().raw
                : [0xFF, 0x06, 0xCC, 0x00, 0x00, 0x00];
        }

        protected override byte[] Build()
        {
            var changedRuns = new Dictionary<StoryRun, string>();
            for (int i = 0; i < Entries.Count; i++)
                if (Entries[i].ContentChanged)
                    changedRuns[_entryRuns[i].run] = GetText(Entries[i]);

            var output = new MemoryStream();
            output.Write(Original, 0, _headerSize);
            byte[] header = output.ToArray();

            var body = new MemoryStream();
            for (int s = 0; s < _scripts.Count; s++)
            {
                StoryScript script = _scripts[s];
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12 + s * 8), _headerSize + (int)body.Length);

                if (!script.Runs.Any(changedRuns.ContainsKey))
                {
                    body.Write(script.Original);
                    continue;
                }

                var scriptOut = new MemoryStream();
                int t = 0;
                foreach (StoryRun run in script.Runs)
                {
                    for (; t < run.Start; t++)
                        scriptOut.Write(script.Tokens[t].Raw);

                    if (changedRuns.TryGetValue(run, out string text))
                    {
                        byte[] encoded = Story.FromText(text, _defaultBreak);
                        if (scriptOut.Position % 4 != 0)
                            throw new InvalidOperationException($"Script {script.Id} is not 4 byte aligned.");
                        scriptOut.Write(encoded);
                    }
                    else
                    {
                        for (int k = run.Start; k < run.End; k++)
                            scriptOut.Write(script.Tokens[k].Raw);
                    }

                    t = run.End;
                }

                for (; t < script.Tokens.Count; t++)
                    scriptOut.Write(script.Tokens[t].Raw);

                scriptOut.Position = 0;
                scriptOut.CopyTo(body);
            }

            var result = new MemoryStream();
            result.Write(header);
            body.Position = 0;
            body.CopyTo(result);
            return result.ToArray();
        }
    }
}
