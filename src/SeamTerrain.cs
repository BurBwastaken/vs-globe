using System;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>
/// Bends the ground towards a shared height line near the seam, so that the east end of the world and
/// the west end meet without a cliff. Only for worlds made before version 0.1.6, so that their new land
/// still fits the land they already have. Newer worlds use RoundTerrain.
/// </summary>
public class SeamTerrain : ModSystem
{
    const int Flat = 6;
    const int Reach = 96;

    ICoreServerAPI sapi;
    GlobalConfig blocks;
    int seaLevel;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // GenTerra is 0.0, GenRockStrataNew is 0.1
    public override double ExecuteOrder() => 0.05;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (!Globe.Enabled || Globe.TerrainVersion >= 2) return;
        api.Event.InitWorldGenerator(() =>
        {
            blocks = GlobalConfig.GetInstance(api);
            seaLevel = TerraGenConfig.seaLevel;
        }, "standard");
        api.Event.ChunkColumnGeneration(OnColumn, EnumWorldGenPass.Terrain, "standard");
    }

    public double SeamHeight(int z)
    {
        double shift = (Versions.Seed(sapi) & 1023) * 0.37;
        return seaLevel + 5 + 3 * Math.Sin(z / 41.0 + shift) + 1.5 * Math.Sin(z / 17.0 + shift * 2);
    }

    static double Weight(double distance)
    {
        double t = GameMath.Clamp(1 - (distance - Flat) / Reach, 0, 1);
        return t * t * (3 - 2 * t);
    }

    void OnColumn(IChunkColumnGenerateRequest request)
    {
        int baseX = request.ChunkX * 32, baseZ = request.ChunkZ * 32;
        if (Weight(Globe.DistanceToSeam(baseX)) == 0 && Weight(Globe.DistanceToSeam(baseX + 32)) == 0) return;

        var chunks = request.Chunks;
        var map = chunks[0].MapChunk;
        var ground = map.WorldGenTerrainHeightMap;
        var rain = map.RainHeightMap;

        for (int z = 0; z < 32; z++)
        {
            double line = SeamHeight(baseZ + z);
            for (int x = 0; x < 32; x++)
            {
                double weight = Weight(Globe.DistanceToSeam(baseX + x + 0.5));
                if (weight < 0.01) continue;
                int column = z * 32 + x;
                int old = ground[column];
                int height = (int)Math.Round(old + (line - old) * weight);

                for (int y = Math.Min(old, height); y > 0 && y <= Math.Max(old, height); y++)
                {
                    var data = chunks[y / 32].Data;
                    int index = (y % 32 * 32 + z) * 32 + x;
                    if (y <= height)
                    {
                        data[index] = blocks.defaultRockId;
                        data.SetFluid(index, 0);
                    }
                    else data[index] = 0;
                }
                ground[column] = (ushort)height;
                rain[column] = (ushort)Math.Max(height, rain[column] == old || height >= seaLevel ? height : rain[column]);
            }
        }

        ushort max = 0;
        foreach (var height in rain) max = Math.Max(max, height);
        map.YMax = max;
    }
}
