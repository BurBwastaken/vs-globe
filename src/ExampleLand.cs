using System;
using System.Threading.Tasks;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>A picture of a whole globe, with the equator from left to right.</summary>
public abstract class LandPicture : ILand
{
    /// <summary>Enough for the screen where you make a globe.</summary>
    public const int Usual = 1024;
    const int Widest = 4096;

    protected internal readonly int Width, Height;
    protected internal readonly int[] picture;

    /// <param name="width">How many pixels go around the globe. Always a power of 2.</param>
    protected LandPicture(int width)
    {
        (Width, Height) = (width, width / 2);
        picture = new int[Width * Height];
    }

    /// <summary>How sharp the picture of a globe should be: at least a pixel for every 8 blocks, as long as that isn't too much.</summary>
    public static int WidthFor(int around)
    {
        int width = Usual;
        while (width < Widest && width * 8L <= around) width *= 2;
        return width;
    }

    protected static readonly int Sea = GlobePicture.Rgb(46, 92, 128), Ice = GlobePicture.Rgb(205, 222, 232);
    /// <summary>Rivers are thinner than a pixel, so the ground only gets a bit of their colour.</summary>
    protected static int WithRivers(Planet planet, bool sea, double along, double latitude, int color)
    {
        double part = sea || planet == null ? 0 : planet.HighWaterPart(along, latitude);
        return part <= 0 ? color : GlobePicture.Mix(color, Sea, (float)Math.Min(0.85, part * 1.3));
    }

    internal bool IsWater(int pixel) => picture[pixel] == Sea || picture[pixel] == Ice;

    /// <summary>Which part of it is water, from 0 to 1.</summary>
    public double Water { get; protected set; }

    protected static int Part(double value) => (int)GameMath.Clamp(value, 0, 255);

