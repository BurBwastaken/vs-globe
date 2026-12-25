using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// The whole globe as it really will be, worked out from the seed with a few million places. That takes a while, so it happens
/// while people are already playing.
/// </summary>
public class SeedLand : LandPicture
{
    /// <summary>On bigger globes nearly every pixel needs its own set of the game's maps, which takes too long. See <see cref="OfBigGlobe"/>.</summary>
    public const int MostAround = 70000;

    /// <summary>A rectangle of the map: the band around the globe, or one of the polar islands.</summary>
    sealed class Part
    {
        public int West, North, Wide, Long, Apart;
        public bool Round;
        public short[] Tops;
        public byte[] Warm, Rain;

        public Part(int west, int north, int blocksWide, int blocksLong, int apart, bool round)
        {
            (West, North, Wide, Long, Apart, Round) = (west, north, blocksWide / apart, blocksLong / apart, apart, round);
            Tops = new short[Wide * Long];
            Warm = new byte[Wide * Long];
            Rain = new byte[Wide * Long];
        }

        int Place(int x, int y) => Math.Clamp(y, 0, Long - 1) * Wide + (Round ? GameMath.Mod(x, Wide) : Math.Clamp(x, 0, Wide - 1));

        public int Near(double x, double z) => Place((int)Math.Floor((x - West) / Apart), (int)Math.Floor((z - North) / Apart));

        /// <summary>The height in between the places that were looked at.</summary>
        public double Height(double x, double z)
        {
            double column = (x - West) / Apart - 0.5, row = (z - North) / Apart - 0.5;
            int left = (int)Math.Floor(column), top = (int)Math.Floor(row);
            double right = column - left, down = row - top;
            return GameMath.Lerp(GameMath.Lerp(Tops[Place(left, top)], Tops[Place(left + 1, top)], right),
                GameMath.Lerp(Tops[Place(left, top + 1)], Tops[Place(left + 1, top + 1)], right), down);
        }
    }

    /// <param name="wait">Asked all the time, and may take its time. False means that nobody needs the picture any more.</param>
    public SeedLand(QuickLand quick, int threads, int height, Func<bool> wait) : base(WidthFor(Globe.Period))
    {
        int apart = 1;
        while (apart < 32 && apart * 2 <= Globe.Period / Width) apart *= 2;
        var parts = new[]
        {
            new Part(Globe.West, Globe.North, Globe.Period, Globe.South - Globe.North, apart, true),
            new Part(Globe.LidWest, Globe.LidNorth(true), Globe.Lid, Globe.Lid, apart, false),
            new Part(Globe.LidWest, Globe.LidNorth(false), Globe.Lid, Globe.Lid, apart, false),
        };
        foreach (var part in parts) Measure(quick, part, threads, wait);

        int sea = TerraGenConfig.seaLevel;
        double high = Math.Max(1, height - sea), steep = Math.Min(25, 2 + Globe.Period / (double)Width / 4);
        var waterInRow = new double[Height];
        Parallel.For(0, Height, new ParallelOptions { MaxDegreeOfParallelism = threads }, row =>
        {
            double latitude = 1 - 2 * (row + 0.5) / Height;
            var part = Math.Abs(latitude) <= Globe.LidLatitude ? parts[0] : latitude > 0 ? parts[1] : parts[2];
            // Light and shade between places that are about as far apart everywhere, or the land near the poles would look flat
            double wide = Math.Min(16, 1 / Math.Max(0.02, Math.Cos(latitude * Math.PI / 2))) / Width;
            int wet = 0;
            for (int column = 0; column < Width; column++)
            {
                double along = (column + 0.5) / Width;
                var (x, z) = Globe.PlaceAt(along, latitude);
                var (westX, westZ) = Globe.PlaceAt(along - wide, latitude);
                double top = part.Height(x, z);
                int near = part.Near(x, z);
                picture[row * Width + column] = Colour(top, part.Height(westX, westZ), part.Warm[near], part.Rain[near], sea, high, steep, out bool water);
                if (water) wet++;
                else picture[row * Width + column] = WithRivers(Planet.Current, false, along, latitude, picture[row * Width + column]);
            }
            waterInRow[row] = wet / (double)Width * Math.Cos(latitude * Math.PI / 2) * Math.PI / 2 / Height;
        });
        foreach (double part in waterInRow) Water += part;
    }

