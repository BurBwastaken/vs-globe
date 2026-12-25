using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace VSGlobe;

/// <summary>
/// Land made from a seed the way it happens on a real planet: plates push mountains up where they meet, and rain cuts valleys into them
/// that all run down to the sea. It starts coarse and gets finer, so that big rivers are there before the small ones that join them.
/// </summary>
public sealed class MadeLand
{
    /// <summary>What to ask for instead of a picture, and what it is called.</summary>
    public const string Name = "Realistic land";
    /// <summary>How much of it is sea when nobody asked for something else.</summary>
    public const double UsualWater = 0.6;
    /// <summary>In blocks: the most room there is for mountains when the world has its usual height.</summary>
    public const double Room = 124;

    /// <summary>How high a new world with this land gets. Not lower than the mountains need, unless someone picked a really low one.</summary>
    public static int WorldHeight(int asked) => asked is >= 256 and < 384 ? 384 : asked;

    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>In blocks above the sea, below 0 under water.</summary>
    public float[] Level { get; private set; }
    /// <summary>How much land drains through each dot, in square blocks.</summary>
    public float[] Flow { get; private set; }
    public List<Volcano> Volcanoes { get; } = new();
    /// <summary>Which dots are a river that is wide enough for water.</summary>
    public bool[] River { get; private set; }
    /// <summary>In blocks above the sea: how high the water of a lake or a river stands, or 0 where there is none above the sea.</summary>
    public float[] High { get; private set; }
    /// <summary>In blocks: how thick the ice of a glacier is. The height of the land is that of the top of it.</summary>
    public float[] Ice { get; private set; }

    readonly int seed, around;
    readonly double water, tall;
    float[] uplift, belts;
    /// <summary>How easily rivers cut into the rock. High plains are where that is hard.</summary>
    float[] loose;
    bool[] sea;
    float[] depth;

    MadeLand(int seed, int around, double water)
    {
        (this.seed, this.around, this.water) = (seed, around, water);
        // On a small globe mountains are narrow, so they can't be as high
        tall = Math.Min(1, Math.Pow(around / 8192.0, 0.4));
    }

    /// <summary>How many dots suit a globe: one for every 4 blocks, as long as that isn't too much work.</summary>
    public static int WidthFor(int around)
    {
        int width = 256;
        while (width < 4096 && width * 8 <= around) width *= 2;
        return width;
    }

    static readonly object Making = new();
    static (int Seed, int Around, int Width, double Water, MadeLand Land) last;

    /// <summary>The same, but remembers the last one.</summary>
    public static MadeLand Once(int seed, int around, int width, double water)
    {
        lock (Making)
        {
            if (last.Land == null || last.Seed != seed || last.Around != around || last.Width != width || last.Water != water) last = (seed, around, width, water, From(seed, around, width, water));
            return last.Land;
        }
    }

    public static void Forget()
    {
        lock (Making) last = default;
    }

    /// <param name="width">Always a power of 2. With fewer dots it looks the same from far away, and is there sooner.</param>
    public static MadeLand From(int seed, int around, int width, double water)
    {
        var land = new MadeLand(seed, around, water);
        for (int w = 256; w <= width; w *= 2)
        {
            land.Finer(w);
            land.Wear(w switch { 256 => 60, 512 or 1024 => 24, 2048 => 12, _ => 5 });
        }
        land.Finish();
        return land;
    }

    // ---- Where the land and the mountains are ----

    static uint Mix(uint h) { h ^= h >> 15; h *= 0x2c1b3c6d; h ^= h >> 12; h *= 0x297a2d39; return h ^ h >> 15; }
    static double Chance(int a, int b, int seed) => Mix((uint)a * 0x9E3779B1u ^ Mix((uint)b * 0x85EBCA77u ^ (uint)seed)) / 4294967296.0;

