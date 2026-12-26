using System.Buffers.Binary;
using System.Text;
using Konnect.Contract.DataClasses.FileSystem;
using Konnect.Contract.DataClasses.Plugin;
using Konnect.Contract.DataClasses.Plugin.File;
using Konnect.Contract.Enums.Plugin.File;
using Konnect.Contract.FileSystem;
using Konnect.Contract.Management.Files;
using Konnect.Contract.Plugin.File;

namespace plugin_nis_switch.Text
{
    /// <summary>
    /// String helpers for the length prefixed UTF-8 strings (u32 length incl. NUL, bytes, NUL).
    /// </summary>
    static class LpString
    {
        public static bool TryRead(byte[] d, ref int pos, out string value)
        {
            value = null;
            if (pos + 4 > d.Length)
                return false;

            int length = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(pos));
            if (length == 0)
            {
                pos += 4;
                value = string.Empty;
                return true;
            }

            if (length < 0 || pos + 4 + length > d.Length || d[pos + 4 + length - 1] != 0)
                return false;

            try
            {
                value = new UTF8Encoding(false, true).GetString(d, pos + 4, length - 1);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            pos += 4 + length;
            return true;
        }

        public static string Read(byte[] d, ref int pos)
        {
            if (!TryRead(d, ref pos, out string value))
                throw new InvalidOperationException($"Invalid string at 0x{pos:X}.");
            return value;
        }

        public static void Write(Stream output, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            WriteU32(output, (uint)bytes.Length + 1);
            output.Write(bytes);
            output.WriteByte(0);
        }

        public static void WriteU32(Stream output, uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            output.Write(buffer);
        }
    }

    class MsgRecord
    {
        public uint G, U1, U2, U3, G2, Flag;
        public string FileName, JpDir, EnDir, Text;
        public uint? A, B;
    }

    /// <summary>
    /// msg.dat message/subtitle table: u32 count, u32, u32; then records of
    /// u32 x4, str voice file, str jp dir, str en dir, u32, u32 flag, str text, u32 id, u32 voice id (absent on the last record).
    /// </summary>
    static class MsgDat
    {
        public static List<MsgRecord> Parse(byte[] d, bool headerOnly = false)
        {
            if (d.Length < 16)
                throw new InvalidOperationException("File too small.");

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(d);
            if (count is 0 or >= 1000000)
                throw new InvalidOperationException("Not a msg table.");

            var records = new List<MsgRecord>();
            int pos = 12;
            while (pos < d.Length && records.Count < count)
            {
                var r = new MsgRecord
                {
                    G = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos)),
                    U1 = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 4)),
                    U2 = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 8)),
                    U3 = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 12))
                };
                pos += 16;

                r.FileName = LpString.Read(d, ref pos);
                r.JpDir = LpString.Read(d, ref pos);
                r.EnDir = LpString.Read(d, ref pos);
                if (!r.FileName.EndsWith(".nlsd") || !r.JpDir.Contains('/'))
                    throw new InvalidOperationException($"Not a msg table (record {records.Count}).");

                r.G2 = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos));
                r.Flag = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 4));
                pos += 8;

                r.Text = LpString.Read(d, ref pos);
                if (pos + 8 <= d.Length)
                {
                    r.A = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos));
                    r.B = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(pos + 4));
                    pos += 8;
                }

                records.Add(r);
                if (headerOnly)
                    return records;
            }

            if (pos != d.Length)
                throw new InvalidOperationException($"msg table has {d.Length - pos} trailing bytes.");

            return records;
        }

        public static byte[] Build(byte[] original, IList<MsgRecord> records)
        {
            var output = new MemoryStream();
            output.Write(original, 0, 12);

            foreach (MsgRecord r in records)
            {
                LpString.WriteU32(output, r.G);
                LpString.WriteU32(output, r.U1);
                LpString.WriteU32(output, r.U2);
                LpString.WriteU32(output, r.U3);
                LpString.Write(output, r.FileName);
                LpString.Write(output, r.JpDir);
                LpString.Write(output, r.EnDir);
                LpString.WriteU32(output, r.G2);
                LpString.WriteU32(output, r.Flag);
                LpString.Write(output, r.Text);
                if (r.A.HasValue)
                {
                    LpString.WriteU32(output, r.A.Value);
                    LpString.WriteU32(output, r.B.Value);
                }
            }

            return output.ToArray();
        }
    }

    public class MsgDatPlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b10");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "NIS msg.dat",
            Author = ["Inochi"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "NIS voiced message / subtitle table (msg.dat)."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            if (stream.Length < 16)
                return false;

            var head = new byte[Math.Min(stream.Length, 0x1000)];
            stream.ReadExactly(head);

            try
            {
                return MsgDat.Parse(head, headerOnly: true).Count == 1;
            }
            catch
            {
                return false;
            }
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new MsgDatState();
    }

    class MsgDatState : NisTextState
    {
        private List<MsgRecord> _records;

        protected override void Parse(byte[] data, UPath filePath)
        {
            _records = MsgDat.Parse(data);
            Entries = _records.Select((r, i) => CreateEntry($"{i:00000} {r.FileName}", r.Text)).ToList();
        }

        protected override byte[] Build()
        {
            for (int i = 0; i < _records.Count; i++)
                _records[i].Text = GetText(Entries[i]);

            return MsgDat.Build(Original, _records);
        }
    }
}