    /// <summary>The same colour for <see cref="WideView"/>, with water a bit see-through as in <see cref="LandPicture.WithWater"/>.</summary>
    /// <param name="turned">Whether beside is the height further east, because the one in the west isn't known.</param>
    internal static int ForSpace(double top, double beside, bool turned, int warm, int rain, int sea, double high, int apart)
    {
        int color = Colour(top, turned ? 2 * top - beside : beside, warm, rain, sea, Math.Max(1, high), Math.Min(25, 2 + apart / 4.0), out _);
        return color == Sea ? color & 0xffffff | 128 << 24 : color;
    }

    /// <param name="west">The height a bit further west, where the light comes from.</param>
    static int Colour(double top, double west, int warm, int rain, int sea, double high, double steep, out bool water)
    {
        int above = (int)Math.Max(0, top - sea);
        double temperature = Climate.GetScaledAdjustedTemperatureFloatClient(warm, above);
        water = top < sea - 1;
        if (water) return temperature < -8 ? Ice : Sea;
        var color = Ground(temperature, rain / 255.0, above / high, 0.42);
        double light = 1 + 0.3 * Math.Tanh((top - Math.Max(sea - 1, west)) / steep);
        return GlobePicture.Rgb(LandPicture.Part(color.R * light), LandPicture.Part(color.G * light), LandPicture.Part(color.B * light));
    }

    // ---- For globes that are too big for that ----

    const int FewerPixels = 2048;

    SeedLand(int width) : base(width) { }

    /// <summary>The same for a globe of any size: only looks at one place for each pixel, and at fewer pixels.</summary>
    public static LandPicture OfBigGlobe(QuickLand quick, int threads, int height, Func<bool> wait, int seed)
    {
        var land = new SeedLand(FewerPixels);
        int wide = land.Width, tall = land.Height;
        var tops = new short[wide * tall];
        var warm = new byte[wide * tall];
        var rain = new byte[wide * tall];
        // Near the poles the pixels of a row are so close together that not all of them need a look
        static int Apart(double angle, int most)
        {
            int apart = 1;
            while (apart < most && apart * 2 * Math.Cos(angle) <= 1) apart *= 2;
            return apart;
        }
        double AngleOf(int row) => Math.PI / 2 - (row + 0.5) / tall * Math.PI;
        const int strip = 16;
        InThreads(threads, tall / strip, wait, () =>
        {
            var worker = new QuickLand.Worker(quick);
            return which =>
            {
                var places = new List<(int Pixel, int X, int Z)>();
                for (int row = which * strip; row < (which + 1) * strip; row++)
                {
                    for (int column = 0; column < wide; column += Apart(AngleOf(row), 64))
                    {
                        var (x, z) = Globe.PlaceAt((column + 0.5) / wide, 1 - 2 * (row + 0.5) / tall);
                        places.Add((row * wide + column, (int)x, (int)z));
                    }
                }
                foreach (var near in places.GroupBy(place => (place.X / 512, place.Z / 512)))
                {
                    if (!wait()) throw new OperationCanceledException();
                    var area = worker.HeightsAt(near.Key.Item1, near.Key.Item2, near.Min(p => p.X), near.Min(p => p.Z), near.Max(p => p.X), near.Max(p => p.Z));
                    foreach (var (pixel, x, z) in near)
                    {
                        var (top, climate) = worker.HeightAt(area, x, z);
                        for (int i = pixel; i < pixel + Apart(AngleOf(pixel / wide), 64); i++) (tops[i], warm[i], rain[i]) = ((short)top, (byte)(climate >> 16), (byte)(climate >> 8));
                    }
                }
            };
        });
        int sea = TerraGenConfig.seaLevel;
        double high = Math.Max(1, height - sea), steep = Math.Min(25, 2 + Globe.Period / (double)wide / 4);
        for (int row = 0; row < tall; row++)
        {
            int apart = Apart(AngleOf(row), 64);
            for (int column = 0; column < wide; column++)
            {
                int at = row * wide + column;
                land.picture[at] = Colour(tops[at], tops[row * wide + (column - apart & wide - 1)], warm[at], rain[at], sea, high, steep, out _);
            }
        }
        return new SharperLand(land, WidthFor(Globe.Period), seed);
    }

    // ---- Threads ----

    /// <summary>Does all pieces of work, with something for each thread to work with.</summary>
    static void InThreads(int threads, int count, Func<bool> wait, Func<Action<int>> start)
    {
        int next = -1;
        Exception wrong = null;
        void Work()
        {
            try
            {
                var work = start();
                while (wrong == null && Interlocked.Increment(ref next) is var i && i < count)
                {
                    if (!wait()) throw new OperationCanceledException();
                    work(i);
                }
            }
            catch (Exception e) { wrong = e; }
        }
        var all = new Thread[threads];
        for (int i = 0; i < threads; i++) (all[i] = new Thread(Work) { IsBackground = true, Name = "vsglobe-map" + i, Priority = ThreadPriority.Lowest }).Start();
        foreach (var thread in all) thread.Join();
        if (wrong is OperationCanceledException) throw wrong;
        if (wrong != null) throw new InvalidOperationException("The land can't be measured", wrong);
    }

