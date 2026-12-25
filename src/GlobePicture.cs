using System;
using System.Threading.Tasks;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>Something that can be drawn on a globe. Gives a colour (red in the lowest byte), or 0 where there is nothing.</summary>
public interface ILand
{
    int At(float longitude, float latitude);
}

/// <summary>
/// Draws a globe into a list of pixels. Not on the graphics card, so it needs no shaders and works in the main
/// menu too. When Unwrap goes from 0 to 1 the round picture slowly turns into a flat map with the same middle and scale.
/// Longitude and latitude are in radians, latitude is positive in the north.
/// </summary>
public class GlobePicture
{
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int[] Pixels { get; private set; } = Array.Empty<int>();

    /// <summary>What the viewer looks straight at.</summary>
    public double Longitude, Latitude;
    /// <summary>Size of the globe in pixels, from the middle to the edge.</summary>
    public double Radius = 100;
    public float Unwrap;
    /// <summary>How many times the flat map is taller than on a true globe. Only matters for old, square worlds.</summary>
    public double FlatTallness = 1;
    /// <summary>Draw lines, and colour places where nothing is known yet.</summary>
    public bool Paper;

    public void Resize(int width, int height)
    {
        if (Width == width && Height == height) return;
        Width = width;
        Height = height;
    }

    /// <summary>Looks at the same as another one.</summary>
    public void LookLike(GlobePicture other)
    {
        Resize(other.Width, other.Height);
        (Longitude, Latitude, Radius, Unwrap, FlatTallness, Paper) = (other.Longitude, other.Latitude, other.Radius, other.Unwrap, other.FlatTallness, other.Paper);
    }

    // ---- From the picture to the globe and back ----

    /// <summary>Which place is drawn at this spot. False when it is next to the globe.</summary>
    public bool PlaceAt(double pixelX, double pixelY, out double longitude, out double latitude)
    {
        double dx = (pixelX - Width / 2.0) / Radius, dy = (pixelY - Height / 2.0) / Radius;
        double square = dx * dx + dy * dy;
        longitude = latitude = 0;
        if (square >= 1 && Unwrap <= 0) return false;
        double flatLongitude = Longitude + dx, flatLatitude = Latitude - dy / FlatTallness;
        if (square < 1 && Unwrap < 1)
        {
            double depth = Math.Sqrt(1 - square), sin = Math.Sin(Latitude), cos = Math.Cos(Latitude);
            longitude = Longitude + Math.Atan2(dx, depth * cos + dy * sin);
            latitude = Math.Asin(GameMath.Clamp(depth * sin - dy * cos, -1, 1));
            longitude += (flatLongitude - longitude) * Unwrap;
            latitude += (flatLatitude - latitude) * Unwrap;
        }
        else (longitude, latitude) = (flatLongitude, flatLatitude);
        return Math.Abs(latitude) <= Math.PI / 2;
    }

    /// <summary>Where a place is drawn. False when it is on the far side; the spot is then well outside, in the right direction.</summary>
    public bool SpotOf(double longitude, double latitude, out double pixelX, out double pixelY)
    {
        double off = Math.IEEERemainder(longitude - Longitude, 2 * Math.PI);
        double sin = Math.Sin(Latitude), cos = Math.Cos(Latitude), placeCos = Math.Cos(latitude);
        double x = placeCos * Math.Sin(off), y = Math.Sin(latitude) * cos - placeCos * Math.Cos(off) * sin;
        double depth = Math.Sin(latitude) * sin + placeCos * Math.Cos(off) * cos;
        bool visible = depth > 0 || Unwrap >= 1;
        double dx = x, dy = -y;
        if (Unwrap >= 1) (dx, dy) = (off, (Latitude - latitude) * FlatTallness);
        else if (visible && Unwrap > 0)
        {
            // There is no direct way back while it is unwrapping, so get closer step by step
            dx += (off - dx) * Unwrap;
            dy += ((Latitude - latitude) * FlatTallness - dy) * Unwrap;
            for (int i = 0; i < 6; i++)
            {
                if (!PlaceAt(Width / 2.0 + dx * Radius, Height / 2.0 + dy * Radius, out double nowLongitude, out double nowLatitude)) break;
                dx += Math.IEEERemainder(longitude - nowLongitude, 2 * Math.PI) * Math.Max(0.2, placeCos);
                dy -= latitude - nowLatitude;
            }
        }
        if (!visible)
        {
            double length = Math.Max(1e-6, Math.Sqrt(dx * dx + dy * dy));
            double far = 20.0 * (Width + Height) / Radius;
            dx *= far / length;
            dy *= far / length;
        }
        pixelX = Width / 2.0 + dx * Radius;
        pixelY = Height / 2.0 + dy * Radius;
        return visible;
    }

    // ---- Drawing ----

    /// <param name="threads">How many threads may help. -1 for all.</param>
    public void Draw<T>(T land, int threads = -1) where T : ILand
    {
        if (Pixels.Length != Width * Height) Pixels = new int[Width * Height];
        (sin, cos) = ((float)Math.Sin(Latitude), (float)Math.Cos(Latitude));
        // Unwrapping over a pole can't be done by bending, there it fades from one to the other
        bool fade = Unwrap > 0 && Unwrap < 1 && Math.Abs(Latitude) > 0.9;
        Parallel.For(0, Height, new ParallelOptions { MaxDegreeOfParallelism = threads }, y =>
        {
            for (int x = 0; x < Width; x++)
            {
                Pixels[y * Width + x] = fade
                    ? Mix(Pixel(land, x, y, 0), Pixel(land, x, y, 1), Unwrap)
                    : Pixel(land, x, y, Unwrap);
            }
        });
    }

