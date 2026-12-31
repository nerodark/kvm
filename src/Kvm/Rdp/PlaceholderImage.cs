using Kvm.Video;

namespace Kvm.Rdp;

/// <summary>Draws the picture shown to RDP clients when there is no video, with the reason in plain text.</summary>
public static class PlaceholderImage
{
    // 5x7 glyphs, one byte per row (bit 4 = leftmost column).
    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        ['A'] = [14, 17, 17, 31, 17, 17, 17], ['B'] = [30, 17, 17, 30, 17, 17, 30], ['C'] = [14, 17, 16, 16, 16, 17, 14],
        ['D'] = [30, 17, 17, 17, 17, 17, 30], ['E'] = [31, 16, 16, 30, 16, 16, 31], ['F'] = [31, 16, 16, 30, 16, 16, 16],
        ['G'] = [14, 17, 16, 23, 17, 17, 15], ['H'] = [17, 17, 17, 31, 17, 17, 17], ['I'] = [14, 4, 4, 4, 4, 4, 14],
        ['J'] = [7, 2, 2, 2, 2, 18, 12], ['K'] = [17, 18, 20, 24, 20, 18, 17], ['L'] = [16, 16, 16, 16, 16, 16, 31],
        ['M'] = [17, 27, 21, 21, 17, 17, 17], ['N'] = [17, 25, 21, 19, 17, 17, 17], ['O'] = [14, 17, 17, 17, 17, 17, 14],
        ['P'] = [30, 17, 17, 30, 16, 16, 16], ['Q'] = [14, 17, 17, 17, 21, 18, 13], ['R'] = [30, 17, 17, 30, 20, 18, 17],
        ['S'] = [15, 16, 16, 14, 1, 1, 30], ['T'] = [31, 4, 4, 4, 4, 4, 4], ['U'] = [17, 17, 17, 17, 17, 17, 14],
        ['V'] = [17, 17, 17, 17, 17, 10, 4], ['W'] = [17, 17, 17, 21, 21, 27, 17], ['X'] = [17, 17, 10, 4, 10, 17, 17],
        ['Y'] = [17, 17, 10, 4, 4, 4, 4], ['Z'] = [31, 1, 2, 4, 8, 16, 31], ['0'] = [14, 17, 19, 21, 25, 17, 14],
    };

    private const byte Background = 0x20;
    private const byte Foreground = 0xD0;

    public static YuvFrame Create(int width, int height, string text)
    {
        var frame = YuvFrame.Rent(width, height, 1, 1);
        frame.Y.AsSpan().Fill(Background);
        frame.Cb.AsSpan().Fill(128);
        frame.Cr.AsSpan().Fill(128);

        var scale = Math.Clamp(width / (text.Length * 6 + 6), 1, 5);
        var left = Math.Max(0, (width - text.Length * 6 * scale) / 2);
        var top = Math.Max(0, (height - 7 * scale) / 2);
        for (var index = 0; index < text.Length; index++)
        {
            if (!Glyphs.TryGetValue(text[index], out var glyph))
            {
                continue;
            }

            for (var y = 0; y < 7 * scale; y++)
            {
                for (var x = 0; x < 5 * scale; x++)
                {
                    var column = left + index * 6 * scale + x;
                    if ((glyph[y / scale] & (16 >> (x / scale))) != 0 && column < width && top + y < height)
                    {
                        frame.Y[(top + y) * frame.Stride + column] = Foreground;
                    }
                }
            }
        }

        frame.ReplicateEdges();
        return frame;
    }
}
