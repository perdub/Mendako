using System.Globalization;

namespace Mendako.Models
{
    public readonly record struct NodeColor
    {
        public uint Value { get; }

        public NodeColor(uint value)
        {
            Value = value & 0x00FF_FFFFu;
        }

        public NodeColor(byte r, byte g, byte b)
        {
            Value = ((uint)r << 16) | ((uint)g << 8) | b;
        }

        public byte R => (byte)((Value >> 16) & 0xFF);

        public byte G => (byte)((Value >> 8) & 0xFF);

        public byte B => (byte)(Value & 0xFF);

        public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

        public static NodeColor FromHex(string hex)
        {
            if (!TryFromHex(hex, out var color))
            {
                throw new FormatException($"Invalid hex color '{hex}'. Expected #RRGGBB.");
            }

            return color;
        }

        public static bool TryFromHex(string? hex, out NodeColor color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(hex))
            {
                return false;
            }

            var span = hex.AsSpan().Trim();
            if (span.StartsWith('#'))
            {
                span = span[1..];
            }

            if (span.Length != 6 || !uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
            {
                return false;
            }

            color = new NodeColor(parsed);
            return true;
        }
    }
}