    static void Measure(QuickLand quick, Part part, int threads, Func<bool> wait)
    {
        const int region = 512, chunks = region / 32;
        int side = 32 / part.Apart;
        int firstX = part.West / region, firstZ = part.North / region;
        int across = (part.West + part.Wide * part.Apart - 1) / region - firstX + 1, down = (part.North + part.Long * part.Apart - 1) / region - firstZ + 1;
        InThreads(threads, across * down, wait, () =>
        {
            var worker = new QuickLand.Worker(quick);
            var tops = new short[side * side];
            var climates = new int[side * side];
            return i =>
            {
                int rx = firstX + i % across, rz = firstZ + i / across;
                var area = worker.HeightsAt(rx, rz);
                for (int chunk = 0; chunk < chunks * chunks; chunk++)
                {
                    int cx = rx * chunks + chunk % chunks, cz = rz * chunks + chunk / chunks;
                    int column = (cx * 32 - part.West) / part.Apart, row = (cz * 32 - part.North) / part.Apart;
                    if (cx * 32 < part.West || cz * 32 < part.North || column >= part.Wide || row >= part.Long) continue;
                    worker.Heights(area, cx, cz, part.Apart, tops, climates);
                    for (int at = 0; at < tops.Length; at++)
                    {
                        int to = (row + at / side) * part.Wide + column + at % side;
                        part.Tops[to] = tops[at];
                        part.Warm[to] = (byte)(climates[at] >> 16);
                        part.Rain[to] = (byte)(climates[at] >> 8);
                    }
                }
            };
        });
    }
}

/// <summary>
/// A picture with more pixels than there are in the one that it is made from. Everything bigger than a pixel stays where it was. The
/// small bays and hills in between are made up, so that you don't see how coarse it was.
/// </summary>
public class SharperLand : LandPicture
{
    public SharperLand(LandPicture from, int width, int seed) : base(width)
    {
        double radius = from.Width / (2 * Math.PI), pixel = from.Width / (double)width;
        Water = from.Water;
        Parallel.For(0, Height, row =>
        {
            double angle = Math.PI / 2 - (row + 0.5) / Height * Math.PI, circle = Math.Cos(angle) * radius, y = Math.Sin(angle) * radius;
            Span<int> around = stackalloc int[4];
            Span<double> weight = stackalloc double[4];
            for (int column = 0; column < Width; column++)
            {
                double longitude = (column + 0.5) / Width * 2 * Math.PI, x = Math.Cos(longitude) * circle, z = Math.Sin(longitude) * circle;
                double wild = ExampleLand.Noise(x, y, z, 2.6, pixel, seed, 4) - 0.5, wild2 = ExampleLand.Noise(x + 90, y, z, 2.6, pixel, seed + 9, 4) - 0.5;
                double fromX = (column + 0.5) * pixel - 0.5 + wild * 1.6 / Math.Max(0.2, Math.Cos(angle)), fromY = (row + 0.5) * pixel - 0.5 + wild2 * 1.6;
                int left = (int)Math.Floor(fromX), top = (int)Math.Floor(fromY);
                double right = fromX - left, down = fromY - top, wet = 0, dry = 0, r = 0, g = 0, b = 0;
                int sea = Sea;
                double most = 0;
                for (int i = 0; i < 4; i++)
                {
                    around[i] = Math.Clamp(top + i / 2, 0, from.Height - 1) * from.Width + (left + i % 2 & from.Width - 1);
                    weight[i] = (i % 2 == 0 ? 1 - right : right) * (i / 2 == 0 ? 1 - down : down);
                    int color = from.picture[around[i]];
                    if (from.IsWater(around[i]))
                    {
                        wet += weight[i];
                        if (weight[i] > most) (most, sea) = (weight[i], color);
                        continue;
                    }
                    dry += weight[i];
                    r += (color & 255) * weight[i];
                    g += (color >> 8 & 255) * weight[i];
                    b += (color >> 16 & 255) * weight[i];
                }
                int to = row * Width + column;
                if (wet > 0.5)
                {
                    picture[to] = sea;
                    continue;
                }
                double light = (1 + wild * 0.22) / dry;
                picture[to] = GlobePicture.Rgb(Part(r * light), Part(g * light), Part(b * light));
            }
        });
    }
}
