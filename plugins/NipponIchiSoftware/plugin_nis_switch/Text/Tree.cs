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
using plugin_nis_switch.Common;

namespace plugin_nis_switch.Text
{
    /// <summary>
    /// "TRE2" flow chart (00_tree.dat): magic, u32 count, u64 header size, u32, then u32 node offsets.
    /// Each node has a u32 id at 0x24 and fixed size Shift-JIS string slots
    /// (Shin Hayarigami: 0x2C, 0x4C, 0x8C, 0xCC; Shin Hayarigami 2: 0x2C, 0x6C, 0xAC, 0xEC, 0x12C).
    /// Strings are edited in place and must fit their slot. Slots can hold leftover bytes after the terminator.
    /// </summary>
    public class TreePlugin : IIdentifyFiles
    {
        public static readonly Guid Id = Guid.Parse("4f3c2a8e-6b1d-4e2f-9a77-1f0e5d6c8b13");

        public Guid PluginId => Id;
        public PluginType PluginType => PluginType.Text;
        public string[] FileExtensions => ["*.dat"];

        public PluginMetadata Metadata { get; } = new()
        {
            Name = "TRE2",
            Author = ["Inochi", "MasaGratoR"],
            Developer = "Nippon Ichi Software",
            Publisher = "Nippon Ichi Software",
            Platform = ["Switch"],
            ShortDescription = "Story flow chart (00_tree.dat) from Shin Hayarigami 1 and 2."
        };

        public async Task<bool> IdentifyAsync(IFileSystem fileSystem, UPath filePath, IdentifyContext identifyContext)
        {
            using Stream stream = await fileSystem.OpenFileAsync(filePath);
            var magic = new byte[4];
            return stream.Read(magic) == 4 && magic.AsSpan().SequenceEqual("TRE2"u8);
        }

        public IFilePluginState CreatePluginState(IPluginFileManager pluginFileManager) => new TreeState();
    }

    class TreeState : NisTextState
    {
        private static readonly int[] SlotsV1 = [0x2C, 0x4C, 0x8C, 0xCC];
        private static readonly int[] SlotsV2 = [0x2C, 0x6C, 0xAC, 0xEC, 0x12C];

        private readonly List<(int offset, int size)> _slots = [];

        public override ITextEntryPager Pager { get; } = new PrefixPager();

        protected override void Parse(byte[] data, UPath filePath)
        {
            _slots.Clear();
            int count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
            var offsets = new int[count];
            for (int i = 0; i < count; i++)
                offsets[i] = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x14 + i * 4));

            int[] sorted = offsets.Distinct().OrderBy(o => o).ToArray();
            int NodeEnd(int offset)
            {
                int next = Array.FindIndex(sorted, o => o > offset);
                return next < 0 ? data.Length : sorted[next];
            }

            int minNodeSize = sorted.Length > 1 ? sorted.Zip(sorted.Skip(1), (a, b) => b - a).Min() : data.Length - sorted[0];
            // Shin Hayarigami 1 nodes are 0x180/0x190 bytes, Shin Hayarigami 2 and 3 use 0x1A0.
            int[] slots = minNodeSize >= 0x1A0 ? SlotsV2 : SlotsV1;

            for (int i = 0; i < count; i++)
            {
                int node = offsets[i];
                int end = NodeEnd(node);
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(node + 0x24));

                for (int s = 0; s < slots.Length; s++)
                {
                    int slot = node + slots[s];
                    int slotEnd = s + 1 < slots.Length ? node + slots[s + 1] : Math.Min(end, slot + 0x40);
                    if (slot >= end || slotEnd > data.Length)
                        break;

                    int length = 0;
                    while (slot + length < slotEnd && data[slot + length] != 0)
                        length++;

                    Entries.Add(new TextEntry
                    {
                        Name = $"{i:0000} (id {id})/{s}",
                        Encoding = SjisText.Encoding,
                        TextData = data.AsSpan(slot, length).ToArray()
                    });
                    _slots.Add((slot, slotEnd - slot));
                }
            }
        }

        protected override byte[] Build()
        {
            byte[] result = (byte[])Original.Clone();
            for (int i = 0; i < Entries.Count; i++)
            {
                if (!Entries[i].ContentChanged)
                    continue;

                (int offset, int size) = _slots[i];
                byte[] text = SjisText.Encoding.GetBytes(SjisText.Encoding.GetString(Entries[i].TextData));
                if (text.Length >= size)
                    throw new InvalidOperationException($"Text of {Entries[i].Name} is {text.Length} bytes, the slot only holds {size - 1}.");

                Array.Clear(result, offset, size);
                text.CopyTo(result, offset);
            }

            return result;
        }
    }
}
