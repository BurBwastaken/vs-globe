using System;
using System.IO;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>The ground of a whole globe, measured at some places. It gets filled in from coarse to fine.</summary>
public class LandGrid
{
    public const int Width = 512, Height = 256;
    /// <summary>The first round measures one in every so many places, both ways.</summary>
    public const int Coarsest = 8;
    const int Version = 1;

    public readonly ushort[] Ground = new ushort[Width * Height];
    /// <summary>0 when it isn't measured yet, 1 for land and 2 for water.</summary>
    public readonly byte[] Kind = new byte[Width * Height];
    /// <summary>The way the game keeps them, from 0 to 255.</summary>
    public readonly byte[] Warm = new byte[Width * Height], Rain = new byte[Width * Height];
    public int SeaLevel, Top;
    /// <summary>From 0 to 1.</summary>
    public float Done;

    /// <summary>
    /// On a globe bigger than this a pixel of the picture is wider than hills and bays. One place then says nothing about the land around
    /// it, so measuring more of them only gives speckles.
    /// </summary>
    public const int Biggest = 600_000;

    /// <summary>What a new globe will look like, from what was measured there.</summary>
    /// <param name="before">To show where nothing is measured yet.</param>
    public LandPicture Picture(LandWish wish, LandPicture before, int room)
    {
        if (wish.Around <= Biggest) return new MeasuredLand(this, wish.Around, before);
        return Done < 1 ? null : new ExampleLand(wish.Around, wish.Seed, wish.Look, null, room, LandPicture.Usual, Flooding(wish));
    }

    /// <summary>
    /// Which part of the land really lies under water, for each block that the ground is pulled down for an ocean. The usual land of
    /// the game is only a guess for that, as other mods can shape land in their own way.
    /// </summary>
    public System.Func<double, double> Flooding(LandWish wish)
    {
        var plan = new SeaPlan(wish.Seed, wish.Around, wish.Look.Seas);
        var depths = plan.Depths(plan.LandCoverFor(wish.Look.Water));
        double[] wet = new double[86], count = new double[86];
        const double reach = 3;
        for (int i = 0; i < wet.Length; i++)
        {
            // Counts for a few places, for a depth that is hardly anywhere
            count[i] = 3;
            wet[i] = SeaPlan.Flooded(i + wish.Look.SeaLevel) * count[i];
        }
        for (int at = 0; at < Kind.Length; at += Apart(at / Width))
        {
            double latitude = 1 - 2 * (at / Width + 0.5) / Height;
            if (Kind[at] == 0 || Math.Abs(latitude) > Globe.LidLatitude - 0.04) continue;
            double depth = wish.Look.Water <= 0 ? 0 : plan.DepthAt(depths, (at % Width + 0.5) / Width, (1 - latitude / Globe.LidLatitude) / 2);
            for (int i = (int)Math.Max(0, depth - 3 * reach); i < Math.Min(wet.Length, depth + 3 * reach); i++)
            {
                double weight = Math.Exp(-(i - depth) * (i - depth) / (2 * reach * reach));
                count[i] += weight;
                if (Kind[at] == 2) wet[i] += weight;
            }
        }
        for (int i = 0; i < wet.Length; i++) wet[i] /= count[i];
        return depth => wet[(int)Math.Clamp(depth, 0, wet.Length - 1)];
    }

    /// <summary>Takes over what another helper has measured.</summary>
    public void Add(LandGrid other)
    {
        (SeaLevel, Top) = (other.SeaLevel, other.Top);
        Done += other.Done;
        for (int i = 0; i < Kind.Length; i++)
        {
            if (other.Kind[i] != 0) (Ground[i], Kind[i], Warm[i], Rain[i]) = (other.Ground[i], other.Kind[i], other.Warm[i], other.Rain[i]);
        }
    }

    /// <summary>Places on a row lie closer together near a pole, so there one is measured for so many.</summary>
    public static int Apart(int row)
    {
        double around = Math.Sin((row + 0.5) / Height * Math.PI);
        int apart = 1;
        while (apart < 32 && apart * 2 * around <= 1) apart *= 2;
        return apart;
    }

    public void Write(string path)
    {
        string temporary = path + ".new";
        using (var to = new BinaryWriter(File.Create(temporary)))
        {
            to.Write(Version);
            to.Write(SeaLevel);
            to.Write(Top);
            to.Write(Done);
            foreach (ushort height in Ground) to.Write(height);
            to.Write(Kind);
            to.Write(Warm);
            to.Write(Rain);
        }
        File.Move(temporary, path, true);
    }

    public static LandGrid Read(string path)
    {
        using var from = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        if (from.ReadInt32() != Version) throw new InvalidDataException("Not a land grid");
        var grid = new LandGrid { SeaLevel = from.ReadInt32(), Top = from.ReadInt32(), Done = from.ReadSingle() };
        for (int i = 0; i < grid.Ground.Length; i++) grid.Ground[i] = from.ReadUInt16();
        foreach (byte[] part in new[] { grid.Kind, grid.Warm, grid.Rain }) from.BaseStream.ReadExactly(part);
        return grid;
    }
}

