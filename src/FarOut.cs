using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// The game works out where the solid parts of blocks are with small numbers (float). More than 16,777,216 blocks from the
/// corner of the map those can't tell two blocks next to each other apart, so the ground has gaps and you fall through it.
/// The 1:1 Earth starts at 20 million. This does the same sums with big numbers (double).
/// </summary>
public static class FarOut
{
    internal static void Apply(Harmony harmony)
    {
        var one = new[] { typeof(Cuboidf), typeof(int), typeof(int), typeof(int), typeof(Block) };
        var many = new[] { typeof(Cuboidf[]), typeof(int), typeof(int), typeof(int), typeof(Block) };
        HarmonyMethod Mine(string name) => new(AccessTools.Method(typeof(FarOut), name));
        harmony.Patch(Patches.Need(typeof(CachedCuboidListFaster), "Add", one), postfix: Mine(nameof(AddedFast)));
        harmony.Patch(Patches.Need(typeof(CachedCuboidList), "Add", one), postfix: Mine(nameof(Added)));
        // The game's compiler can fold the ones above into these
        harmony.Patch(Patches.Need(typeof(CachedCuboidListFaster), "Add", many), prefix: Mine(nameof(AddAllFast)));
        harmony.Patch(Patches.Need(typeof(CachedCuboidList), "Add", many), prefix: Mine(nameof(AddAll)));
    }

    static void Exact(Cuboidd to, Cuboidf box, int x, int y, int z)
    {
        double height = y % 32768;
        to.Set((double)box.X1 + x, box.Y1 + height, (double)box.Z1 + z, (double)box.X2 + x, box.Y2 + height, (double)box.Z2 + z);
    }

    static void AddedFast(CachedCuboidListFaster __instance, Cuboidf cuboid, int x, int y, int z)
    {
        if (cuboid != null) Exact(__instance.cuboids[__instance.Count - 1], cuboid, x, y, z);
    }

    static void Added(CachedCuboidList __instance, Cuboidf cuboid, int x, int y, int z)
    {
        if (cuboid != null) Exact(__instance.cuboids[__instance.Count - 1], cuboid, x, y, z);
    }

    static bool AddAllFast(CachedCuboidListFaster __instance, Cuboidf[] cuboids, int x, int y, int z, Block block)
    {
        foreach (var box in cuboids)
        {
            __instance.Add(box, x, y, z, block);
            AddedFast(__instance, box, x, y, z);
        }
        return false;
    }

    static bool AddAll(CachedCuboidList __instance, Cuboidf[] cuboids, int x, int y, int z, Block block)
    {
        foreach (var box in cuboids)
        {
            __instance.Add(box, x, y, z, block);
            Added(__instance, box, x, y, z);
        }
        return false;
    }
}
