using System;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>
/// Where water stands above the sea on the mod's own land: lakes in the mountains, and rivers that are a row of long pools with a
/// waterfall wherever one is lower than the one before it.
/// </summary>
public sealed class PlanetWater
{
    /// <summary>What a place has to do with that water. All in blocks above the sea.</summary>
    /// <param name="Wet">Whether it is under water.</param>
    /// <param name="Level">How high the water stands, or for a dry place next to it how high the ground has to be at least.</param>
    /// <param name="Ground">When wet the highest the bottom can be. Otherwise the highest the bank can be.</param>
    public readonly record struct Spot(bool Wet, int Level, double Ground)
    {
        public bool IsNone => !Wet && Level == 0;

        public double Shape(double ground) => IsNone ? ground : Wet ? Math.Min(ground, Ground) : Math.Max(Level, Math.Min(ground, Ground));
    }

    /// <summary>How much of what is around a place has to be water before it is water too.</summary>
    const double Shore = 0.3;

    readonly int width, height;
    /// <summary>As in the map of the planet itself. 0 without water, and -1 for the sea and rivers as low as the sea.</summary>
    readonly short[] high;
    /// <summary>The same in blocks, for a world of one height.</summary>
    volatile Blocks blocks;

    record Blocks(int Room, short[] Levels);

    PlanetWater(int width, int height, short[] high) => (this.width, this.height, this.high) = (width, height, high);

    /// <returns>Null when there is none.</returns>
    public static PlanetWater From(int width, int height, short[] high, short[] level)
    {
        bool any = false;
        var all = new short[high.Length];
        for (int i = 0; i < all.Length; i++)
        {
            any |= high[i] > 0;
            all[i] = high[i] > 0 ? high[i] : level[i] <= 0 ? (short)-1 : (short)0;
        }
        return any ? new PlanetWater(width, height, all) : null;
    }

    public bool IsWater(int i) => high[i] > 0;

    public short[] Levels => Array.ConvertAll(high, one => Math.Max(one, (short)0));

    short[] For(Planet planet, int room)
    {
        var known = blocks;
        if (known?.Room == room) return known.Levels;
        var levels = new short[high.Length];
        for (int i = 0; i < levels.Length; i++) levels[i] = high[i] <= 0 ? high[i] : (short)Math.Max(1, Math.Floor(planet.OfLevel(high[i], room)));
        blocks = new Blocks(room, levels);
        return levels;
    }

    /// <summary>From 0 to 1: how much of a place on a picture of the planet is this water.</summary>
    public double Part(double around, double latitude)
    {
        double sum = 0;
        double x = around * width, y = (1 - latitude) / 2 * height;
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        double fx = x - column, fy = y - row;
        for (int i = 0; i < 9; i++)
        {
            if (high[GameMath.Clamp(row + i / 3 - 1, 0, height - 1) * width + GameMath.Mod(column + i % 3 - 1, width)] > 0) sum += Weight(fx, i % 3) * Weight(fy, i / 3);
        }
        return sum;
    }

    /// <param name="reach">In parts of the way around.</param>
    public bool Near(double around, double latitude, double reach)
    {
        int column = (int)Math.Floor(around * width), row = (int)((1 - latitude) / 2 * height);
        int tall = (int)(reach * width) + 2, wide = Math.Min(width / 2 - 1, (int)(reach * width / Math.Max(0.05, Math.Cos(Math.Min(1, Math.Abs(latitude) + reach * 4) * Math.PI / 2))) + 2);
        for (int y = Math.Max(0, row - tall); y <= Math.Min(height - 1, row + tall); y++)
        {
            for (int x = column - wide; x <= column + wide; x++) if (high[y * width + GameMath.Mod(x, width)] > 0) return true;
        }
        return false;
    }

    static double Weight(double f, int i) => i switch { 0 => (1 - f) * (1 - f) / 2, 1 => 0.5 + f * (1 - f), _ => f * f / 2 };

