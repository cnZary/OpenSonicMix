using System.Buffers.Binary;
using SonicCube.Tray.Native;

namespace SonicCube.Tray;

/// <summary>Draws the knob for the tray icon: a ring that fills up around a dial with a pointer.</summary>
internal static class KnobIcon
{
    private const double StartAngle = 135, DegreesPerStep = 27; // clockwise from the right; 0 is at the bottom left

    private static readonly (double R, double G, double B)
        LitTop = (0x9B, 0xE0, 0xFF), LitBottom = (0x1E, 0x9B, 0xEB), Track = (0x59, 0x62, 0x6E),
        DialTop = (0x5E, 0x67, 0x73), DialBottom = (0x3A, 0x41, 0x4A),
        Pointer = (0xFF, 0xFF, 0xFF), GreyPointer = (0x90, 0x97, 0xA0), Cross = (0xF2, 0x52, 0x52);

    /// <summary>The pixels as 0xAARRGGBB, row by row from the top.</summary>
    public static uint[] Render(KnobPicture knob, int size)
    {
        double center = size / 2.0, ring = size / 8.0, ringRadius = center - ring / 2;
        double dial = ringRadius - ring / 2 - Math.Max(1, size / 22.0), line = Math.Max(2, size / 12.0);
        double sweep = knob.Step * DegreesPerStep;
        var (pointerX, pointerY) = OnCircle(sweep, 1);
        double cross = dial * 0.5;
        bool lit = knob is { IsLit: true, IsMuted: false, Step: > 0 };

        var pixels = new uint[size * size];
        for (int row = 0; row < size; row++)
            for (int column = 0; column < size; column++)
            {
                double x = column + 0.5 - center, y = row + 0.5 - center, height = (row + 0.5) / size;
                var pixel = new Pixel();
                pixel.Paint(Track, ring / 2 - ToArc(x, y, 10 * DegreesPerStep, ringRadius));
                if (lit) pixel.Paint(Mix(LitTop, LitBottom, height), ring / 2 - ToArc(x, y, sweep, ringRadius));
                pixel.Paint(Mix(DialTop, DialBottom, height), dial - Math.Sqrt(x * x + y * y));
                if (knob.IsMuted)
                    pixel.Paint(Cross, line / 2 - Math.Min(ToLine(x, y, -cross, -cross, cross, cross), ToLine(x, y, -cross, cross, cross, -cross)));
                else
                    pixel.Paint(knob.IsLit ? Pointer : GreyPointer,
                        line / 2 - ToLine(x, y, pointerX * dial * 0.1, pointerY * dial * 0.1, pointerX * dial * 0.78, pointerY * dial * 0.78));
                pixels[row * size + column] = pixel.Value;
            }
        return pixels;
    }

    /// <summary>Makes an icon of it. The caller has to destroy it. Zero if Windows refuses.</summary>
    public static unsafe IntPtr Create(KnobPicture knob, int size)
    {
        // The same layout as in an .ico file: a header, the rows from the bottom up, and a mask with one bit per
        // pixel. The mask stays empty, because the transparency is part of the pixels.
        const int header = 40;
        int maskRow = (size + 31) / 32 * 4;
        var data = new byte[header + size * size * 4 + size * maskRow];
        BinaryPrimitives.WriteInt32LittleEndian(data, header);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), size);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), size * 2); // together with the mask
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(14), 32);
        var pixels = Render(knob, size);
        for (int i = 0; i < pixels.Length; i++)
        {
            int row = size - 1 - i / size;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(header + (row * size + i % size) * 4), pixels[i]);
        }
        fixed (byte* bits = data)
            return Win32.CreateIconFromResourceEx(bits, (uint)data.Length, true, 0x00030000, size, size, 0);
    }

    /// <summary>A pixel to which layers are added from the bottom to the top.</summary>
    private struct Pixel
    {
        private double _r, _g, _b, _alpha; // The colours are already multiplied by the opacity.

        /// <param name="inside">How far the pixel is inside the shape. The edge itself runs through the middle of a pixel.</param>
        public void Paint((double R, double G, double B) colour, double inside)
        {
            double cover = Math.Clamp(inside + 0.5, 0, 1), rest = 1 - cover;
            _r = _r * rest + colour.R * cover;
            _g = _g * rest + colour.G * cover;
            _b = _b * rest + colour.B * cover;
            _alpha = _alpha * rest + cover;
        }

        public readonly uint Value => _alpha < 1 / 512.0 ? 0
            : Byte(_alpha * 255) << 24 | Byte(_r / _alpha) << 16 | Byte(_g / _alpha) << 8 | Byte(_b / _alpha);

        private static uint Byte(double value) => (uint)Math.Clamp(Math.Round(value), 0, 255);
    }

    private static (double, double, double) Mix((double R, double G, double B) a, (double R, double G, double B) b, double t) =>
        (a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);

    private static (double X, double Y) OnCircle(double sweep, double radius)
    {
        var (sin, cos) = Math.SinCos((StartAngle + sweep) * Math.PI / 180);
        return (radius * cos, radius * sin);
    }

    /// <summary>The distance to an arc that begins at the start angle.</summary>
    private static double ToArc(double x, double y, double sweep, double radius)
    {
        double angle = (Math.Atan2(y, x) * 180 / Math.PI - StartAngle + 720) % 360;
        if (angle <= sweep) return Math.Abs(Math.Sqrt(x * x + y * y) - radius);
        var (startX, startY) = OnCircle(0, radius);
        var (endX, endY) = OnCircle(sweep, radius);
        return Math.Min(ToLine(x, y, startX, startY, startX, startY), ToLine(x, y, endX, endY, endX, endY));
    }

    private static double ToLine(double x, double y, double x0, double y0, double x1, double y1)
    {
        double dx = x1 - x0, dy = y1 - y0, length = dx * dx + dy * dy;
        double t = length == 0 ? 0 : Math.Clamp(((x - x0) * dx + (y - y0) * dy) / length, 0, 1);
        double restX = x - x0 - t * dx, restY = y - y0 - t * dy;
        return Math.Sqrt(restX * restX + restY * restY);
    }
}