/// <summary>What a new globe will look like, from the ground that the game and its mods really make there.</summary>
public class MeasuredLand : LandPicture
{
    /// <param name="before">To show where nothing is measured yet.</param>
    public MeasuredLand(LandGrid grid, int around, LandPicture before) : base(Usual)
    {
        const int w = LandGrid.Width, h = LandGrid.Height;
        float[] ground = new float[w * h], wet = new float[w * h], warm = new float[w * h], rain = new float[w * h];
        var known = new bool[w * h];
        for (int i = 0; i < known.Length; i++)
        {
            if (!(known[i] = grid.Kind[i] != 0)) continue;
            (ground[i], wet[i], warm[i], rain[i]) = (grid.Ground[i], grid.Kind[i] - 1, grid.Warm[i], grid.Rain[i]);
        }
        // Places in between that aren't measured yet get the average of what is around them
        for (int step = LandGrid.Coarsest / 2; step > 0; step /= 2)
        {
            for (int row = 0; row < h; row += step)
            {
                for (int column = 0; column < w; column += step)
                {
                    int at = row * w + column;
                    if (known[at]) continue;
                    float count = 0, sumGround = 0, sumWet = 0, sumWarm = 0, sumRain = 0;
                    for (int dy = -step; dy <= step; dy += step)
                    {
                        for (int dx = -step; dx <= step; dx += step)
                        {
                            int y = row + dy, x = (column + dx + w) % w, there = y * w + x;
                            // Not those that are only being filled in now
                            if (y < 0 || y >= h || !known[there] || grid.Kind[there] == 0 && (y % (step * 2) != 0 || x % (step * 2) != 0)) continue;
                            float weight = dx == 0 || dy == 0 ? 2 : 1;
                            count += weight;
                            sumGround += ground[there] * weight;
                            sumWet += wet[there] * weight;
                            sumWarm += warm[there] * weight;
                            sumRain += rain[there] * weight;
                        }
                    }
                    if (count == 0) continue;
                    known[at] = true;
                    (ground[at], wet[at], warm[at], rain[at]) = (sumGround / count, sumWet / count, sumWarm / count, sumRain / count);
                }
            }
        }

        // One that was measured for a few in a row would look like a step
        var smooth = new float[w];
        for (int row = 0; row < h; row++)
        {
            int apart = LandGrid.Apart(row);
            if (apart == 1) continue;
            for (int round = 0; round < 2; round++)
            {
                float sum = 0;
                for (int i = 0; i < apart; i++) sum += ground[row * w + i];
                for (int i = 0; i < w; i++)
                {
                    smooth[(i + apart / 2) % w] = sum / apart;
                    sum += ground[row * w + (i + apart) % w] - ground[row * w + i];
                }
                Array.Copy(smooth, 0, ground, row * w, w);
            }
        }

        // What counts as steep depends on how far apart the places are
        double high = Math.Max(1, grid.Top - grid.SeaLevel), steep = Math.Min(25, 2 + around / (double)w / 4);
        var waterInRow = new double[Height];
        Parallel.For(0, Height, row =>
        {
            float y = GameMath.Clamp((row + 0.5f) * h / Height - 0.5f, 0, h - 1.001f);
            int wetPixels = 0;
            for (int column = 0; column < Width; column++)
            {
                float x = (column + 0.5f) * w / Width - 0.5f;
                int left = (int)Math.Floor(x), top = (int)y;
                float right = x - left, down = y - top;
                int west = GameMath.Mod(left, w), east = GameMath.Mod(left + 1, w);
                int pixel = row * Width + column;
                if (!known[top * w + west] || !known[top * w + east] || !known[(top + 1) * w + west] || !known[(top + 1) * w + east])
                {
                    picture[pixel] = before?.picture[pixel] ?? 0;
                    if (before?.IsWater(pixel) == true) wetPixels++;
                    continue;
                }
                float Of(float[] map) => GameMath.BiLerp(map[top * w + west], map[top * w + east], map[(top + 1) * w + west], map[(top + 1) * w + east], right, down);
                float height = Of(ground);
                bool water = Of(wet) > 0.5f;
                if (water) wetPixels++;
                double temperature = Climate.GetScaledAdjustedTemperatureFloatClient((int)Of(warm), (int)height - grid.SeaLevel), hill = (height - grid.SeaLevel) / high;
                var color = !water ? Ground(temperature, Of(rain) / 255, hill, 0.42) : temperature < -8 ? (205, 222, 232) : (46, 92, 128);
                // Lit from the west
                double slope = Of(ground) - GameMath.Lerp(ground[top * w + GameMath.Mod(left - 1, w)], ground[(top + 1) * w + GameMath.Mod(left - 1, w)], down);
                double light = water ? 1 : 1 + 0.3 * Math.Tanh(slope / steep);
                picture[pixel] = GlobePicture.Rgb(Part(color.R * light), Part(color.G * light), Part(color.B * light));
            }
            waterInRow[row] = wetPixels / (double)Width * Math.Cos(Math.PI / 2 - (row + 0.5) / Height * Math.PI) * Math.PI / 2 / Height;
        });
        foreach (double part in waterInRow) Water += part;
    }
}
