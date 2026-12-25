using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VSGlobe;

/// <summary>
/// The mod "Biomes" gives every part of the world its own plants and animals, by how far across the map it is. The map has strips at its
/// ends that are the same places again, and the poles lie further down on it. This tells it where on the globe a place is instead.
/// </summary>
static class BiomeMods
{
    public static void Patch(Harmony harmony)
    {
        foreach (string kind in new[] { "BlendedRealmGen", "ClassicRealmGen" })
        {
            var where = AccessTools.TypeByName("Biomes.RealmGen." + kind);
            var method = where == null ? null : AccessTools.DeclaredMethod(where, "GetRealmsForBlockPos");
            if (method == null || method.GetParameters() is not { Length: 2 } its || its[1].ParameterType != typeof(BlockPos)) continue;
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(BiomeMods), nameof(OnTheGlobe)));
        }
    }

    

    static void OnTheGlobe([HarmonyArgument(0)] ICoreServerAPI api, [HarmonyArgument(1)] ref BlockPos blockPos)
    {
        if (!Globe.Enabled) return;
        double x = blockPos.X + 16, z = blockPos.Z + 16, edge = Globe.Islands ? Globe.LidLatitude * 0.99 : 1;
        // On the band it is the same everywhere from north to south, and the mod can read how far north that is
        double there = Globe.PlaceAt(0, GameMath.Clamp(Globe.Latitude(x, z), -edge, edge)).Z;
        int width = api.WorldManager.MapSizeX;
        blockPos = new BlockPos(GameMath.Clamp((int)(Globe.Around(x, z) * width), 1, width - 1), 0, (int)there, 0);
    }
}
