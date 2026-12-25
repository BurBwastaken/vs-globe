using System;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// Under a thunderstorm the game puts fog on everything more than 70 blocks above the sea, as if you walk into the clouds. The mod's
/// mountains and the clouds are much higher than that, so you were in thick white fog with clear air above you. This moves the fog up
/// to where the clouds really are. Above them the air is clear again.
/// </summary>
static class CeilingFog
{
    /// <summary>The fog starts a bit below the middle of the clouds, and is gone this far above that.</summary>
    const double Below = 12, Thick = 70;

    static ICoreClientAPI capi;
    static WeatherSystemBase weather;

    public static void ApplyClient(Harmony harmony) =>
        harmony.Patch(Patches.Need(typeof(AmbientManager), "UpdateAmbient"), postfix: new HarmonyMethod(typeof(CeilingFog), nameof(AfterUpdate)));

    public static void Start(ICoreClientAPI api) => (capi, weather) = (api, null);

    static void AfterUpdate(AmbientManager __instance)
    {
        // Mist on the ground is below 0
        if (__instance.BlendedFlatFogDensity <= 0 || !Globe.Enabled || capi?.World?.Player?.Entity is not { } player) return;
        weather ??= capi.ModLoader.GetModSystem<WeatherSystemBase>();
        double clouds = (weather?.CloudLevelRel ?? 1) * capi.World.BlockAccessor.MapSizeY;
        (__instance.BlendedFlatFogDensity, __instance.BlendedFlatFogYPosForShader) = At(__instance.BlendedFlatFogDensity, __instance.BlendedFlatFogYPosForShader, player.CameraPos.Y, clouds);
    }

    /// <summary>How thick it is and where it starts, for someone at this height.</summary>
    public static (float Density, float Start) At(float density, float start, double height, double clouds)
    {
        double from = Math.Max(start, clouds - Below), into = height - from;
        // The game makes it thicker the further you are in it, so without this you would see nothing at all
        double left = into <= 0 ? 1 : GameMath.Lerp(1, 0.25, Math.Min(1, into / 10)) * Math.Max(0, 1 - into / Thick);
        return ((float)(density * left), (float)from);
    }
}