    public Spot At(Planet planet, double around, double latitude, int room)
    {
        double x = around * width, y = (1 - latitude) / 2 * height;
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        double fx = x - column, fy = y - row;
        Span<int> level = stackalloc int[9];
        Span<double> share = stackalloc double[9];
        bool any = false;
        var levels = For(planet, room);
        for (int i = 0; i < 9; i++)
        {
            level[i] = levels[GameMath.Clamp(row + i / 3 - 1, 0, height - 1) * width + GameMath.Mod(column + i % 3 - 1, width)];
            any |= level[i] > 0;
        }
        if (!any) return default;
        double all = 0, most = 0;
        int highest = 0, best = 0;
        for (int i = 0; i < 9; i++)
        {
            if (level[i] == 0) continue;
            double weight = Weight(fx, i % 3) * Weight(fy, i / 3);
            all += weight;
            if (weight > 0.002) highest = Math.Max(highest, level[i]);
            for (int k = 0; k < 9; k++) if (level[k] == level[i]) share[k] += weight;
        }
        for (int i = 0; i < 9; i++) if (level[i] != 0 && share[i] > most) (most, best) = (share[i], level[i]);
        if (all < Shore)
        {
            if (highest <= 0) return default;
            double off = 1 - all / Shore;
            return new Spot(false, highest, Math.Max(best, 0) + 1 + 26 * off * Math.Sqrt(off));
        }
        best = Math.Max(best, 0);
        return new Spot(true, best, best - 1.6 - 2.6 * (all - Shore) / (1 - Shore));
    }
}

/// <summary>
/// Fills those lakes and rivers. It runs after the caves, which could let the water out, and before soil and sand are put on the ground.
/// </summary>
public class HighWater : ModSystem
{
    protected ICoreServerAPI sapi;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // GenCaves is 0.3, GenBlockLayers is 0.4
    public override double ExecuteOrder() => 0.35;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (Planet.Current?.HasHighWater != true) return;
        api.Event.ChunkColumnGeneration(OnColumn, EnumWorldGenPass.Terrain, "standard");
    }

    protected const int Wide = 34;

    /// <summary>For each column and one more on all sides: how high the water stands, 0 at the sea, or -1 when it is dry.</summary>
    [ThreadStatic] static int[] levels;

    /// <summary>Looks where there is water. False when there is none above the sea.</summary>
    protected static bool Look(IChunkColumnGenerateRequest request, out int[] found)
    {
        found = levels ??= new int[Wide * Wide];
        int cx = request.ChunkX, cz = request.ChunkZ, baseX = cx * 32, baseZ = cz * 32;
        if (Globe.IsCopyChunk(cx, cz) || Planet.Current is not { HasHighWater: true } planet) return false;
        if (!planet.HighWaterNear(baseX + 16, baseZ + 16)) return false;
        int seaLevel = TerraGenConfig.seaLevel, room = request.Chunks.Length * 32 - seaLevel;
        var ground = request.Chunks[0].MapChunk.WorldGenTerrainHeightMap;
        bool any = false;
        for (int i = 0; i < found.Length; i++)
        {
            int x = i % Wide - 1, z = i / Wide - 1;
            var spot = planet.WaterAt(baseX + x + 0.5, baseZ + z + 0.5, room);
            found[i] = spot.Wet ? spot.Level : -1;
            if (!spot.Wet && x is >= 0 and < 32 && z is >= 0 and < 32 && ground[z * 32 + x] < seaLevel - 1) found[i] = 0;
            any |= found[i] > 0;
        }
        return any;
    }

    /// <summary>The highest water right next to a column, and where that is.</summary>
    protected static int Beside(int[] levels, int at, out int side)
    {
        int most = -1;
        side = 0;
        for (int i = 0; i < 4; i++)
        {
            int there = levels[at + Sides[i]];
            if (there > most) (most, side) = (there, i);
        }
        return most;
    }

    /// <summary>North, east, south and west.</summary>
    static readonly int[] Sides = { -Wide, 1, Wide, -1 };

    void OnColumn(IChunkColumnGenerateRequest request)
    {
        if (!Look(request, out var levels)) return;
        var chunks = request.Chunks;
        var map = chunks[0].MapChunk;
        var blocks = GlobalConfig.GetInstance(sapi);
        int seaLevel = TerraGenConfig.seaLevel, height = chunks.Length * 32, size = sapi.WorldManager.RegionSize;
        var climate = map.MapRegion.ClimateMap;
        int highest = 0;
        for (int column = 0; column < 1024; column++)
        {
            int at = (column / 32 + 1) * Wide + column % 32 + 1, level = levels[at], ground = map.WorldGenTerrainHeightMap[column];
            if (level <= 0)
            {
                // The bank has to be as high as the water next to it, and without holes. Over lower water it is a waterfall.
                int beside = Beside(levels, at, out _);
                if (level == 0 || beside <= 0) continue;
                int least = Math.Min(height - 2, seaLevel - 1 + beside), up = Math.Max(least, ground);
                Fill(chunks, column, least - 6, up, blocks.defaultRockId);
                if (up <= ground) continue;
                map.WorldGenTerrainHeightMap[column] = map.RainHeightMap[column] = (ushort)up;
                highest = Math.Max(highest, up);
                continue;
            }
            int top = Math.Min(height - 2, seaLevel - 1 + level), bottom = Math.Min(ground, top - 1);
            Fill(chunks, column, bottom - 4, bottom, blocks.defaultRockId);
            double x = request.ChunkX * 32 + column % 32, z = request.ChunkZ * 32 + column / 32;
            int warm = climate.GetUnpaddedColorLerped((float)GameMath.Mod(x, size) / size * climate.InnerSize, (float)GameMath.Mod(z, size) / size * climate.InnerSize) >> 16 & 255;
            bool frozen = Climate.GetScaledAdjustedTemperatureFloat(warm, level) < TerraGenConfig.WaterFreezingTempOnGen;
            for (int y = bottom + 1; y <= Math.Max(top, ground); y++)
            {
                var data = chunks[y / 32].Data;
                int index = y % 32 * 1024 + column;
                data[index] = 0;
                data.SetFluid(index, y > top ? 0 : y == top && frozen ? blocks.lakeIceBlockId : blocks.waterBlockId);
            }
            map.WorldGenTerrainHeightMap[column] = (ushort)bottom;
            map.RainHeightMap[column] = (ushort)top;
            highest = Math.Max(highest, top);
        }
        map.YMax = Math.Max(map.YMax, (ushort)highest);
    }

    /// <summary>Closes holes with the rock that is there.</summary>
    static void Fill(IServerChunk[] chunks, int column, int from, int to, int rock)
    {
        for (int y = Math.Max(1, from); y <= to; y++)
        {
            var data = chunks[y / 32].Data;
            int index = y % 32 * 1024 + column, here = data[index];
            if (here != 0) rock = here;
            else
            {
                data[index] = rock;
                data.SetFluid(index, 0);
            }
        }
    }
}