    /// <summary>Of the latitude in the middle, while drawing.</summary>
    float sin, cos;

    int Pixel<T>(T land, int px, int py, float unwrap) where T : ILand
    {
        float radius = (float)Radius;
        float dx = (px + 0.5f - Width / 2f) / radius, dy = (py + 0.5f - Height / 2f) / radius;
        float square = dx * dx + dy * dy;
        float edge = (1 - MathF.Sqrt(square)) * radius;

        int round = 0;
        if (edge > -1 && unwrap < 1)
        {
            float depth = MathF.Sqrt(Math.Max(0, 1 - square));
            float longitude = (float)Longitude + MathF.Atan2(dx, depth * cos + dy * sin);
            float latitude = MathF.Asin(Math.Clamp(depth * sin - dy * cos, -1, 1));
            if (unwrap > 0)
            {
                longitude += ((float)Longitude + dx - longitude) * unwrap;
                latitude += ((float)Latitude - dy / (float)FlatTallness - latitude) * unwrap;
            }
            round = Surface(land, longitude, latitude, depth, unwrap);
            // Light from the top left, darker towards the edge
            float shine = MathF.Sqrt(Math.Max(0, 0.86f * depth - 0.32f * dx - 0.38f * dy)), light = 0.42f + 0.62f * shine * MathF.Sqrt(shine);
            round = Light(round, light + (1 - light) * unwrap);
            // A thin shell of air
            float air = (1 - depth) * (1 - depth) * (1 - depth) * 0.55f * (1 - unwrap);
            round = Mix(round, unchecked((int)0xffffd8a0), air);
            if (edge < 0.5f) round = Fade(round, Math.Clamp(edge + 0.5f, 0, 1));
        }
        int back = 0;
        if (edge < 0.5f)
        {
            float glow = -edge / radius;
            if (glow < 0.09f) back = Fade(unchecked((int)0xffffb070), 0.5f * MathF.Pow(1 - Math.Max(0, glow) / 0.09f, 3));
            back = Fade(back, 1 - unwrap);
            if (unwrap > 0)
            {
                int flat = Surface(land, (float)Longitude + dx, (float)Latitude - dy / (float)FlatTallness, 1, unwrap);
                back = Mix(back, flat, unwrap);
            }
        }
        return edge >= 0.5f ? round : Over(round, back);
    }

    int Surface<T>(T land, float longitude, float latitude, float depth, float unwrap) where T : ILand
    {
        const float half = MathF.PI / 2;
        if (MathF.Abs(latitude) > half) return 0;
        int color = land.At(longitude, latitude);
        if (!Paper) return color;
        bool known = color != 0;
        if (!known)
        {
            // Grey blue, so that explored land stands out, with a hint of ice at the poles and of warmth at the equator
            float cold = MathF.Abs(latitude) / half;
            color = cold > 0.5f
                ? Mix(Rgb(0x52, 0x63, 0x6e), Rgb(0xa4, 0xb2, 0xb8), Math.Clamp((cold - 0.5f) * 2.4f, 0, 1))
                : Mix(Rgb(0x66, 0x64, 0x5e), Rgb(0x52, 0x63, 0x6e), cold * 2);
        }
        float line = 0;
        const float grid = MathF.PI / 12;
        float pixel = 1 / ((float)Radius * Math.Max(0.15f, depth));
        float toParallel = MathF.Abs(latitude - MathF.Round(latitude / grid) * grid);
        float around = MathF.Cos(latitude);
        float toMeridian = MathF.Abs(longitude - MathF.Round(longitude / grid) * grid) * around;
        line = Math.Max(line, 1 - toParallel / pixel);
        if (around > 0.2f) line = Math.Max(line, 1 - toMeridian / pixel);
        if (line > 0) color = Mix(color, Rgb(0x20, 0x24, 0x28), line * (known ? 0.12f : 0.4f));
        // The equator
        float equator = 1.5f - MathF.Abs(latitude) / pixel;
        if (equator > 0) color = Mix(color, Rgb(0xc0, 0x48, 0x28), Math.Min(1, equator) * (known ? 0.35f : 0.7f));
        // The flat map leaves unknown land empty
        return known ? color : Fade(color, 1 - unwrap);
    }

    // ---- Colours: the parts are already multiplied by how solid they are ----

    public static int Rgb(int r, int g, int b) => unchecked((int)0xff000000) | b << 16 | g << 8 | r;

    public static int Mix(int a, int b, float t)
    {
        if (t <= 0) return a;
        if (t >= 1) return b;
        int part = (int)(t * 256), rest = 256 - part;
        uint ua = (uint)a, ub = (uint)b;
        uint low = ((ua & 0xff00ff) * (uint)rest + (ub & 0xff00ff) * (uint)part >> 8) & 0xff00ff;
        uint high = ((ua >> 8 & 0xff00ff) * (uint)rest + (ub >> 8 & 0xff00ff) * (uint)part) & 0xff00ff00;
        return (int)(low | high);
    }

    static int Fade(int color, float solid) => Mix(0, color, solid);

    static int Over(int top, int back) => (int)((uint)top + (uint)Mix(back, 0, (top >>> 24) / 255f));

    static int Light(int color, float light)
    {
        int Part(int shift) => Math.Min(255, (int)((color >> shift & 255) * light)) << shift;
        return color & unchecked((int)0xff000000) | Part(0) | Part(8) | Part(16);
    }
}
