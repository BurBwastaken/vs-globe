using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// High mountains have snow all year, made of whole blocks. The game melts snow, and swaps a block for less snow or none without working
/// out the light again. That is fine for the thin layers it makes itself, but it is dark inside the lower one of two blocks, so where two blocks
/// melted the ground turned black. This keeps the snow where it belongs, and mends the places where it already melted.
/// </summary>
public class SnowCaps : ModSystem
{
    static ICoreServerAPI sapi;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // After the game's own snow, so nothing melts any more after the mending
    public override double ExecuteOrder() => 1.5;

    public static void Apply(Harmony harmony) =>
        harmony.Patch(Patches.Need(typeof(WeatherSimulationSnowAccum), "processBlockUpdates"), prefix: new HarmonyMethod(typeof(SnowCaps), nameof(KeepCaps)));

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (Planet.Current is { IsMade: true }) api.Event.BeginChunkColumnLoadChunkThread += Mend;
    }

    public override void Dispose() => sapi = null;

    static bool IsCap(Planet planet, double x, int y, double z)
    {
        (x, z) = GlobeWeather.Home(x, z);
        int seaLevel = sapi.World.SeaLevel, room = sapi.WorldManager.MapSizeY - seaLevel;
        // The caps are two blocks thick, and what counts is the height of the upper one
        for (int up = 0; up < 2; up++) if (planet.RockAt(x, z, y + up - seaLevel + 1, room, out _) == PlanetShapes.Rock.Snow) return true;
        return false;
    }

    static void KeepCaps(IMapChunk mc, UpdateSnowLayerChunk updateChunk, IBulkBlockAccessor ba)
    {
        if (!Globe.Enabled || sapi == null || Planet.Current is not { IsMade: true } planet) return;
        int snow = VolcanoRock.BlocksOf(sapi).Snow;
        var pos = new BlockPos(0);
        List<int> keep = null;
        foreach (int index in updateChunk.SetBlocks.Keys)
        {
            pos.SetFromColumnIndex3d(index, updateChunk.Coords.X, updateChunk.Coords.Y);
            if (ba.GetBlock(pos).Id == snow && IsCap(planet, pos.X + 0.5, pos.Y, pos.Z + 0.5)) (keep ??= new()).Add(index);
        }
        if (keep != null) foreach (int index in keep) updateChunk.SetBlocks.Remove(index);
    }

    /// <summary>Above the ground it is never dark. Where it is, there was a block of snow.</summary>
    static void Mend(IServerMapChunk map, int chunkX, int chunkZ, IWorldChunk[] chunks)
    {
        if (!Globe.Enabled || sapi == null || map?.RainHeightMap == null || Planet.Current is not { IsMade: true } planet) return;
        int height = chunks.Length * 32, seaLevel = sapi.World.SeaLevel, snow = VolcanoRock.BlocksOf(sapi).Snow, bright = sapi.World.SunBrightness;
        IWorldChunk Open(int y)
        {
            var chunk = chunks[y / 32];
            chunk?.Unpack();
            return chunk;
        }
        bool Air(int y, int column)
        {
            if (y >= height || Open(y) is not { } chunk) return false;
            int index = y % 32 * 1024 + column, there = chunk.Data.GetBlockId(index, BlockLayersAccess.Solid);
            return chunk.Data.GetBlockId(index, BlockLayersAccess.Fluid) == 0 && (there == 0 || there != snow && sapi.World.GetBlock(there)?.BlockMaterial == EnumBlockMaterial.Snow);
        }
        var land = map.WorldGenTerrainHeightMap;
        bool melted = false;
        for (int column = 0; column < 1024; column++)
        {
            int top = Math.Max(map.RainHeightMap[column], land?[column] ?? 0);
            if (top <= seaLevel || top >= height - 1) continue;
            int first = -1, count = 0;
            for (int y = top + 1; y > top - 8 && Air(y, column); y--)
            {
                if (chunks[y / 32].Lighting.GetSunlight(y % 32 * 1024 + column) > 0) continue;
                if (first < 0) first = y;
                count = first - y + 1;
            }
            if (first < 0) continue;
            // The light of the sky gets just into the upper block, so only the lower one was dark
            if (first <= top && Air(first + 1, column) && Cap(column, first + 1))
            {
                PutBack(column, first + 1);
                melted = true;
                continue;
            }
            for (int y = first; y > first - count; y--)
            {
                chunks[y / 32].Lighting.SetSunlight(y % 32 * 1024 + column, bright);
                chunks[y / 32].MarkModified();
            }
        }
        if (!melted || land == null) return;
        // On steep slopes light came in from the side. There the snow is gone too, and without this there would be holes in it
        for (int column = 0; column < 1024; column++)
        {
            int ground = land[column];
            if (ground <= seaLevel || ground >= height - 1 || !Air(ground, column) || !Air(ground - 1, column)) continue;
            // Over a cave the snow was the roof. In a hole that somebody dug the light is right
            if (Air(ground - 2, column) && chunks[(ground - 1) / 32].Lighting.GetSunlight((ground - 1) % 32 * 1024 + column) >= bright) continue;
            if (Cap(column, ground)) PutBack(column, ground);
        }

        bool Cap(int column, int y) => IsCap(planet, chunkX * 32 + column % 32 + 0.5, y, chunkZ * 32 + column / 32 + 0.5);

        void PutBack(int column, int top)
        {
            for (int y = top; y > top - 2; y--)
            {
                var chunk = chunks[y / 32];
                chunk.Data[y % 32 * 1024 + column] = snow;
                chunk.Empty = false;
                chunk.MarkModified();
            }
            map.RainHeightMap[column] = (ushort)top;
            map.MarkDirty();
        }
    }
}
