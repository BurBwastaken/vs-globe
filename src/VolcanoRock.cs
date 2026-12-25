using System;
using System.Collections.Concurrent;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// Puts ice and snow on glaciers, and takes the soil off steep mountains. It also puts bare black rock near the top of the volcanoes on the mod's own land, and lava in the craters of the active ones. Runs after the
/// game has put soil on the ground, and before anything grows there.
/// </summary>
public class VolcanoRock : ModSystem
{
    ICoreServerAPI sapi;

    IWorldGenBlockAccessor light;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // GenBlockLayers is 0.4
    public override double ExecuteOrder() => 0.41;

    /// <summary>The numbers of the blocks in the world that is open.</summary>
    public static (int Basalt, int Gravel, int Lava, int Ice, int Snow) BlocksOf(ICoreAPI api)
    {
        var known = blocks;
        if (known?.World == api.World) return known.Ids;
        int Id(string code) => api.World.GetBlock(new AssetLocation(code))?.Id ?? 0;
        blocks = known = new Known(api.World, (Id("rock-basalt"), Id("gravel-basalt"), Id("lava-still-7"), Id("packedglacierice"), Id("snowblock")));
        return known.Ids;
    }

    record Known(IWorldAccessor World, (int, int, int, int, int) Ids)
    {
        public ConcurrentDictionary<int, int> Gravels { get; } = new();
    }
    static volatile Known blocks;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (Planet.Current is not { IsMade: true }) return;
        api.Event.GetWorldgenBlockAccessor(provider => light = provider.GetBlockAccessor(false));
        api.Event.ChunkColumnGeneration(request => OnColumn(request, false), EnumWorldGenPass.Terrain, "standard");
        // Ruins, cracked rock and ponds come later, and would let the lava out
        api.Event.ChunkColumnGeneration(request => OnColumn(request, true), EnumWorldGenPass.Vegetation, "standard");
    }

    /// <summary>Takes the soil off, down to the rock that is there.</summary>
    void Uncover(IServerChunk[] chunks, int column, int ground, int height, bool loose)
    {
        int rock = 0, y = ground;
        for (; y > Math.Max(1, ground - 9) && rock == 0; y--)
        {
            int there = chunks[y / 32].Data[y % 32 * 1024 + column];
            if (there != 0 && GravelOf(sapi, there) != 0) rock = there;
        }
        // Not rock, or a cave right below it
        if (rock == 0) return;
        for (y = ground; y > Math.Max(1, ground - 9); y--)
        {
            var data = chunks[y / 32].Data;
            int index = y % 32 * 1024 + column, there = data[index];
            if (there == rock || there == 0) break;
            data[index] = rock;
        }
        if (loose) chunks[ground / 32].Data[ground % 32 * 1024 + column] = GravelOf(sapi, rock);
        for (y = ground + 1; y < Math.Min(height, ground + 3); y++) chunks[y / 32].Data[y % 32 * 1024 + column] = 0;
    }

    /// <summary>The gravel of a kind of rock, or 0 when it isn't rock.</summary>
    public static int GravelOf(ICoreAPI api, int rock)
    {
        BlocksOf(api);
        return blocks.Gravels.GetOrAdd(rock, id => api.World.GetBlock(id)?.Code is { } code && code.Path.StartsWith("rock-") ? api.World.GetBlock(new AssetLocation(code.Domain, "gravel-" + code.Path[5..]))?.Id ?? 0 : 0);
    }

    /// <param name="onlyCraters">Makes the craters whole again.</param>
    void OnColumn(IChunkColumnGenerateRequest request, bool onlyCraters)
    {
        int cx = request.ChunkX, cz = request.ChunkZ, baseX = cx * 32, baseZ = cz * 32;
        if (Globe.IsCopyChunk(cx, cz) || Planet.Current is not { } planet) return;
        light?.BeginColumn();
        var chunks = request.Chunks;
        var map = chunks[0].MapChunk;
        int seaLevel = TerraGenConfig.seaLevel, height = chunks.Length * 32, room = height - seaLevel;
        var (basalt, gravel, lavaBlock, ice, snow) = BlocksOf(sapi);
        ushort highest = 0;
        for (int column = 0; column < 1024; column++)
        {
            int ground = map.WorldGenTerrainHeightMap[column];
            if (ground < seaLevel) continue;
            double x = baseX + column % 32 + 0.5, z = baseZ + column / 32 + 0.5;
            if (onlyCraters && !planet.InCrater(x, z)) continue;
            var rock = planet.RockAt(x, z, ground - seaLevel + 1, room, out double lava);
            if (rock == PlanetShapes.Rock.Usual) continue;
            if (rock is PlanetShapes.Rock.Ice or PlanetShapes.Rock.Snow)
            {
                int thick = (int)Math.Ceiling(planet.IceAt(x, z));
                if (thick == 0)
                {
                    // Snow on a mountain without a glacier
                    Uncover(chunks, column, ground, height, false);
                    for (int y = ground; y > ground - 2; y--) if (chunks[y / 32].Data[y % 32 * 1024 + column] != 0) chunks[y / 32].Data[y % 32 * 1024 + column] = snow;
                    continue;
                }
                for (int y = ground; y > Math.Max(1, ground - thick); y--)
                {
                    var data = chunks[y / 32].Data;
                    int index = y % 32 * 1024 + column;
                    if (data[index] != 0) data[index] = y == ground && rock == PlanetShapes.Rock.Snow ? snow : ice;
                }
                // No grass on it
                int above = ground + 1;
                if (above < height) chunks[above / 32].Data[above % 32 * 1024 + column] = 0;
                continue;
            }
            if (rock is PlanetShapes.Rock.Bare or PlanetShapes.Rock.Scree)
            {
                Uncover(chunks, column, ground, height, rock == PlanetShapes.Rock.Scree);
                continue;
            }
            // Under lava also without caves, or it would run away
            int down = onlyCraters || rock == PlanetShapes.Rock.Lava ? 14 : 5;
            for (int y = ground; y > Math.Max(1, ground - down); y--)
            {
                var data = chunks[y / 32].Data;
                int index = y % 32 * 1024 + column;
                if (down == 5 && data[index] == 0) break;
                data[index] = y == ground && rock == PlanetShapes.Rock.Gravel ? gravel : basalt;
                data.SetFluid(index, 0);
            }
            int top = seaLevel - 1 + (int)Math.Round(lava);
            for (int y = ground + 1; y <= Math.Max(top, ground + 2) && y < height; y++)
            {
                var data = chunks[y / 32].Data;
                int index = y % 32 * 1024 + column;
                data[index] = 0;
                data.SetFluid(index, rock == PlanetShapes.Rock.Lava && y <= top ? lavaBlock : 0);
            }
            if (rock == PlanetShapes.Rock.Lava && top > ground)
            {
                map.RainHeightMap[column] = (ushort)top;
                // Lava lights up what is around it. Not from every block, as that would be a lot of work for the same light.
                if ((column % 32 + column / 32 * 2) % 5 == 0) light?.ScheduleBlockLightUpdate(new BlockPos(baseX + column % 32, top, baseZ + column / 32, 0), 0, lavaBlock);
            }
            else map.RainHeightMap[column] = (ushort)ground;
            // Only what is changed here: the game can have numbers in that map that aren't a height
            highest = Math.Max(highest, map.RainHeightMap[column]);
        }
        map.YMax = Math.Max(map.YMax, highest);
    }
}
