using HarmonyLib;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// The game lets water run out of every mountainside here and there, and puts ponds on it. That looks strange on a volcano with lava in it, so there it stays
/// dry. One that is asleep keeps its water.
/// </summary>
static class DryVolcanoes
{
    public static void Patch(Harmony harmony)
    {
        harmony.Patch(Patches.Need(typeof(GenRivulets), "tryGenRivulet"), prefix: new HarmonyMethod(typeof(DryVolcanoes), nameof(Spring)));
        harmony.Patch(Patches.Need(typeof(GenRivulets), "tryGenMountainSideRivers"), prefix: new HarmonyMethod(typeof(DryVolcanoes), nameof(River)));
        harmony.Patch(Patches.Need(typeof(GenPonds), "TryPlacePondAt"), prefix: new HarmonyMethod(typeof(DryVolcanoes), nameof(River)));
    }

    static bool Spring(int chunkX, int chunkZ, bool lava) => lava || River(chunkX, chunkZ);

    static bool River(int chunkX, int chunkZ) => Planet.Current?.TooHot(chunkX * 32 + 16, chunkZ * 32 + 16, 24) != true;
}