    static double Grad(uint h, double x, double y, double z)
    {
        h &= 15;
        double u = h < 8 ? x : y, v = h < 4 ? y : h == 12 || h == 14 ? x : z;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    /// <summary>Smooth chance in space, about -1 to 1.</summary>
    static double Noise(double x, double y, double z, int seed)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y), iz = (int)Math.Floor(z);
        double fx = x - ix, fy = y - iy, fz = z - iz;
        double u = fx * fx * fx * (fx * (fx * 6 - 15) + 10), v = fy * fy * fy * (fy * (fy * 6 - 15) + 10), w = fz * fz * fz * (fz * (fz * 6 - 15) + 10), sum = 0;
        for (int i = 0; i < 8; i++)
        {
            int dx = i & 1, dy = i >> 1 & 1, dz = i >> 2;
            uint h = Mix((uint)(ix + dx) * 0x8DA6B343u ^ (uint)(iy + dy) * 0xD8163841u ^ (uint)(iz + dz) * 0xCB1AB31Fu ^ (uint)seed * 0x9E3779B1u);
            sum += Grad(h, fx - dx, fy - dy, fz - dz) * (dx == 0 ? 1 - u : u) * (dy == 0 ? 1 - v : v) * (dz == 0 ? 1 - w : w);
        }
        return sum;
    }

    static double Layers(double x, double y, double z, int seed, int count, double rough = 0.5)
    {
        double sum = 0, part = 1;
        for (int i = 0; i < count; i++)
        {
            sum += Noise(x, y, z, seed + i * 17) * part;
            (x, y, z, part) = (x * 2.03 + 5.1, y * 2.03 + 1.7, z * 2.03 + 9.2, part * rough);
        }
        return sum;
    }

    void Plan()
    {
        const int Plates = 15;
        var at = new (double X, double Y, double Z)[Plates];
        var turn = new (double X, double Y, double Z)[Plates];
        var dry = new double[Plates];
        for (int i = 0; i < Plates; i++)
        {
            at[i] = Ball(Chance(i, 1, seed), Math.Asin(2 * Chance(i, 2, seed) - 1) / (Math.PI / 2));
            var axis = Ball(Chance(i, 3, seed), Math.Asin(2 * Chance(i, 4, seed) - 1) / (Math.PI / 2));
            double speed = 0.4 + Chance(i, 5, seed);
            turn[i] = (axis.X * speed, axis.Y * speed, axis.Z * speed);
            dry[i] = Chance(i, 6, seed) < 0.45 ? 0.35 : -0.25;
        }
        int w = Width, h = Height, octaves = Math.Max(3, (int)Math.Log2(w) - 3);
        var high = new double[w * h];
        uplift = new float[w * h];
        belts = new float[w * h];
        loose = new float[w * h];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var p = Ball((x + 0.5) / w, 1 - 2 * (y + 0.5) / h);
                double bx = p.X + 0.28 * Layers(p.X * 1.8, p.Y * 1.8, p.Z * 1.8, seed + 100, 5, 0.55), by = p.Y + 0.28 * Layers(p.X * 1.8, p.Y * 1.8, p.Z * 1.8, seed + 200, 5, 0.55), bz = p.Z + 0.28 * Layers(p.X * 1.8, p.Y * 1.8, p.Z * 1.8, seed + 300, 5, 0.55);
                double near = 9, next = 9;
                int a = 0, b = 0;
                for (int i = 0; i < Plates; i++)
                {
                    double dx = bx - at[i].X, dy = by - at[i].Y, dz = bz - at[i].Z, far = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (far < near) (near, a, next, b) = (far, i, near, a);
                    else if (far < next) (next, b) = (far, i);
                }
                double border = next - near, soft = 0.5 * Math.Exp(-border * 6);
                double plate = dry[a] * (1 - soft) + dry[b] * soft;
                // How hard the two plates push against each other here
                double tx = turn[a].X - turn[b].X, ty = turn[a].Y - turn[b].Y, tz = turn[a].Z - turn[b].Z;
                double vx = ty * p.Z - tz * p.Y, vy = tz * p.X - tx * p.Z, vz = tx * p.Y - ty * p.X;
                double ex = at[b].X - at[a].X, ey = at[b].Y - at[a].Y, ez = at[b].Z - at[a].Z, len = Math.Sqrt(ex * ex + ey * ey + ez * ez) + 1e-9;
                double push = Math.Tanh((vx * ex + vy * ey + vz * ez) / len * 1.6);
                double belt = Math.Exp(-border * border / 0.022) * Math.Max(0, push);
                double pieces = 0.55 + 0.75 * Layers(p.X * 4.5, p.Y * 4.5, p.Z * 4.5, seed + 400, 3);
                // Old worn mountains in the middle of a plate, and wide plains between them
                double old = Math.Max(0, Layers(p.X * 3.1, p.Y * 3.1, p.Z * 3.1, seed + 500, 3) - 0.12);
                double hilly = Math.Max(0, 0.55 + 1.2 * Layers(p.X * 4, p.Y * 4, p.Z * 4, seed + 600, 3));
                int i0 = y * w + x;
                double mountain = Math.Max(0, belt * pieces * 1.5) + old * 0.9;
                uplift[i0] = (float)(0.02 + 0.13 * hilly * hilly * hilly + mountain * 1.15);
                double hard = Math.Clamp(Layers(p.X * 2.6, p.Y * 2.6, p.Z * 2.6, seed + 650, 3) * 4 + 0.35, 0, 1) * Math.Clamp(1.25 - mountain * 1.1, 0.25, 1);
                loose[i0] = (float)(1 - 0.66 * hard);
                double wide = Layers(p.X * 1.5, p.Y * 1.5, p.Z * 1.5, seed + 700, octaves, 0.53);
                // The land can't join up at the edge of a pole, so there is sea there. This way the coasts bend around it by themselves.
                double toRing = (Math.Abs(1 - 2 * (y + 0.5) / h) - Globe.LidLatitude) / 0.055;
                high[i0] = wide * 0.75 + plate + belt * 0.22 - 1.3 * Math.Exp(-toRing * toRing);
                belts[i0] = (float)belt;
            }
        });
        // As much sea as was asked for
        var bins = new double[4096];
        double all = 0;
        for (int y = 0; y < h; y++)
        {
            double size = Math.Cos((0.5 - (y + 0.5) / h) * Math.PI);
            for (int x = 0; x < w; x++) { bins[(int)Math.Clamp((high[y * w + x] + 2) * 1024, 0, 4095)] += size; all += size; }
        }
        int cut = 0;
        for (double wet = 0; cut < 4095 && wet < water * all; cut++) wet += bins[cut];
        double shore = cut / 1024.0 - 2;
        sea = new bool[w * h];
        depth = new float[w * h];
        for (int i = 0; i < sea.Length; i++)
        {
            sea[i] = high[i] <= shore;
            depth[i] = (float)Math.Max(0, shore - high[i]);
        }
        if (Width == 256) PlaceVolcanoes();
        RaiseVolcanoes();
    }

    // ---- Volcanoes ----

    /// <summary>
    /// Some stand where one plate dives below another. The others come from a hot spot deep down that stays in its place while the plate
    /// moves over it. That leaves a row of islands, each older and lower than the last, until only a ring of coral is left.
    /// </summary>
    void PlaceVolcanoes()
    {
        double usual = 210 * Math.Sqrt(around / 8192.0);
        bool Free(double x, double latitude, double apart) => Volcanoes.All(other => Away(x, latitude, other.Around, other.Latitude) > apart);
        int rows = around < 4096 ? 2 : 4, single = around < 4096 ? 2 : 7;
        for (int attempt = 0, row = 0; attempt < 400 && row < rows; attempt++)
        {
            double x = Chance(attempt, 11, seed), latitude = (Chance(attempt, 12, seed) - 0.5) * (row < 3 ? 0.5 : 1.1), turn = Chance(attempt, 13, seed) * 2 * Math.PI;
            if (!SeaAt(x, latitude) || !Free(x, latitude, usual * 7)) continue;
            int count = 3 + (int)(Chance(attempt, 14, seed) * 4);
            double size = usual * (0.8 + 0.5 * Chance(attempt, 15, seed));
            for (int i = 0; i < count; i++)
            {
                double left = 1 - i / (double)count;
                bool ring = i >= 2 && i >= count - 2 && Math.Abs(latitude) < 0.33;
                double radius = size * (ring ? 0.42 : 0.45 + 0.55 * left);
                if (i == 0 || SeaAt(x, latitude) && Free(x, latitude, radius)) Add(x, latitude, radius, ring ? 0 : 0.35 + 0.65 * left, i == 0 || i == 1 && Chance(attempt, 16, seed) < 0.3);
                double step = size * (1.5 + 0.5 * Chance(attempt, 20 + i, seed));
                turn += (Chance(attempt, 30 + i, seed) - 0.5) * 0.7;
                x += Math.Cos(turn) * step / (around * Narrow(latitude));
                x -= Math.Floor(x);
                latitude += Math.Sin(turn) * step / (around / 4.0);
            }
            row++;
        }
        for (int attempt = 0, found = 0; attempt < 6000 && found < single; attempt++)
        {
            double x = Chance(attempt, 41, seed), latitude = (Chance(attempt, 42, seed) - 0.5) * 1.2;
            int at = DotAt(x, latitude);
            if (belts[at] < 0.45 || !Free(x, latitude, usual * 4)) continue;
            Add(x, latitude, usual * (0.7 + 0.5 * Chance(attempt, 43, seed)), 0.8 + 0.2 * Chance(attempt, 44, seed), found % 5 < 2);
            found++;
        }

        void Add(double x, double latitude, double radius, double high, bool active)
        {
            // Not in the sea around a pole, which has its own shape
            if (Math.Abs(latitude) > 0.56) return;
            double crater = high <= 0 ? 0 : Math.Clamp(radius * 0.085, 9, 34);
            Volcanoes.Add(new Volcano(x, latitude, (float)radius, (float)(high * 112 * Math.Max(tall, 0.55)), (float)crater, active));
        }
    }

    static double Narrow(double latitude) => Math.Max(0.08, Math.Cos(latitude * Math.PI / 2));
    int DotAt(double x, double latitude) => Math.Clamp((int)((1 - latitude) / 2 * Height), 0, Height - 1) * Width + (int)(x * Width) % Width;
    bool SeaAt(double x, double latitude) => Math.Abs(latitude) < 1 && sea[DotAt(x - Math.Floor(x), latitude)];

    /// <summary>In blocks, for places that are close together.</summary>
    double Away(double x, double latitude, double otherX, double other)
    {
        double dx = Math.Abs(x - otherX);
        dx = Math.Min(dx, 1 - dx) * around * Narrow((latitude + other) / 2);
        double dy = (latitude - other) * around / 4;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    float[] cones;

    void RaiseVolcanoes()
    {
        int w = Width, h = Height;
        cones = new float[w * h];
        foreach (var one in Volcanoes)
        {
            double reach = one.Radius * 2.1, narrow = Narrow(Math.Abs(one.Latitude) + reach / (around / 4.0));
            int row = (int)((1 - one.Latitude) / 2 * h), column = (int)(one.Around * w), tallReach = (int)(reach / around * w) + 1, wideReach = Math.Min(w / 2 - 1, (int)(reach / around * w / narrow) + 1);
            for (int y = Math.Max(0, row - tallReach); y <= Math.Min(h - 1, row + tallReach); y++)
            {
                double latitude = 1 - 2 * (y + 0.5) / h;
                for (int dx = -wideReach; dx <= wideReach; dx++)
                {
                    int x = (column + dx + w) % w, i = y * w + x;
                    double away = Away((x + 0.5) / w, latitude, one.Around, one.Latitude);
                    if (away > reach) continue;
                    var p = Ball((x + 0.5) / w, latitude);
                    double bays = around / (2 * Math.PI) / one.Radius * 1.6;
                    double far = away / one.Radius * (1 + 0.32 * Layers(p.X * bays, p.Y * bays, p.Z * bays, seed + 800, 4)), left = 1 - far;
                    if (one.High <= 0)
                    {
                        // A ring of coral with a few ways in, and a shallow lagoon in the middle
                        double band = 1 - Math.Abs(far - 0.8) / 0.17, gaps = Noise(p.X * bays * 1.7, p.Y * bays * 1.7, p.Z * bays * 1.7, seed + 900);
                        if (band > 0 && gaps > -0.28 && sea[i]) (sea[i], cones[i], uplift[i]) = (false, (float)(1.2 + 3 * band), 0);
                        else if (sea[i]) depth[i] = Math.Min(depth[i], far < 0.8 ? 0.035f : (float)(0.05 + Math.Max(0, far - 1) * 0.9));
                        continue;
                    }
                    if (left > 0)
                    {
                        float cone = (float)(1 + one.High * (0.2 * left + 0.8 * Math.Pow(left, 2.1)));
                        sea[i] = false;
                        cones[i] = Math.Max(cones[i], cone);
                        uplift[i] = Math.Max(uplift[i], (float)(0.05 + 0.9 * left));
                    }
                    // Shallow water around it, where coral likes to grow
                    else if (sea[i]) depth[i] = Math.Min(depth[i], (float)(0.05 - left * 0.9));
                }
            }
        }
    }

    // ---- What makes each part of the world different ----

    /// <summary>How many dots the maps below have from west to east.</summary>
    public const int ZoneWidth = 512;

    /// <summary>
    /// From 0 to 255, for the whole globe: how wet it is because of the wind, how much the ground looks like steps, and where there are
    /// dunes and cliffs along the sea.
    /// </summary>
    public byte[] Wet { get; private set; }
    public byte[] Steps { get; private set; }
    public byte[] Dunes { get; private set; }
    public byte[] Cliffs { get; private set; }

    /// <summary>The land is made. What is left are the shapes that water, wind and time give it at the end.</summary>
    void Finish()
    {
        FitBelowTheSky();
        for (int i = 0; i < Level.Length; i++)
        {
            Level[i] *= (float)tall;
            // The rain cut valleys into the volcanoes, but they are still cones
            if (cones[i] <= 0) continue;
            if (uplift[i] == 0) Level[i] = cones[i];
            else if (cones[i] > Level[i]) Level[i] += (cones[i] - Level[i]) * 0.62f;
        }
        MakeFjords();
        River = new bool[Level.Length];
        High = new float[Level.Length];
        Ice = new float[Level.Length];
        MakeWind();
        // On a huge globe one dot is wider than any river
        if (around / (double)Width <= 9)
        {
            MakeGlaciers();
            var before = (float[])Level.Clone();
            var rain = RainFlow();
            MakeRivers(rain);
            MakeHighWater(before, rain);
        }
        MakeZones();
    }

    /// <summary>Rivers are far apart on a huge globe, so the land between them gets higher there than the world has room for.</summary>
    void FitBelowTheSky()
    {
        const float Knee = 106, Left = 17;
        var some = new List<float>();
        for (int i = 0; i < Level.Length; i += 7) if (!sea[i]) some.Add(Level[i]);
        if (some.Count == 0) return;
        some.Sort();
        float most = some[(int)(some.Count * 0.996)] * (float)tall, scale = Math.Min(1.25f, 112 / Math.Max(1, most));
        for (int i = 0; i < Level.Length; i++)
        {
            float high = Level[i] * scale;
            // Valleys and plains get lower and the highest mountains don't, so that they stand out more
            high *= 0.62f + 0.38f * Math.Min(1, high / 112);
            Level[i] = high <= Knee ? high : Knee + Left * (1 - MathF.Exp((Knee - high) / Left));
        }
    }

    /// <summary>Ice once made the valleys near a cold and steep coast so deep that the sea came in.</summary>
    void MakeFjords()
    {
        int w = Width, h = Height;
        double dot = around / (double)w;
        var inlet = new List<int>();
        var wet = new bool[w * h];
        // From the sea up, so a valley only fills when the one it ends in did
        for (int k = 0; k < count; k++)
        {
            int i = order[k], next = to[i];
            if (sea[i] || next < 0 || !sea[next] && !wet[next] || cones[i] > 0) continue;
            int y = i / w;
            double cold = Math.Abs(1 - 2 * (y + 0.5) / h), fits = Math.Clamp((cold - 0.44) / 0.07, 0, 1);
            if (fits <= 0 || Level[i] > 30 * fits || Flow[i] < 45 * dot * dot) continue;
            // Only between mountains
            int x = i % w, reach = Math.Max(3, (int)(70 / dot));
            float highest = 0;
            for (int d = 0; d < 8; d++) highest = Math.Max(highest, Level[Math.Clamp(y + Dy[d] * reach, 0, h - 1) * w + (x + Dx[d] * reach + w) % w]);
            if (highest < 24 * tall) continue;
            wet[i] = true;
            inlet.Add(i);
        }
        int wide = Math.Clamp((int)Math.Round(9 / dot), 0, 3);
        foreach (int i in inlet)
        {
            for (int dy = -wide; dy <= wide; dy++)
            {
                for (int dx = -wide; dx <= wide; dx++)
                {
                    int y = Math.Clamp(i / w + dy, 0, h - 1), j = y * w + (i % w + dx + w) % w;
                    if (dx * dx + dy * dy > wide * wide + 1 || Level[j] > 48) continue;
                    if (!sea[j]) depth[j] = 0;
                    (sea[j], cones[j]) = (true, 0);
                    depth[j] = Math.Max(depth[j], (float)(0.5 - 0.08 * Math.Sqrt(dx * dx + dy * dy)));
                }
            }
        }
    }

    void MakeRivers(float[] rain)
    {
        int w = Width, h = Height;
        const double Wide = 90_000, Low = 2.6;
        var mouths = new List<int>();
        for (int k = 0; k < count; k++)
        {
            int i = order[k];
            if (sea[i] || cones[i] > 0 || Ice[i] > 0 || Flow[i] < Wide && rain[i] < Stream || Level[i] > Low) continue;
            River[i] = true;
            if (to[i] >= 0 && sea[to[i]] && Flow[i] > 330_000) mouths.Add(i);
            int x = i % w, y = i / w;
            for (int d = 0; d < 8; d++)
            {
                int ny = y + Dy[d];
                if (ny < 0 || ny >= h) continue;
                int j = ny * w + (x + Dx[d] + w) % w;
                // Low banks, so that the water isn't in a ditch
                if (!sea[j]) Level[j] = Math.Min(Level[j], 3);
                // Big rivers are wider
                if (Flow[i] > Wide * 4 && d % 2 == 0 && d < 4 && !sea[j] && cones[j] <= 0) River[j] = true;
            }
        }
        foreach (int mouth in mouths) MakeDelta(mouth);
    }

    /// <summary>A big river brings so much sand that it makes new land in the sea, and finds several ways through it.</summary>
    void MakeDelta(int mouth)
    {
        int w = Width, h = Height, mx = mouth % w, my = mouth / w;
        double dot = around / (double)w, radius = Math.Clamp(Math.Sqrt(Flow[mouth]) * 0.17, 60, 170);
        // Away from the land around it
        double outX = 0, outY = 0;
        int look = (int)(radius / dot / 2);
        for (int dy = -look; dy <= look; dy++)
        {
            for (int dx = -look; dx <= look; dx++)
            {
                if (sea[Math.Clamp(my + dy, 0, h - 1) * w + (mx + dx + w) % w]) (outX, outY) = (outX + dx, outY + dy);
            }
        }
        double length = Math.Sqrt(outX * outX + outY * outY);
        if (length < 1) return;
        double middle = Math.Atan2(outY, outX), narrow = Narrow(1 - 2 * (my + 0.5) / h);
        int reach = (int)(radius / dot) + 2, side = (int)(reach / narrow);
        for (int dy = -reach; dy <= reach; dy++)
        {
            for (int dx = -side; dx <= side; dx++)
            {
                int y = my + dy, x = (mx + dx + w) % w;
                if (y < 0 || y >= h) continue;
                int i = y * w + x;
                double ex = dx * dot * narrow, ey = dy * dot, far = Math.Sqrt(ex * ex + ey * ey), angle = Math.Atan2(ey, ex) - middle;
                angle -= Math.Round(angle / (2 * Math.PI)) * 2 * Math.PI;
                var p = Ball((x + 0.5) / w, 1 - 2 * (y + 0.5) / h);
                double bend = around / (2 * Math.PI) / 45, wave = Noise(p.X * bend, p.Y * bend, p.Z * bend, seed + 950);
                if (!sea[i] || Math.Abs(angle) > 1.35) continue;
                double edge = radius * (0.62 + 0.38 * Math.Cos(angle)) * (1 + 0.28 * wave);
                if (far > edge)
                {
                    depth[i] = Math.Min(depth[i], (float)(0.02 + (far - edge) / radius * 0.4));
                    continue;
                }
                // Five ways to the sea that swing a little
                double way = angle / 0.55 + wave * 0.55 * Math.Min(1, far / 40), off = Math.Abs(way - Math.Round(way)) * 0.55 * far;
                sea[i] = false;
                Level[i] = (float)(1.3 + 1.2 * (1 - far / edge));
                if (off < 4.2 || far < 7) River[i] = true;
            }
        }
    }

    // ---- Ice ----

    /// <summary>
    /// Snow that never melts turns into ice, and the ice slides down the valleys until it is so warm that it melts as fast as it comes.
    /// </summary>
    void MakeGlaciers()
    {
        int w = Width, h = Height;
        double cell = around / (double)w;
        var ice = new float[w * h];
        // From the mountains down
        for (int k = count - 1; k >= 0; k--)
        {
            int i = order[k], y = i / w;
            if (sea[i]) continue;
            double latitude = 1 - 2 * (y + 0.5) / h, snow = (GlobeLook.Temperature(latitude, 1) + 3.5) * 6.375;
            // Close to the edge of a pole there is only sea
            if (snow > 150 || cones[i] > 0) { ice[i] = 0; continue; }
            double grows = Math.Clamp((Level[i] - snow) / 14, -5, 1);
            ice[i] = (float)Math.Max(0, ice[i] + cell * cell * Narrow(latitude) * grows);
            if (to[i] >= 0) ice[to[i]] += ice[i];
        }
        var top = new float[w * h];
        for (int i = 0; i < ice.Length; i++)
        {
            if (sea[i] || ice[i] < 1_800) continue;
            float surface = (float)(Level[i] + 4 + Math.Min(15, Math.Sqrt(ice[i]) * 0.075));
            int x = i % w, y = i / w, reach = Math.Clamp((int)(Math.Sqrt(ice[i]) * 0.16 / cell), 1, 8);
            for (int dy = -reach; dy <= reach; dy++)
            {
                for (int dx = -reach; dx <= reach; dx++)
                {
                    int j = Math.Clamp(y + dy, 0, h - 1) * w + (x + dx + w) % w;
                    double far = Math.Sqrt(dx * dx + dy * dy);
                    if (sea[j] || far > reach + 0.5) continue;
                    // A bit lower at the sides
                    float here = (float)(surface - far * cell * 0.09);
                    if (here > Level[j] + 0.6f) top[j] = Math.Max(top[j], here);
                }
            }
        }
        for (int round = 0; round < 3; round++)
        {
            var from = (float[])top.Clone();
            for (int y = 1; y < h - 1; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (from[i] <= 0) continue;
                    float sum = from[i] * 2;
                    int n = 2;
                    for (int d = 0; d < 8; d++)
                    {
                        float there = from[(y + Dy[d]) * w + (x + Dx[d] + w) % w];
                        if (there > 0) (sum, n) = (sum + there, n + 1);
                    }
                    top[i] = sum / n;
                }
            }
        }
        for (int i = 0; i < top.Length; i++)
        {
            float thick = Math.Min(25, top[i] - Level[i]);
            if (top[i] <= 0 || thick < 0.6f) continue;
            Ice[i] = thick;
            Level[i] += thick;
        }
    }

    // ---- Water above the sea ----

    /// <summary>How much rain a place needs from the land above it to have a stream, in square blocks.</summary>
    const double Stream = 7_000;

    /// <summary>How much rain runs through each dot. In a dry place a river only gets smaller, it doesn't start there.</summary>
    float[] RainFlow()
    {
        var rain = new float[Level.Length];
        double across = Width / (double)ZoneWidth, cell = around / (double)Width;
        Parallel.For(0, Height, y =>
        {
            double latitude = 1 - 2 * (y + 0.5) / Height, size = cell * cell * Narrow(latitude);
            for (int x = 0; x < Width; x++)
            {
                double damp = Math.Clamp(wind[(int)(y / across) * ZoneWidth + (int)(x / across)], 0, 1);
                rain[y * Width + x] = (float)(size * Math.Clamp((Planet.Rain(latitude, 0.5, damp) - 0.14) / 0.4, 0.03, 1.3));
            }
        });
        for (int k = count - 1; k >= 0; k--) { int i = order[k]; if (to[i] >= 0) rain[to[i]] += rain[i]; }
        return rain;
    }

    /// <summary>
    /// Rivers from the mountains, and lakes in their valleys. Water stands still in this game, so a river is a row of long pools, each a
    /// bit lower than the one before it, with a waterfall in between.
    /// </summary>
    void MakeHighWater(float[] ground, float[] rain)
    {
        int w = Width, h = Height;
        var stream = new bool[w * h];
        // From the sea up, so that every stream gets to the sea
        for (int k = 0; k < count; k++)
        {
            int i = order[k], next = to[i];
            if (sea[i] || River[i] || Ice[i] > 0 || next < 0 || rain[i] < Stream) continue;
            stream[i] = (sea[next] || River[next] || stream[next]) && !NearCrater(i);
        }
        var lake = MakeLakes(ground, rain, stream);
        for (int k = 0; k < count; k++)
        {
            int i = order[k], next = to[i];
            if (lake[i] > 0) { High[i] = lake[i]; continue; }
            if (!stream[i]) continue;
            float below = High[next];
            var p = Ball((i % w + 0.5) / w, 1 - 2 * (i / w + 0.5) / h);
            double bend = around / (2 * Math.PI) / 260, wild = Noise(p.X * bend, p.Y * bend, p.Z * bend, seed + 1200);
            // Mostly small steps, and here and there one high waterfall at the end of a gorge
            double step = below <= 0 ? 2.6 : wild > -0.04 ? 5 + 34 * Math.Min(0.4, wild + 0.04) : 2.2;
            if (ground[i] - below > step) High[i] = Math.Max(below, ground[i] - 0.6f);
            else if (below > 0) High[i] = below;
            else River[i] = true;
        }
        // Big ones are wider
        for (int k = count - 1; k >= 0; k--)
        {
            int i = order[k], x = i % w, y = i / w;
            if (!stream[i] || lake[i] > 0 || rain[i] < Stream * 4) continue;
            foreach (int d in (ReadOnlySpan<int>)[0, 2])
            {
                int ny = y + Dy[d];
                if (ny >= h) continue;
                int j = ny * w + (x + Dx[d]) % w;
                if (sea[j] || River[j] || High[j] > 0 || lake[j] < 0 || NearCrater(j)) continue;
                if (High[i] > 0) High[j] = High[i];
                else River[j] = true;
            }
        }
        for (int i = 0; i < High.Length; i++)
        {
            if (High[i] <= 0) continue;
            if (lake[i] <= 0) Level[i] = High[i];
            else Level[i] = Math.Min(ground[i], High[i] - 1);
        }
        // Banks that hold the water in, and aren't a wall
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (sea[i] || River[i] || High[i] > 0) continue;
                float least = 0, most = 9999;
                for (int d = 0; d < 8; d++)
                {
                    float high = High[(y + Dy[d]) * w + (x + Dx[d] + w) % w];
                    if (high > 0) (least, most) = (Math.Max(least, high), Math.Min(most, high));
                }
                if (least > 0) Level[i] = Math.Max(least + 0.7f, Math.Min(Level[i], most + 5 + 0.35f * Math.Max(0, Level[i] - most - 5)));
            }
        }
    }

    bool NearCrater(int i)
    {
        if (cones[i] <= 0) return false;
        double x = (i % Width + 0.5) / Width, latitude = 1 - 2 * (i / Width + 0.5) / Height;
        foreach (var one in Volcanoes) if (one.High > 0 && Away(x, latitude, one.Around, one.Latitude) < Math.Max(one.Crater * 2.4, one.Active ? one.Radius * 0.6 : 0)) return true;
        return false;
    }

    /// <summary>
    /// Now and then a landslide or old ice left a bank across a valley, and the water behind it became a lake. For each dot how high its
    /// lake is, 0 without, and below 0 on the bank.
    /// </summary>
    float[] MakeLakes(float[] ground, float[] rain, bool[] stream)
    {
        int w = Width, h = Height;
        double cell = around / (double)w;
        var lake = new float[w * h];
        var places = new List<int>();
        double land = 0;
        for (int i = 0; i < ground.Length; i++)
        {
            if (sea[i]) continue;
            land += cell * cell * Narrow(1 - 2 * (i / w + 0.5) / h);
            if (!River[i] && Ice[i] <= 0 && rain[i] > Stream * 0.4 && ground[i] is > 6 and < 95 && Chance(i % w, i / w, seed + 1300) < 0.5) places.Add(i);
        }
        places.Sort((a, b) => Chance(a % w, a / w, seed + 1301).CompareTo(Chance(b % w, b / w, seed + 1301)));
        int wanted = (int)(land / 180_000), made = 0;
        var part = new List<int>();
        var inside = new HashSet<int>();
        var bank = new HashSet<int>();
        foreach (int end in places)
        {
            if (made >= wanted) break;
            if (lake[end] != 0) continue;
            double deep = 4 + 9 * Chance(end % w, end / w, seed + 1302);
            float top = (float)(ground[end] + deep);
            if (top > 105) continue;
            part.Clear();
            inside.Clear();
            bank.Clear();
            part.Add(end);
            inside.Add(end);
            double size = 0;
            bool good = true;
            for (int k = 0; k < part.Count && good; k++)
            {
                int i = part[k], x = i % w, y = i / w;
                double latitude = 1 - 2 * (y + 0.5) / h;
                size += cell * cell * Narrow(latitude);
                if (y < 2 || y > h - 3 || size > 160_000 || lake[i] != 0 || Ice[i] > 0 || NearCrater(i) || Math.Abs(Math.Abs(latitude) - Globe.LidLatitude) < 0.02) good = false;
                for (int d = 0; d < 8 && good; d++)
                {
                    int j = (y + Dy[d]) * w + (x + Dx[d] + w) % w;
                    if (inside.Contains(j) || ground[j] >= top) continue;
                    if (to[j] == i) { inside.Add(j); part.Add(j); }
                    else bank.Add(j);
                }
            }
            if (!good || size < 900) continue;
            bank.ExceptWith(inside);
            bank.Remove(to[end]);
            foreach (int j in bank) if (sea[j] || River[j] || stream[j] || lake[j] != 0) good = false;
            if (!good || lake[to[end]] != 0 || bank.Count * cell > 56 + Math.Sqrt(size) * 1.1) continue;
            foreach (int i in part) lake[i] = top;
            foreach (int j in bank)
            {
                lake[j] = -1;
                Level[j] = ground[j] = Math.Max(ground[j], top + 1.5f);
            }
            made++;
        }
        Lakes = made;
        return lake;
    }

    public int Lakes { get; private set; }

    /// <summary>
    /// The wind takes water from the sea and drops it where the land goes up, so behind mountains it is dry. Near the equator and the
    /// poles it blows from the east, and in between from the west.
    /// </summary>
    void MakeWind()
    {
        const int W = ZoneWidth, H = W / 2;
        var high = new float[W * H];
        var land = new float[W * H];
        double across = Width / (double)W;
        Parallel.For(0, H, y =>
        {
            for (int x = 0; x < W; x++)
            {
                int n = 0, top = (int)(y * across), left = (int)(x * across), end = Math.Max(top + 1, (int)((y + 1) * across)), right = Math.Max(left + 1, (int)((x + 1) * across));
                for (int row = top; row < end; row++)
                {
                    for (int column = left; column < right; column++, n++)
                    {
                        int i = row * Width + column;
                        if (sea[i]) continue;
                        land[y * W + x]++;
                        high[y * W + x] += Level[i];
                    }
                }
                land[y * W + x] /= n;
                high[y * W + x] /= n;
            }
        });
        var wet = new double[W * H];
        Parallel.For(0, H, y =>
        {
            double degrees = Math.Abs(1 - 2 * (y + 0.5) / H) * 90;
            int step = degrees is > 30 and < 62 ? 1 : -1;
            double air = 0.7, part = 512.0 / W / Narrow(degrees / 90);
            for (int k = 0; k < W * 2; k++)
            {
                int x = ((step > 0 ? k : -k) % W + W) % W, i = y * W + x, before = y * W + (x - step + W) % W;
                double up = Math.Max(0, high[i] - high[before]) / tall;
                air += (1 - air) * 0.09 * (1 - land[i]);
                double falls = air * (0.012 * land[i] + 0.022 * up);
                air = Math.Max(0.02, air - falls);
                wet[i] = 0.75 * air + 9 * falls;
            }
        });
        // The wind doesn't blow in lines as straight as that
        for (int round = 0; round < 4; round++)
        {
            var from = (double[])wet.Clone();
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    double sum = 0;
                    for (int dy = -2; dy <= 2; dy++) for (int dx = -1; dx <= 1; dx++) sum += from[Math.Clamp(y + dy, 0, H - 1) * W + (x + dx + W) % W];
                    wet[y * W + x] = sum / 15;
                }
            });
        }
        // Real weather has more to it than wind and mountains: large areas that are wetter or drier than the rest of their belt
        double often = Math.Clamp(around / 6000.0, 1, 3);
        Parallel.For(0, H, y =>
        {
            for (int x = 0; x < W; x++)
            {
                var p = Ball((x + 0.5) / W, 1 - 2 * (y + 0.5) / H);
                wet[y * W + x] = Math.Clamp(wet[y * W + x] + 0.42 * Layers(p.X * often, p.Y * often, p.Z * often, seed + 1200, 3), 0, 1);
            }
        });
        wind = wet;
    }

    /// <summary>From 0 to 1: how much water the wind brings.</summary>
    double[] wind;

    void MakeZones()
    {
        const int W = ZoneWidth, H = W / 2;
        double across = Width / (double)W;
        var wet = wind;
        var rivers = new bool[W * H];
        for (int i = 0; i < River.Length; i++) if (River[i]) rivers[(int)(i / Width / across) * W + (int)(i % Width / across)] = true;
        (Wet, Steps, Dunes, Cliffs) = (new byte[W * H], new byte[W * H], new byte[W * H], new byte[W * H]);
        Parallel.For(0, H, y =>
        {
            double latitude = 1 - 2 * (y + 0.5) / H, warm = Math.Clamp((0.5 - Math.Abs(latitude)) / 0.08, 0, 1), hot = Math.Clamp((0.42 - Math.Abs(latitude)) / 0.06, 0, 1);
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                var p = Ball((x + 0.5) / W, latitude);
                double damp = Math.Clamp(wet[i], 0, 1), rain = Planet.Rain(latitude, 0.5, damp), dry = Math.Clamp((0.34 - rain) / 0.12, 0, 1);
                double patch = Layers(p.X * 6, p.Y * 6, p.Z * 6, seed + 1000, 3), coast = Layers(p.X * 5, p.Y * 5, p.Z * 5, seed + 1100, 2);
                Wet[i] = (byte)(damp * 255);
                Steps[i] = (byte)(255 * dry * warm * Math.Clamp(patch * 5 + 0.7, 0, 1));
                Dunes[i] = (byte)(255 * dry * hot * Math.Clamp(-patch * 5 + 0.2, 0, 1));
                Cliffs[i] = rivers[i] ? (byte)0 : (byte)(255 * Math.Clamp(coast * 5 - 0.1, 0, 1));
            }
        });
    }

    static (double X, double Y, double Z) Ball(double around, double latitude)
    {
        double a = around * 2 * Math.PI, up = latitude * Math.PI / 2, wide = Math.Cos(up);
        return (Math.Cos(a) * wide, Math.Sin(up), Math.Sin(a) * wide);
    }

    /// <summary>The same land with more dots.</summary>
    void Finer(int width)
    {
        var (old, oldW, oldH) = (Level, Width, Height);
        (Width, Height) = (width, width / 2);
        Plan();
        Level = new float[Width * Height];
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = y * Width + x;
                float rough = (float)Chance(x, y, seed + 9 + width) * (around / (float)Width) * 0.12f;
                if (old == null) { Level[i] = sea[i] ? 0 : 1 + rough; continue; }
                double sx = (x + 0.5) / 2 - 0.5, sy = Math.Clamp((y + 0.5) / 2 - 0.5, 0, oldH - 1);
                int cx = (int)Math.Floor(sx), cy = (int)sy, ny = Math.Min(oldH - 1, cy + 1), lx = (cx + oldW) % oldW, rx = (cx + 1) % oldW;
                double fx = sx - cx, fy = sy - cy;
                double v = (old[cy * oldW + lx] * (1 - fx) + old[cy * oldW + rx] * fx) * (1 - fy) + (old[ny * oldW + lx] * (1 - fx) + old[ny * oldW + rx] * fx) * fy;
                Level[i] = sea[i] ? 0 : (float)Math.Max(0.3, v) + rough;
            }
        }
    }

    // ---- Rain and rivers ----

    /// <summary>For each dot the one its water runs to, and all dots from the sea up.</summary>
    int[] to, order;
    int count;

    static readonly int[] Dx = { 1, 1, 0, -1, -1, -1, 0, 1 }, Dy = { 0, 1, 1, 1, 0, -1, -1, -1 };

    void Wear(int rounds)
    {
        int w = Width, h = Height, n = w * h;
        float cell = around / (float)w;
        var far = new float[h * 8];
        var size = new float[h];
        for (int y = 0; y < h; y++)
        {
            float narrow = (float)Math.Max(0.08, Math.Cos((0.5 - (y + 0.5) / h) * Math.PI));
            size[y] = cell * cell * narrow;
            for (int d = 0; d < 8; d++) far[y * 8 + d] = cell * MathF.Sqrt(Dx[d] * Dx[d] * narrow * narrow + Dy[d] * Dy[d]);
        }
        (to, order) = (new int[n], new int[n]);
        var dist = new float[n];
        Flow = new float[n];
        // Slopes get less steep with distance, so mountains are as high on a globe of any size
        const double strength = 0.028;
        for (int round = 0; round < rounds; round++)
        {
            count = Downhill(to, dist, far, order);
            for (int i = 0; i < n; i++) Flow[i] = size[i / w];
            for (int k = count - 1; k >= 0; k--) { int i = order[k]; if (to[i] >= 0) Flow[to[i]] += Flow[i]; }
            const float Step = 60;
            for (int k = 0; k < count; k++)
            {
                int i = order[k];
                if (sea[i] || to[i] < 0) continue;
                float down = Level[to[i]], cut = (float)(strength * loose[i] * Math.Sqrt(Flow[i])) * Step / dist[i];
                float next = (Level[i] + uplift[i] * Step + cut * down) / (1 + cut);
                // Too steep for loose ground: it slides down
                Level[i] = Math.Max(down + 0.002f, Math.Min(next, down + dist[i] * 1.1f));
            }
            Creep(cell);
        }
    }

    /// <summary>Slopes get rounder by themselves, most of all away from water.</summary>
    void Creep(float cell)
    {
        int w = Width, h = Height;
        var from = Level;
        var next = new float[from.Length];
        float part = Math.Min(0.2f, 1.2f / (cell * cell));
        Parallel.For(0, h, y =>
        {
            int up = Math.Max(0, y - 1) * w, down = Math.Min(h - 1, y + 1) * w;
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                next[i] = sea[i] ? 0 : from[i] + part * (from[y * w + (x + 1) % w] + from[y * w + (x + w - 1) % w] + from[up + x] + from[down + x] - 4 * from[i]);
            }
        });
        Level = next;
    }

    /// <summary>
    /// Where the water of every dot goes. It starts at the sea and always takes the lowest dot next to what it has, so a hollow without a
    /// way out drains over its lowest edge.
    /// </summary>
    int Downhill(int[] to, float[] dist, float[] far, int[] order)
    {
        int w = Width, h = Height, n = w * h, count = 0;
        var wait = new PriorityQueue<int, float>(n / 8);
        var full = new float[n];
        var seen = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (!sea[i]) continue;
            seen[i] = true;
            to[i] = -1;
            order[count++] = i;
            int x = i % w, y = i / w;
            for (int d = 0; d < 8; d++)
            {
                int ny = y + Dy[d];
                if (ny < 0 || ny >= h || sea[ny * w + (x + Dx[d] + w) % w]) continue;
                wait.Enqueue(i, 0);
                break;
            }
        }
        while (wait.TryDequeue(out int i, out float level))
        {
            int x = i % w, y = i / w;
            if (!sea[i])
            {
                order[count++] = i;
                // The steepest way down among those that are lower already
                float best = 0;
                for (int d = 0; d < 8; d++)
                {
                    int ny = y + Dy[d];
                    if (ny < 0 || ny >= h) continue;
                    int j = ny * w + (x + Dx[d] + w) % w;
                    if (!seen[j] || full[j] >= level) continue;
                    float steep = (level - full[j]) / far[y * 8 + d];
                    if (steep > best) (best, to[i], dist[i]) = (steep, j, far[y * 8 + d]);
                }
            }
            for (int d = 0; d < 8; d++)
            {
                int ny = y + Dy[d];
                if (ny < 0 || ny >= h) continue;
                int j = ny * w + (x + Dx[d] + w) % w;
                if (seen[j]) continue;
                seen[j] = true;
                full[j] = Math.Max(Level[j], level + 0.0005f);
                (to[j], dist[j]) = (i, far[y * 8 + d]);
                wait.Enqueue(j, full[j]);
            }
        }
        return count;
    }

    public bool IsSea(int i) => sea[i];

    /// <summary>In blocks, below the water.</summary>
    public double SeaDepth(int i) => 3 + 42 * Math.Min(1, depth[i] * 1.5);
}

/// <summary>A mountain with a crater, or a ring of coral when High is 0.</summary>
/// <param name="Radius">In blocks, like the others.</param>
/// <param name="Active">With lava in it.</param>
public readonly record struct Volcano(double Around, double Latitude, float Radius, float High, float Crater, bool Active);
