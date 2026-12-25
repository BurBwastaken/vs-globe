using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;
using Vintagestory.API.Config;

namespace VSGlobe;

/// <summary>
/// A height map of a whole planet: a picture, twice as wide as it is high, with the equator across the middle and north at the top.
/// White is high and black is low.
/// </summary>
public class PlanetPicture
{
    /// <summary>The one that comes with the mod.</summary>
    public const string Earth = "Earth";
    public const int MostWide = 4096;
    const int WidestFile = 65536;
    static readonly string[] Kinds = { ".png", ".jpg", ".jpeg", ".webp", ".bmp" };

    public readonly int Width, Height;
    /// <summary>From 0 for the darkest to 65535 for the brightest.</summary>
    public readonly ushort[] Bright;
    /// <summary>How much of the planet is most likely meant to be sea, from 0 to 1.</summary>
    public readonly double UsualWater;

    /// <summary>Where to put pictures.</summary>
    public static string Folder => Path.Combine(GamePaths.DataPath, "ModData", "vsglobe", "planets");

    /// <summary>What there is to choose from: how to ask for each, and what to call it.</summary>
    public static List<(string Name, string Title)> All()
    {
        var all = new List<(string, string)> { (MadeLand.Name, MadeLand.Name), (Earth, Earth) };
        try
        {
            Directory.CreateDirectory(Folder);
            all.AddRange(Directory.GetFiles(Folder).Where(file => Kinds.Contains(Path.GetExtension(file).ToLowerInvariant())).Order().Select(file => (file, Path.GetFileName(file))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all;
    }

    public static string TitleOf(string name) => name == Earth ? Earth : Path.GetFileName(name);

    /// <param name="name">Earth, a whole path, or the name of a file in the folder.</param>
    public static PlanetPicture Load(string name)
    {
        if (name != Earth) return new PlanetPicture(File.ReadAllBytes(Path.IsPathRooted(name) ? name : Path.Combine(Folder, Path.GetFileName(name))), null);
        using var from = typeof(PlanetPicture).Assembly.GetManifestResourceStream("vsglobe.planets.earth.png");
        var bytes = new byte[from.Length];
        from.ReadExactly(bytes);
        return new PlanetPicture(bytes, 0.7092);
    }

    public PlanetPicture(byte[] file, double? water)
    {
        var rows = ExactRows(file, out int wide, out int high) ?? Rows(file, out wide, out high);
        if (wide < 16 || high < 8 || wide > WidestFile || high > WidestFile) throw new InvalidDataException($"The picture is {wide} by {high}. It should be about 2048 by 1024.");
        // Smaller, by taking the average, and twice as wide as high
        Width = Math.Min(wide, MostWide);
        Height = Math.Max(8, Math.Min(high, MostWide / 2));
        var sum = new double[Width * Height];
        var count = new int[Width * Height];
        int y = 0;
        foreach (ushort[] row in rows)
        {
            int to = (int)((long)y++ * Height / high) * Width;
            for (int x = 0; x < wide; x++)
            {
                int at = to + (int)((long)x * Width / wide);
                sum[at] += row[x];
                count[at]++;
            }
        }
        double least = double.MaxValue, most = 0;
        for (int i = 0; i < sum.Length; i++)
        {
            sum[i] /= Math.Max(1, count[i]);
            least = Math.Min(least, sum[i]);
            most = Math.Max(most, sum[i]);
        }
        if (most - least < 256) throw new InvalidDataException("The picture has the same brightness everywhere.");
        Bright = new ushort[sum.Length];
        for (int i = 0; i < sum.Length; i++) Bright[i] = (ushort)Math.Round((sum[i] - least) / (most - least) * 65535);
        JoinEnds();
        UsualWater = water ?? GuessWater();
    }

    PlanetPicture(int width, int height, ushort[] bright, double water) => (Width, Height, Bright, UsualWater) = (width, height, bright, water);

    /// <summary>
    /// The same with fewer pixels, for a globe of so many blocks around. With less than a few blocks for each pixel the land would only
    /// be bumpy.
    /// </summary>
    public PlanetPicture For(int around)
    {
        int width = Math.Max(16, around / 4), height = Math.Max(8, (int)((long)Height * width / Width));
        if (width >= Width) return this;
        var sum = new double[width * height];
        var count = new int[width * height];
        for (int i = 0; i < Bright.Length; i++)
        {
            int at = (int)((long)(i / Width) * height / Height) * width + (int)((long)(i % Width) * width / Width);
            sum[at] += Bright[i];
            count[at]++;
        }
        var bright = new ushort[sum.Length];
        for (int i = 0; i < bright.Length; i++) bright[i] = (ushort)Math.Round(sum[i] / count[i]);
        return new PlanetPicture(width, height, bright, UsualWater);
    }

    /// <summary>The left and the right side of the picture meet on the globe. In a drawing they often don't fit.</summary>
    void JoinEnds()
    {
        int reach = Width / 24;
        for (int row = 0; row < Height; row++)
        {
            int start = row * Width;
            double step = Bright[start] - Bright[start + Width - 1];
            // As steep as a coast in a real map is fine
            if (Math.Abs(step) < 65535 * 0.02) continue;
            for (int i = 0; i < reach; i++)
            {
                double part = (reach - i) / (double)reach;
                part = part * part * (3 - 2 * part) / 2;
                int left = start + i, right = start + Width - 1 - i;
                Bright[left] = (ushort)Math.Clamp(Bright[left] - step * part, 0, 65535);
                Bright[right] = (ushort)Math.Clamp(Bright[right] + step * part, 0, 65535);
            }
        }
    }

    /// <summary>For each brightness the part of the planet that is this dark or darker.</summary>
    double[] Shares()
    {
        var shares = new double[65536];
        double all = 0;
        for (int row = 0; row < Height; row++)
        {
            double weight = Math.Sin((row + 0.5) / Height * Math.PI);
            all += weight * Width;
            for (int x = 0; x < Width; x++) shares[Bright[row * Width + x]] += weight;
        }
        double sum = 0;
        for (int i = 0; i < shares.Length; i++) shares[i] = (sum += shares[i]) / all;
        return shares;
    }

    /// <summary>Most height maps have one flat dark colour for the sea.</summary>
    double GuessWater()
    {
        double dark = Shares()[65535 * 2 / 100];
        return dark is >= 0.08 and < 0.97 ? Math.Round(dark, 2) : 0.5;
    }

    /// <summary>The brightest value that is still sea when so much of the planet is, or -1 when there is no sea.</summary>
    public int SeaLevel(double water)
    {
        if (water <= 0) return -1;
        var shares = Shares();
        int level = 0;
        while (level < 65535 && shares[level] < water - 1e-9) level++;
        return Math.Min(level, 65534);
    }

    // ---- Reading files ----

    /// <summary>
    /// Real height maps are often grey PNG files with 65536 shades. The game's own picture library only sees 256 of them, which would
    /// make terraces. Null when it is another kind of file.
    /// </summary>
    static IEnumerable<ushort[]> ExactRows(byte[] file, out int wide, out int high)
    {
        (wide, high) = (0, 0);
        ReadOnlySpan<byte> start = stackalloc byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (file.Length < 33 || !file.AsSpan(0, 8).SequenceEqual(start)) return null;
        // 16 bits, grey, not interlaced
        if (file[24] != 16 || file[25] != 0 || file[28] != 0) return null;
        wide = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(16));
        high = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(20));
        var packed = new MemoryStream();
        for (int at = 8; at + 12 <= file.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            if (length < 0 || at + 12L + length > file.Length) throw new InvalidDataException("The picture is damaged.");
            if (Encoding.ASCII.GetString(file, at + 4, 4) == "IDAT") packed.Write(file, at + 8, length);
            at += 12 + length;
        }
        packed.Position = 0;
        if (wide <= 0 || high <= 0 || wide > WidestFile || high > WidestFile) return Array.Empty<ushort[]>();
        return Unfilter(new ZLibStream(packed, CompressionMode.Decompress), wide, high);
    }

    static IEnumerable<ushort[]> Unfilter(Stream from, int wide, int high)
    {
        const int size = 2;
        byte[] row = new byte[wide * size], above = new byte[wide * size];
        for (int y = 0; y < high; y++)
        {
            int filter = from.ReadByte();
            from.ReadExactly(row);
            for (int i = 0; i < row.Length; i++)
            {
                int a = i >= size ? row[i - size] : 0, b = above[i], c = i >= size ? above[i - size] : 0;
                int guess = filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => throw new InvalidDataException("The picture is damaged.") };
                row[i] = (byte)(row[i] + guess);
            }
            var result = new ushort[wide];
            for (int x = 0; x < wide; x++) result[x] = (ushort)(row[x * 2] << 8 | row[x * 2 + 1]);
            (row, above) = (above, row);
            yield return result;
        }
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// <summary>All other pictures. One row at a time when that works, because a big one doesn't fit into memory well.</summary>
    static IEnumerable<ushort[]> Rows(byte[] file, out int wide, out int high)
    {
        using (var look = SKCodec.Create(new SKMemoryStream(file)) ?? throw new InvalidDataException("This is not a picture the game can read."))
        {
            (wide, high) = (look.Info.Width, look.Info.Height);
        }
        return wide > WidestFile || high > WidestFile ? Array.Empty<ushort[]>() : Decode(file, wide, high);
    }

    static IEnumerable<ushort[]> Decode(byte[] file, int wide, int high)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(file));
        var info = new SKImageInfo(wide, high, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bool lines = codec.ScanlineOrder == SKCodecScanlineOrder.TopDown && codec.StartScanlineDecode(info) == SKCodecResult.Success;
        if (!lines && (long)wide * high > 1 << 28) throw new InvalidDataException("The picture is too big. Make it 4096 by 2048 or smaller.");
        var pixels = new byte[(lines ? 1 : high) * info.RowBytes];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            if (!lines && codec.GetPixels(info, pin.AddrOfPinnedObject()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) throw new InvalidDataException("The picture is damaged.");
            for (int y = 0; y < high; y++)
            {
                if (lines && codec.GetScanlines(pin.AddrOfPinnedObject(), 1, info.RowBytes) < 1) throw new InvalidDataException("The picture is damaged.");
                int start = lines ? 0 : y * info.RowBytes;
                var result = new ushort[wide];
                for (int x = 0; x < wide; x++)
                {
                    int at = start + x * 4;
                    result[x] = (ushort)(pixels[at] * 54.6 + pixels[at + 1] * 183.9 + pixels[at + 2] * 18.5);
                }
                yield return result;
            }
        }
        finally { pin.Free(); }
    }
}
