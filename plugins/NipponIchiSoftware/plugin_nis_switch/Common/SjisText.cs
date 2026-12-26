using System.Text;

namespace plugin_nis_switch.Common
{
    /// <summary>
    /// Shift-JIS (code page 932) helpers. Story text is stored with every byte inverted (b ^ 0xFF).
    /// </summary>
    static class SjisText
    {
        public static Encoding Encoding { get; }

        static SjisText()
        {
            System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Encoding = System.Text.Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        }

        public static byte[] Invert(ReadOnlySpan<byte> data)
        {
            var result = new byte[data.Length];
            for (int i = 0; i < data.Length; i++)
                result[i] = (byte)~data[i];
            return result;
        }

        public static string DecodeInverted(ReadOnlySpan<byte> data) => Encoding.GetString(Invert(data));

        public static byte[] EncodeInverted(string text) => Invert(Encoding.GetBytes(text));

        /// <summary>True if the bytes decode to text and encode back to the exact same bytes.</summary>
        public static bool RoundTrips(ReadOnlySpan<byte> raw)
        {
            try
            {
                string text = Encoding.GetString(raw);
                return Encoding.GetBytes(text).AsSpan().SequenceEqual(raw);
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }
    }
}
