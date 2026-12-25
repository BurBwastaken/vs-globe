using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>
/// Halls under the hills that are as big as a village, with a lake on the floor. Where the roof of one fell in there is a round hole in
/// the ground: a sinkhole.
/// </summary>
public sealed class BigCaves
{
    /// <summary>One hall. Heights are in blocks above the sea.</summary>
    /// <param name="Hole">How wide the hole in its roof is, or 0.</param>
    public sealed record Hall(double Around, double Latitude, double Wide, double Floor, double Roof, double Hole, double Water, int Seed);

    const int Square = 300;

    readonly Planet planet;
    readonly PlanetShapes shapes;
    readonly int seed, around, columns, rows;
    readonly ConcurrentDictionary<(int, int), Hall> known = new();
    readonly SimplexNoiseOctave wall = new(910), ground = new(911);

    public BigCaves(Planet planet, PlanetShapes shapes, int seed, int around)
    {
        (this.planet, this.shapes, this.seed, this.around) = (planet, shapes, seed, around);
        columns = Math.Max(2, around / Square);
        rows = Math.Max(1, (int)(around / 2.0 / Square));
    }

    double Chance(int column, int row, int which) => (uint)GameMath.MurmurHash3(column * 64 + which, seed, row) / 4294967296.0;

    /// <summary>For tests: all that there are. Only for small globes.</summary>
    public IEnumerable<Hall> All()
    {
        for (int row = 0; row < rows; row++) for (int column = 0; column < columns; column++) if (In(column, row) is { } one) yield return one;
    }

    Hall In(int column, int row)
    {
        column = GameMath.Mod(column, columns);
        if (row < 0 || row >= rows) return null;
        if (known.TryGetValue((column, row), out var one)) return one;
        if (known.Count > 20000) known.Clear();
        return known[(column, row)] = Chance(column, row, 0) > 0.6 ? null : Make(column, row, 0) ?? Make(column, row, 1) ?? Make(column, row, 2) ?? Make(column, row, 3);
    }

    int Room => planet.CaveRoom;

    Hall Make(int column, int row, int attempt)
    {
        double Any(int which) => Chance(column, row, which + attempt * 16);
        double at = (column + 0.2 + 0.6 * Any(1)) / columns, latitude = 1 - 2 * (row + 0.2 + 0.6 * Any(2)) / rows, narrow = Math.Cos(latitude * Math.PI / 2);
        if (Math.Abs(latitude) > 0.6 || Any(3) > narrow * 1.2) return null;
        double wide = 22 + 30 * Any(4) * Any(5), top = planet.Smooth(at, latitude, Room);
        if (top < 13) return null;
        var (blockX, blockZ) = Globe.PlaceAt(at, latitude);
        if (Globe.Enabled && StoryGround.Part(blockX, blockZ) > 0) return null;
        // Not below water, ice or a volcano, and with enough rock around it
        double lowest = top;
        for (int k = 0; k < 24; k++)
        {
            double turn = k * Math.PI / 4, far = wide * (k < 8 ? 0.4 : k < 16 ? 0.85 : 1.4);
            double x = at + Math.Cos(turn) * far / (around * narrow), z = latitude + Math.Sin(turn) * far / (around / 4.0);
            x -= Math.Floor(x);
            double there = planet.Smooth(x, z, Room);
            if (there < 6 || !planet.WaterAtPlace(x, z, Room).IsNone || planet.IceAtPlace(x, z) > 0 || shapes.VolcanoNear(x, z, 30)) return null;
            if (k < 16) lowest = Math.Min(lowest, there);
        }
        double roof = lowest - 9 - 8 * Any(6), tall = Math.Min(16 + 16 * Any(7), wide * 0.85), floor = Math.Max(-70, roof - tall);
        // In a dry place the game fills every deep hole up
        double hole = Any(8) < 0.7 && planet.RainAtPlace(at, latitude, 0.5) > 0.4 ? 7 + 9 * Any(9) : 0;
        return new Hall(at, latitude, wide, floor, roof, Math.Min(hole, wide * 0.42), floor + 2.5 + 3 * Any(10), column * 31 + row);
    }

    /// <summary>The hall that a place could be in, or null.</summary>
    /// <param name="away">In blocks, from the middle of it.</param>
    public Hall Near(double at, double latitude, double more, out double away, out double dx, out double dz)
    {
        int column = (int)Math.Floor(at * columns), row = (int)Math.Floor((1 - latitude) / 2 * rows);
        for (int i = 0; i < 9; i++)
        {
            if (In(column + i % 3 - 1, row + i / 3 - 1) is not { } one) continue;
            dx = at - one.Around;
            dx = (dx - Math.Round(dx)) * around * Math.Cos((latitude + one.Latitude) * Math.PI / 4);
            dz = (latitude - one.Latitude) * around / 4;
            away = Math.Sqrt(dx * dx + dz * dz);
            if (away < one.Wide * 1.35 + more) return one;
        }
        (away, dx, dz) = (0, 0, 0);
        return null;
    }

