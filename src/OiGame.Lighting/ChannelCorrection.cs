using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OiGame.Hardware.Lighting;

namespace OiGame.Lighting;

// Prepared once per physical channel. RGB pixels are tightly packed, three bytes each.
internal readonly struct ChannelCorrection
{
    private readonly RgbGain gain;
    private readonly string order;
    private readonly bool scale, vectorizable;
    private readonly Vector128<byte> indices;

    public ChannelCorrection(RgbGain gain, string order)
    {
        this.gain = gain;
        this.order = order;
        scale = gain != RgbGain.Identity;
        if (!scale && order == "RGB") return;
        // Direct backend callers can bypass validation. Keep scalar clamping in that case.
        vectorizable = Ssse3.IsSupported && gain is { R: >= 0 and <= 1, G: >= 0 and <= 1, B: >= 0 and <= 1 };
        if (!vectorizable) return;
        var (r, g, b) = new Rgb(0, 1, 2).Correct(1, 1, 1, order);
        indices = Vector128.Create(r,g,b, r,g,b, r,g,b, r,g,b, r,g,b, (byte)0)
                + Vector128.Create((byte)0,0,0, 3,3,3, 6,6,6, 9,9,9, 12,12,12, 15);
    }

    public void Apply(Span<Rgb> pixels)
    {
        if (!scale && order == "RGB") return;
        if (vectorizable && pixels.Length >= 6)
        {
            var bytes = MemoryMarshal.AsBytes(pixels);
            // Process five triples, leaving lane 15 unchanged. Read the next overlapping
            // block before writing this one, and only when all 16 bytes fit in this channel.
            var block = Vector128.Create<byte>(bytes);
            while (bytes.Length >= 15 + 16)
            {
                var next = Vector128.Create<byte>(bytes[15..]);
                Correct(block).CopyTo(bytes);
                block = next;
                bytes = bytes[15..];
            }
            Correct(block).CopyTo(bytes);
            pixels = MemoryMarshal.Cast<byte, Rgb>(bytes[15..]);
        }
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = pixels[i].Correct(gain.R, gain.G, gain.B, order);
    }

    private Vector128<byte> Correct(Vector128<byte> input)
    {
        if (scale)
        {
            var (r, g, b) = gain;
            var (lo, hi) = Vector128.Widen(input);
            var first = Multiply(Vector128.WidenLower(lo), Vector128.Create(r, g, b, r));
            var second = Multiply(Vector128.WidenUpper(lo), Vector128.Create(g, b, r, g));
            var third = Multiply(Vector128.WidenLower(hi), Vector128.Create(b, r, g, b));
            var last = Multiply(Vector128.WidenUpper(hi), Vector128.Create(r, g, b, 1f));
            input = Vector128.NarrowWithSaturation(Vector128.NarrowWithSaturation(first, second),
                Vector128.NarrowWithSaturation(third, last));
        }
        return Vector128.ShuffleNative(input, indices);
    }

    // Products are in [0, 255]. Truncate just as Rgb.Correct does, without rounding to nearest.
    private static Vector128<uint> Multiply(Vector128<uint> values, Vector128<float> factors) =>
        Vector128.ConvertToInt32Native(Vector128.ConvertToSingle(values.AsInt32()) * factors).AsUInt32();
}