    protected static (double R, double G, double B) Ground(double warm, double wet, double hill, double rocks)
    {
        static (double, double, double) Between((double R, double G, double B) a, (double R, double G, double B) b, double t)
        {
            t = GameMath.Clamp(t, 0, 1);
            return (a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
        }
        double damp = GameMath.Clamp((wet - 0.2) / 0.35, 0, 1);
        var hot = Between((204, 172, 108), (52, 104, 40), damp * 1.3);
        var mild = Between((150, 146, 78), (74, 116, 52), damp * 1.2);
        var cool = Between((126, 128, 92), (58, 86, 62), damp);
        var ground = warm > 14 ? Between(mild, hot, (warm - 14) / 10) : Between(cool, mild, (warm - 1) / 9);
        if (hill > rocks) ground = Between(ground, (128, 122, 114), (hill - rocks) * 9);
        double snow = (1 - warm) / 6 + Math.Max(0, hill - rocks) * 4 * (warm < 12 ? 1 : 0);
        return Between(ground, (236, 241, 245), snow);
    }

    internal (int Width, int Height) Size => (Width, Height);

    /// <summary>The picture for the graphics card. Water is a little see-through there, so that the sun can shine in it.</summary>
    public int[] WithWater()
    {
        var pixels = new int[picture.Length];
        Parallel.For(0, Height, row =>
        {
            for (int i = row * Width; i < (row + 1) * Width; i++) pixels[i] = picture[i] == Sea ? picture[i] & 0xffffff | 128 << 24 : picture[i] | unchecked((int)0xff000000);
        });
        return pixels;
    }

    /// <summary>The colour of a piece of the globe: of the sea when most of it is water, or else of the land in it.</summary>
    internal int Around(double longitude, double latitude, double reach, out bool water)
    {
        int seas = 0, ices = 0, lands = 0, r = 0, g = 0, b = 0;
        double wide = reach / Math.Max(0.1, Math.Cos(latitude));
        for (int i = 0; i < 25; i++)
        {
            double column = (longitude + (i % 5 - 2) / 2.0 * wide) / (2 * Math.PI) * Width, row = (0.5 - (latitude + (i / 5 - 2) / 2.0 * reach) / Math.PI) * Height;
            int color = picture[Math.Clamp((int)row, 0, Height - 1) * Width + ((int)Math.Floor(column) & Width - 1)];
            if (color == Sea) seas++;
            else if (color == Ice) ices++;
            else
            {
                lands++;
                r += color & 255;
                g += color >> 8 & 255;
                b += color >> 16 & 255;
            }
        }
        water = seas + ices > lands;
        return water ? ices > seas ? Ice : Sea : GlobePicture.Rgb(r / lands, g / lands, b / lands);
    }

    public int At(float longitude, float latitude) => new Seen(picture, Width).At(longitude, latitude);

    // ---- From further away ----

    /// <summary>The same picture with half as many pixels each way, then a quarter and so on. Without them a small globe would flicker.</summary>
    int[][] smaller;

    int[][] Smaller()
    {
        if (smaller != null) return smaller;
        var all = new System.Collections.Generic.List<int[]> { picture };
        for (int width = Width / 2; width >= 256; width /= 2)
        {
            var from = all[^1];
            var to = new int[width * width / 2];
            int wide = width;
            Parallel.For(0, wide / 2, y =>
            {
                for (int x = 0; x < wide; x++)
                {
                    int at = y * 4 * wide + x * 2;
                    int a = from[at], b = from[at + 1], c = from[at + wide * 2], d = from[at + wide * 2 + 1];
                    int Part(int shift) => ((a >> shift & 255) + (b >> shift & 255) + (c >> shift & 255) + (d >> shift & 255) + 2) / 4 << shift;
                    to[y * wide + x] = Part(0) | Part(8) | Part(16) | unchecked((int)0xff000000);
                }
            });
            all.Add(to);
        }
        return smaller = all.ToArray();
    }

    /// <summary>What to draw from when a pixel on the screen is so wide on the globe, in radians.</summary>
    public Seen For(double pixel)
    {
        int level = 0, width = Width;
        while (level < 8 && width > 256 && 2 * Math.PI / width < pixel * 0.7)
        {
            level++;
            width /= 2;
        }
        return new Seen(level == 0 ? picture : Smaller()[level], width);
    }

    public readonly struct Seen(int[] picture, int width) : ILand
    {
        public int At(float longitude, float latitude) => Look(picture, width, longitude, latitude);
    }

    static int Look(int[] picture, int width, float longitude, float latitude)
    {
        int height = width / 2;
        float column = longitude * (width / (2 * MathF.PI)) - 0.5f, row = (MathF.PI / 2 - latitude) * (height / MathF.PI) - 0.5f;
        float left = MathF.Floor(column), top = MathF.Floor(row);
        int x = (int)left & (width - 1), next = (x + 1) & (width - 1);
        int y = Math.Clamp((int)top, 0, height - 1), below = Math.Min(y + 1, height - 1);
        float right = column - left, down = Math.Clamp(row - top, 0, 1);
        return GlobePicture.Mix(
            GlobePicture.Mix(picture[y * width + x], picture[y * width + next], right),
            GlobePicture.Mix(picture[below * width + x], picture[below * width + next], right), down);
    }
}

/// <summary>
/// What a new globe will look like, for the screen where you make it. The oceans, the climate and the polar islands are where
/// they will really be. The hills, lakes and small shapes are only an example with the right size.
/// </summary>
public class ExampleLand : LandPicture
{
    /// <param name="planet">When the land comes from a picture. Then the coasts and mountains are where they will really be too.</param>
    /// <param name="room">Blocks from the sea to the top of the world.</param>
    /// <param name="flooded">Which part of the land is under water where the ground is pulled down so many blocks, if that was measured.</param>
    public ExampleLand(int around, int seed, GlobeLook look, Planet planet = null, int room = 146, int width = Usual, System.Func<double, double> flooded = null) : base(width)
    {
        double radius = around / (2 * Math.PI), pixel = (double)around / Width;
        var size = new GlobeSize(around);
        int lid = around / 4;

        var seas = planet != null ? null : new SeaPlan(seed, around, look.Seas);
        var depths = seas?.Depths(seas.LandCoverFor(look.Water));
        // How low a spot has to be to lie under water, for each block the sea reaches up
        // Bays and lakes are smaller than a pixel on a huge globe, so those are drawn as big as can be seen
        double bays = Math.Max(300, pixel * 3);
        var shores = planet != null ? null : Levels((x, y, z) => Noise(x, y, z, bays, pixel, seed + 3, 4), radius, flooded ?? SeaPlan.Flooded);
        int raised = flooded == null ? look.SeaLevel : 0;
        // Many patches of rain and warmth in one pixel make the average
        double patches = GameMath.Clamp((1000 / pixel - 1) / 2, 0, 1);
        var warmth = LatitudeLayer.Patches(seed + 71, around);
        var rain = LatitudeLayer.Patches(seed + 72, around);
        var coast = PolarSea.Coast(seed, lid);
        // With real heights the climate knows how high the land really is
        bool metres = planet is { IsEarth: true } && RealHeights.Suits(look, around);
        bool roundPoles = planet is { IsMade: true };
        double rocks = 0.62 + (0.3 - look.Hills) * 0.22;
        var waterInRow = new double[Height];

        Parallel.For(0, Height, row =>
        {
            double angle = Math.PI / 2 - (row + 0.5) / Height * Math.PI, latitude = angle / (Math.PI / 2);
            double around1 = Math.Cos(angle) * radius, z = Math.Sin(angle) * radius;
            bool onLid = Math.Abs(latitude) > Globe.LidLatitude, north = latitude > 0;
            // From the top of the band to its bottom, and from the pole to the edge of the lid
            double down = GameMath.Clamp((1 - latitude / Globe.LidLatitude) / 2, 0, 1), square = (1 - Math.Abs(latitude)) / (1 - Globe.LidLatitude);
            double mapZ = size.Strip + down * around / 2, edge = onLid ? (1 - square) * lid / 2 : Math.Min(down, 1 - down) * around / 2;
            int wetPixels = 0;
            for (int column = 0; column < Width; column++)
            {
                double along = (column + 0.5) / Width, longitude = along * 2 * Math.PI, mapX = size.Strip + along * around;
                double x = Math.Cos(longitude) * around1, y = Math.Sin(longitude) * around1;
                double round = 0, polar, cold = latitude, warm = 0.5, wet = 0.5;
                if (onLid)
                {
                    var (dx, dz) = Globe.OnSquare(along);
                    if (roundPoles)
                    {
                        square = Globe.LidPart((1 - Math.Abs(latitude)) / (1 - Globe.LidLatitude), Math.Sqrt(dx * dx + dz * dz));
                        edge = (1 - square) * lid / 2;
                    }
                    double fromPole = round = Math.Sqrt(dx * dx + dz * dz) * square;
                    double lidZ = size.Length + size.Strip + (north ? 0 : Globe.RoomFor(lid, size.Strip)) + lid / 2.0 + dz * square * lid / 2 * (north ? 1 : -1);
                    polar = PolarSea.OnLid(lid, edge, fromPole * lid / 2, coast.Noise(size.Strip + lid / 2.0 + dx * square * lid / 2, lidZ) - 0.5);
                    cold = LatitudeLayer.RoundLatitude(square, Math.Min(1, fromPole));
                }
                else
                {
                    polar = PolarSea.OnBand(lid, edge, coast.Noise(mapX, mapZ) - 0.5);
                    double turn = mapX / radius, calm = Math.Min(1, edge / LatitudeLayer.CalmEdge(lid)) * patches, circleX = Math.Cos(turn) * radius, circleY = Math.Sin(turn) * radius;
                    warm += (LatitudeLayer.Spread(warmth, circleX, circleY, mapZ) - 0.5) * calm;
                    wet += (LatitudeLayer.Spread(rain, circleX, circleY, mapZ) - 0.5) * calm;
                }
                if (planet != null) wet = planet.RainAtPlace(along, planet.IsEarth ? latitude : cold, wet);
                wet = GameMath.Clamp(wet * look.Rain, 0, 1);
                double temperature = planet is { IsEarth: true } ? (EarthClimate.Temperature(along, latitude, warm) + 20) * look.Warmth - 20 : GlobeLook.Temperature(cold, look.Warmth, warm, planet?.OldClimate ?? false);
                if (planet != null)
                {
                    double level = planet.At(along, latitude), rise = planet.Rise(level, room), steep = Math.Min(20, 2 + pixel / 8);
                    double wild = onLid ? coast.Noise(x, y, z) - 0.5 : coast.Noise(mapX, mapZ) - 0.5;
                    rise = GameMath.Lerp(rise, -PolarSea.Depth, onLid && roundPoles ? Math.Max(PolarSea.Narrow(lid, edge, wild), Globe.RoundSea(round, wild)) : PolarSea.Narrow(lid, edge, wild));
                    bool under = rise < 0;
                    if (under) wetPixels++;
                    double cooler = temperature - (metres ? Math.Max(0, level) * RealHeights.Highest * EarthClimate.Lapse : Math.Max(0, rise) / 1.5 / 4.25), west = planet.Rise(planet.At(along - 1.0 / Width, latitude), room);
                    var ground = !under ? Ground(cooler, wet, rise / room, 0.42) : temperature < -14.5 ? (205, 222, 232) : (46, 92, 128);
                    if (!under && planet.RockAtPlace(along, latitude, rise, room, out _) is var rock && rock != PlanetShapes.Rock.Usual) ground = rock is PlanetShapes.Rock.Ice or PlanetShapes.Rock.Snow ? (226, 236, 244) : rock is PlanetShapes.Rock.Bare or PlanetShapes.Rock.Scree ? (122, 116, 108) : (74, 68, 66);
                    double lit = under ? 1 : 1 + 0.3 * Math.Tanh((rise - Math.Max(0, west)) / steep);
                    picture[row * Width + column] = WithRivers(planet, under, along, latitude, GlobePicture.Rgb(Part(ground.R * lit), Part(ground.G * lit), Part(ground.B * lit)));
                    continue;
                }
                double hill = Noise(x, y, z, 420, pixel, seed + 2, 5);
                double slope = Noise(x + radius * 0.004 + 6, y, z + 6, 420, pixel, seed + 2, 5) - hill;

                double depth = raised + (onLid || look.Water <= 0 ? 0 : seas.DepthAt(depths, along, down));
                bool water = polar > 0.42 || !onLid && Noise(x, y, z, bays, pixel, seed + 3, 4) < shores[(int)Math.Min(depth, shores.Length - 1)];
                if (water) wetPixels++;
                var color = !water ? Ground(temperature, wet, hill, rocks) : temperature < -8 ? (205, 222, 232) : (46, 92, 128);
                double light = water ? 1 : GameMath.Clamp(1 + slope * 3.5, 0.72, 1.28);
                picture[row * Width + column] = GlobePicture.Rgb(Part(color.R * light), Part(color.G * light), Part(color.B * light));
            }
            waterInRow[row] = wetPixels / (double)Width * Math.Cos(angle) * Math.PI / 2 / Height;
        });
        foreach (double part in waterInRow) Water += part;
    }

