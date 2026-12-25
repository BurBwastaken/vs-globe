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

    public static void Start(ICoreClientAPI api) => (capi, weather, top) = (api, null, 0);

    static void AfterUpdate(AmbientManager __instance)
    {
        top = 0;
        if (__instance.BlendedFlatFogDensity == 0 || !Globe.Enabled || capi?.World?.Player?.Entity is not { } player) return;
        // Mist on the ground is below 0
        if (__instance.BlendedFlatFogDensity < 0)
        {
            top = Math.Max(0, __instance.BlendedFlatFogYPosForShader - capi.World.SeaLevel);
            __instance.BlendedFlatFogDensity = Mist(__instance.BlendedFlatFogDensity, __instance.BlendedFlatFogYPosForShader - capi.World.SeaLevel, player.CameraPos.Y - capi.World.SeaLevel);
            return;
        }
        weather ??= capi.ModLoader.GetModSystem<WeatherSystemBase>();
        double clouds = (weather?.CloudLevelRel ?? 1) * capi.World.BlockAccessor.MapSizeY;
        (__instance.BlendedFlatFogDensity, __instance.BlendedFlatFogYPosForShader) = At(__instance.BlendedFlatFogDensity, __instance.BlendedFlatFogYPosForShader, player.CameraPos.Y, clouds);
    }

    /// <summary>
    /// On some clear days the game puts mist right on the sea. In the normal game you only see that nearby, but here you see the sea up to
    /// the horizon, and all of it was white under a blue sky. So thin mist lets most of the water through. High mist, that you walk
    /// through, stays as it is, until you look at it from high up.
    /// </summary>
    /// <param name="top">How far the mist comes above the sea.</param>
    /// <param name="height">How far the camera is above the sea.</param>
    public static float Mist(float density, double top, double height)
    {
        const double thin = 0.35;
        if (density >= 0 || top <= 0) return density;
        // How much of the water the game would hide, see getFogLevel in fogandlight.vsh
        double hidden = 1 - Math.Exp(density * top);
        double keep = GameMath.Clamp((top - 4) / 10, 0, 1) * (1 - GameMath.Clamp((height - 40) / 60, 0, 1));
        return (float)(Math.Log(1 - hidden * GameMath.Lerp(thin, 1, keep)) / top);
    }

    const string TopUniform = "vsglobeMistTop";
    /// <summary>How far the mist now comes above the sea, 0 without mist.</summary>
    static float top;

    /// <summary>
    /// The game makes mist thicker the lower something is. The bend puts everything that is far away lower, so far sea and far hills were
    /// all white. And the bottom of the sea counted as deep in the mist, though there is water above it. Now it goes by the real height,
    /// and mist ends at the water. Returns what has to go at the top of the shader.
    /// </summary>
    internal static string Flat(ref string code)
    {
        const string game = "float heightDiff = worldPos.y - flatFogStart;";
        if (!code.Contains(game)) return "";
        code = code.Replace(game, "float heightDiff = globeMist(worldPos.xyz, flatFogStart);");
        return "uniform float " + TopUniform + ";\n"
            + "float globeMist(vec3 pos, float start) {\n"
            + "\tfloat away = max(0.0, length(pos.xz) - 8.0), high = pos.y + " + Curve.Uniform + " * away * away - start;\n"
            + "\treturn " + TopUniform + " > 0.0 ? max(high, -" + TopUniform + ") : high;\n"
            + "}\n";
    }

    internal static void Send(ShaderProgramBase program)
    {
        if (program.HasUniform(TopUniform)) program.Uniform(TopUniform, top);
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