    /// <summary>What is empty in one column: from and to, in blocks above the sea. False when nothing is.</summary>
    /// <param name="open">Whether it is open to the sky.</param>
    public bool Empty(Hall hall, double away, double dx, double dz, double top, out double from, out double to, out bool open)
    {
        (from, to, open) = (0, 0, false);
        double turn = Math.Atan2(dz, dx), x = dx / 17 + hall.Seed * 7.3, z = dz / 17;
        double rough = wall.Evaluate(x, 0.5, z), wide = hall.Wide * (1 + 0.16 * Math.Sin(turn * 2 + hall.Seed) + 0.12 * rough), far = away / wide;
        if (hall.Hole > 0)
        {
            double hole = hall.Hole * (1 + 0.12 * Math.Sin(turn * 3 + hall.Seed) + 0.1 * wall.Evaluate(x * 2.5, 3.5, z * 2.5));
            open = away < hole;
        }
        double floor = hall.Floor + 5 * ground.Evaluate(dx / 13 + hall.Seed, 0.5, dz / 13) + 1.6 * ground.Evaluate(dx / 4 + hall.Seed, 9.5, dz / 4) + 2.2;
        // What fell in lies below the hole
        if (hall.Hole > 0) floor += 5 * Math.Max(0, 1 - away / (hall.Hole * 1.5));
        if (open)
        {
            (from, to) = (floor, top);
            return top > floor + 2;
        }
        if (far >= 1) return false;
        double tall = hall.Roof - hall.Floor, arch = Math.Sqrt(1 - far * far);
        // Pillars that never fell
        double pillar = wall.Evaluate(dx / 9 + hall.Seed * 3.1, 20.5, dz / 9);
        if (pillar > 0.62 && away > hall.Hole * 1.5) return false;
        floor += tall * 0.45 * far * far * far * far;
        double roof = hall.Floor + tall * arch * (0.94 + 0.12 * rough) + 1.5 * wall.Evaluate(dx / 5, 30.5 + hall.Seed, dz / 5);
        roof = Math.Min(roof, top - 5);
        (from, to) = (floor, roof);
        return roof > floor + 2;
    }

    /// <summary>For far land: how high the ground is there, when it is in a sinkhole.</summary>
    public double Shape(double at, double latitude, double ground)
    {
        var hall = Near(at, latitude, 0, out double away, out double dx, out double dz);
        if (hall == null || hall.Hole <= 0 || away > hall.Hole * 1.3) return ground;
        return Empty(hall, away, dx, dz, ground, out double floor, out _, out bool open) && open ? Math.Max(1, floor) : ground;
    }
}

/// <summary>Digs those caves. Runs after the game's own caves.</summary>
public class CaveDigger : ModSystem
{
    ICoreServerAPI sapi;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // GenCaves is 0.3, HighWater is 0.35
    public override double ExecuteOrder() => 0.33;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (Planet.Current?.Caves != null) api.Event.ChunkColumnGeneration(OnColumn, EnumWorldGenPass.Terrain, "standard");
    }

    void OnColumn(IChunkColumnGenerateRequest request)
    {
        int cx = request.ChunkX, cz = request.ChunkZ, baseX = cx * 32, baseZ = cz * 32;
        if (Globe.IsCopyChunk(cx, cz) || Globe.LidAt(baseZ) != 0) return;
        var caves = Planet.Current.Caves;
        if (caves.Near(Globe.Around(baseX + 16, baseZ + 16), Globe.Latitude(baseX + 16, baseZ + 16), 24, out _, out _, out _) == null) return;
        var chunks = request.Chunks;
        var map = chunks[0].MapChunk;
        var blocks = GlobalConfig.GetInstance(sapi);
        int seaLevel = TerraGenConfig.seaLevel, height = chunks.Length * 32;
        for (int column = 0; column < 1024; column++)
        {
            double x = baseX + column % 32 + 0.5, z = baseZ + column / 32 + 0.5;
            var hall = caves.Near(Globe.Around(x, z), Globe.Latitude(x, z), 0, out double away, out double dx, out double dz);
            if (hall == null) continue;
            int top = map.WorldGenTerrainHeightMap[column];
            int water = seaLevel - 1 + (int)Math.Round(hall.Water);
            if (!caves.Empty(hall, away, dx, dz, top - seaLevel + 1, out double from, out double to, out bool open))
            {
                // Caves of the game would let the lake run away
                for (int y = Math.Max(2, seaLevel - 4 + (int)hall.Floor); y <= Math.Min(water, top); y++) Set(chunks, column, y, 0, 0, blocks.defaultRockId);
                continue;
            }
            int low = Math.Max(3, seaLevel - 1 + (int)Math.Round(from)), up = open ? Math.Min(height - 2, top + 1) : seaLevel - 1 + (int)Math.Round(to);
            for (int y = Math.Max(2, low - 3); y <= low; y++) Set(chunks, column, y, 0, 0, blocks.defaultRockId);
            for (int y = low + 1; y <= up; y++) Set(chunks, column, y, 0, y <= water ? blocks.waterBlockId : 0, 0);
            if (!open) continue;
            map.WorldGenTerrainHeightMap[column] = (ushort)low;
            map.RainHeightMap[column] = (ushort)Math.Max(low, water);
        }
    }

    /// <param name="rock">When this isn't 0 it only fills holes.</param>
    static void Set(IServerChunk[] chunks, int column, int y, int block, int fluid, int rock)
    {
        var data = chunks[y / 32].Data;
        int index = y % 32 * 1024 + column;
        if (rock != 0)
        {
            if (data[index] != 0) return;
            block = rock;
        }
        data[index] = block;
        data.SetFluid(index, fluid);
    }
}
