using System;
using System.Collections.Generic;
using Vintagestory.API.Common;

namespace VSGlobe;

/// <summary>What a block is from far away.</summary>
public enum FarKind : byte
{
    /// <summary>Air, and everything too small to see.</summary>
    None,
    /// <summary>Trees, houses and so on. There can be air below.</summary>
    Thing,
    Ground,
    Water,
}

/// <summary>Turns loaded chunks into far land.</summary>
public static class FarCapture
{
    /// <summary>How far down from the surface the layers of ground are kept, for cliffs.</summary>
    const int LayersDown = 40;
    const int MostRuns = 12;

    public static bool IsLakeIce(Block block) => block.Code.Path == "lakeice";

    public static FarKind KindOf(Block block)
    {
        if (block?.Code == null || block.Id == 0) return FarKind.None;
        switch (block.BlockMaterial)
        {
            case EnumBlockMaterial.Water: return FarKind.Water;
            case EnumBlockMaterial.Air or EnumBlockMaterial.Fire or EnumBlockMaterial.Meta or EnumBlockMaterial.Plant: return FarKind.None;
            case EnumBlockMaterial.Leaves: return FarKind.Thing;
            // Lakes freeze and melt with the seasons, and the far land does that by itself
            case EnumBlockMaterial.Ice when IsLakeIce(block): return FarKind.Water;
            // Thin snow comes and goes with the weather, so the far land gets its own
            case EnumBlockMaterial.Snow when block.Code.Path.StartsWith("snowlayer"): return FarKind.None;
        }
        if (block.Code.Path.StartsWith("devastatedsoil")) return FarKind.Ground;
        bool full = block.SideOpaque.Any || block.SideSolid.Any;
        if (block.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand or EnumBlockMaterial.Stone
            or EnumBlockMaterial.Ore or EnumBlockMaterial.Ice or EnumBlockMaterial.Snow or EnumBlockMaterial.Lava or EnumBlockMaterial.Mantle)
        {
            return full || block.BlockMaterial is EnumBlockMaterial.Lava or EnumBlockMaterial.Ice ? FarKind.Ground : FarKind.None;
        }
        return full ? FarKind.Thing : FarKind.None;
    }

    /// <summary>Reads a loaded chunk column. If it is a copy, turns says how to get back to the real land.</summary>
    public static FarPiece Read(IWorldChunk[] chunks, ushort[] heights, int turns, FarKind[] kinds)
    {
        int BlockAt(int x, int y, int z)
        {
            var chunk = chunks[y / 32];
            return chunk.Disposed ? -1 : chunk.UnpackAndReadBlock(y % 32 * 1024 + MirrorSystem.Turned(z * 32 + x, turns), BlockLayersAccess.FluidOrSolid);
        }
        return Read(BlockAt, (x, z) => heights[MirrorSystem.Turned(z * 32 + x, turns)], chunks.Length * 32, kinds);
    }

    /// <summary>
    /// Reads one chunk column. Block (x, y, z) comes from blockAt, with the turn already done, so this gives the
    /// real land also when it looks at a copy. Null if a part is missing.
    /// </summary>
    public static FarPiece Read(System.Func<int, int, int, int> blockAt, System.Func<int, int, int> heightAt, int mapHeight, FarKind[] kinds)
    {
        const int side = 16;
        var runs = new List<ulong>(side * side * 2);
        var start = new ushort[side * side + 1];
        for (int cell = 0; cell < side * side; cell++)
        {
            int x = cell % side * 2, z = cell / side * 2, from = runs.Count;
            int current = 0, top = 0, stop = 0;
            bool ground = false;
            void End(int bottom)
            {
                if (current != 0) runs.Add(FarPiece.Pack(current, top, bottom));
            }
            for (int y = Math.Min(heightAt(x, z), mapHeight - 1); y > stop; y--)
            {
                int block = blockAt(x, y, z);
                if (block < 0) return null;
                var kind = kinds[block];
                if (ground && kind != FarKind.Ground) continue;
                if (kind == FarKind.None) block = 0;
                if (!ground && kind is FarKind.Ground or FarKind.Water)
                {
                    ground = true;
                    stop = Math.Max(0, y - LayersDown);
                }
                if (block != current)
                {
                    // Enough layers, the last one goes on until the bottom
                    if (ground && runs.Count - from >= MostRuns - 1) break;
                    End(y + 1);
                    current = block;
                    top = y + 1;
                }
                // No need to know what is under water
                if (kind == FarKind.Water) break;
            }
            End(1);
            start[cell + 1] = (ushort)runs.Count;
        }
        return new FarPiece(runs.ToArray(), start);
    }
}