    /// <summary>Below which value of a noise the part of the globe lies that is flooded, for each block of depth.</summary>
    static double[] Levels(Func<double, double, double, double> noise, double radius, System.Func<double, double> flooded)
    {
        // Points spread evenly over the globe
        var values = new double[4000];
        for (int i = 0; i < values.Length; i++)
        {
            double z = 1 - (i + 0.5) * 2 / values.Length, flat = Math.Sqrt(1 - z * z), angle = i * 2.399963;
            values[i] = noise(Math.Cos(angle) * flat * radius, Math.Sin(angle) * flat * radius, z * radius);
        }
        Array.Sort(values);
        var result = new double[86];
        for (int depth = 0; depth < result.Length; depth++)
        {
            int place = (int)(flooded(depth) * values.Length);
            result[depth] = place >= values.Length ? 2 : values[place];
        }
        return result;
    }

    // ---- Noise: smooth random values from about 0 to 1, without details too small for the picture ----

    internal static double Noise(double x, double y, double z, double scale, double pixel, int seed, int layers)
    {
        double sum = 0, strength = 1, total = 0;
        for (int i = 0; i < layers; i++)
        {
            total += strength;
            double seen = GameMath.Clamp(scale / pixel - 1, 0, 1);
            sum += strength * (seen <= 0 ? 0 : (Smooth(x / scale, y / scale, z / scale, seed + i * 31) - 0.5) * seen);
            strength *= 0.55;
            scale *= 0.47;
        }
        return GameMath.Clamp(0.5 + sum / total * 1.7, 0, 1);
    }

    static double Smooth(double x, double y, double z, int seed)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y), iz = (int)Math.Floor(z);
        double fx = Ease(x - ix), fy = Ease(y - iy), fz = Ease(z - iz);
        double Row(int dy, int dz) => GameMath.Lerp(Random(ix, iy + dy, iz + dz, seed), Random(ix + 1, iy + dy, iz + dz, seed), fx);
        return GameMath.Lerp(GameMath.Lerp(Row(0, 0), Row(1, 0), fy), GameMath.Lerp(Row(0, 1), Row(1, 1), fy), fz);
    }

    static double Ease(double t) => t * t * (3 - 2 * t);

    static double Random(int x, int y, int z, int seed)
    {
        uint hash = (uint)(x * 374761393 + y * 668265263 + z * 1440662683 + seed * 1274126177);
        hash = (hash ^ hash >> 13) * 1274126177;
        hash = (hash ^ hash >> 16) * 2246822519;
        return (hash ^ hash >> 15) / (double)uint.MaxValue;
    }
}
