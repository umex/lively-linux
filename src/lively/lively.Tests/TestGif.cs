namespace lively.Tests;

/// <summary>
/// Writes small GIF89a files for tests: a 4-colour global palette (<see cref="Red"/>, <see cref="Green"/>,
/// <see cref="Blue"/>, <see cref="White"/>), and frames with their own rectangle, delay, disposal and transparency.
/// </summary>
public static class TestGif
{
    public const byte Red = 0, Green = 1, Blue = 2, White = 3;

    public static readonly byte[][] Palette = [[255, 0, 0], [0, 255, 0], [0, 0, 255], [255, 255, 255]];

    /// <summary>GIF disposal methods (graphic control extension).</summary>
    public enum Disposal : byte
    {
        Keep = 1,
        RestoreBackground = 2,
        RestorePrevious = 3,
    }

    /// <param name="Pixels">Palette indices, row by row, <paramref name="Width"/> × <paramref name="Height"/>.</param>
    /// <param name="DelayCentiseconds">The stored delay, in hundredths of a second.</param>
    public sealed record Frame(int Left, int Top, int Width, int Height, byte[] Pixels, int DelayCentiseconds = 10,
        Disposal Disposal = Disposal.Keep, byte? Transparent = null);

    /// <summary>A frame of one colour covering the given rectangle.</summary>
    public static Frame Fill(int left, int top, int width, int height, byte colour, int delayCentiseconds = 10, Disposal disposal = Disposal.Keep) =>
        new(left, top, width, height, Enumerable.Repeat(colour, width * height).ToArray(), delayCentiseconds, disposal);

    /// <param name="loopCount">The NETSCAPE2.0 loop count (0 loops for ever); no extension when null (plays once).</param>
    public static byte[] Create(int width, int height, IEnumerable<Frame> frames, int? loopCount = 0)
    {
        var gif = new List<byte>();
        gif.AddRange("GIF89a"u8.ToArray());
        AddUInt16(gif, width);
        AddUInt16(gif, height);
        // Global colour table of 2^(1+1) = 4 entries, 2 bits of colour resolution.
        gif.AddRange([0x91, 0, 0]);
        foreach (var colour in Palette)
        {
            gif.AddRange(colour);
        }
        if (loopCount is { } loops)
        {
            gif.AddRange([0x21, 0xFF, 0x0B]);
            gif.AddRange("NETSCAPE2.0"u8.ToArray());
            gif.AddRange([0x03, 0x01]);
            AddUInt16(gif, loops);
            gif.Add(0);
        }
        foreach (var frame in frames)
        {
            gif.AddRange([0x21, 0xF9, 0x04, (byte)(((byte)frame.Disposal << 2) | (frame.Transparent.HasValue ? 1 : 0))]);
            AddUInt16(gif, frame.DelayCentiseconds);
            gif.AddRange([frame.Transparent ?? 0, 0]);
            gif.Add(0x2C);
            AddUInt16(gif, frame.Left);
            AddUInt16(gif, frame.Top);
            AddUInt16(gif, frame.Width);
            AddUInt16(gif, frame.Height);
            gif.Add(0);
            AddImageData(gif, frame.Pixels);
        }
        gif.Add(0x3B);
        return gif.ToArray();
    }

    private static void AddUInt16(List<byte> gif, int value)
    {
        gif.Add((byte)(value & 0xFF));
        gif.Add((byte)(value >> 8));
    }

    /// <summary>
    /// LZW data that never grows past 3-bit codes: a clear code before every two pixels keeps the code table
    /// below 8 entries, so each pixel is written as its own code.
    /// </summary>
    private static void AddImageData(List<byte> gif, byte[] pixels)
    {
        const int minimumCodeSize = 2, clear = 4, end = 5, codeSize = 3;
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        void Write(int code)
        {
            buffer |= code << bits;
            bits += codeSize;
            while (bits >= 8)
            {
                bytes.Add((byte)(buffer & 0xFF));
                buffer >>= 8;
                bits -= 8;
            }
        }
        for (var i = 0; i < pixels.Length; i++)
        {
            if (i % 2 == 0)
            {
                Write(clear);
            }
            Write(pixels[i]);
        }
        Write(end);
        if (bits > 0)
        {
            bytes.Add((byte)(buffer & 0xFF));
        }

        gif.Add(minimumCodeSize);
        for (var offset = 0; offset < bytes.Count; offset += 255)
        {
            var length = Math.Min(255, bytes.Count - offset);
            gif.Add((byte)length);
            gif.AddRange(bytes.GetRange(offset, length));
        }
        gif.Add(0);
    }
}