/// <summary>Lets the water fall from one pool into the next. Runs after the game has put soil on the ground, or it would think that is rock.</summary>
public class Waterfalls : HighWater
{
    int[] over;
    int down;

    public override double ExecuteOrder() => 0.42;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (Planet.Current?.HasHighWater != true) return;
        api.Event.InitWorldGenerator(() =>
        {
            int Id(string code) => api.World.GetBlock(new AssetLocation(code))?.Id ?? 0;
            // It flows away from the side where it comes from
            over = new[] { Id("water-s-6"), Id("water-w-6"), Id("water-n-6"), Id("water-e-6") };
            down = Id("water-d-6");
        }, "standard");
        api.Event.ChunkColumnGeneration(OnColumn, EnumWorldGenPass.Terrain, "standard");
    }

    void OnColumn(IChunkColumnGenerateRequest request)
    {
        if (!Look(request, out var levels)) return;
        var chunks = request.Chunks;
        var map = chunks[0].MapChunk;
        int seaLevel = TerraGenConfig.seaLevel;
        for (int column = 0; column < 1024; column++)
        {
            int at = (column / 32 + 1) * Wide + column % 32 + 1, level = levels[at];
            if (level < 0) continue;
            int beside = Beside(levels, at, out int side);
            if (beside <= level) continue;
            int top = seaLevel - 1 + beside, from = Math.Max(seaLevel - 1 + level, map.WorldGenTerrainHeightMap[column]);
            for (int y = from + 1; y <= top; y++)
            {
                var data = chunks[y / 32].Data;
                int index = y % 32 * 1024 + column;
                if (data[index] == 0) data.SetFluid(index, y == top ? over[side] : down);
            }
        }
    }
}
