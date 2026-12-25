using System;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// The game draws the dust around the Devastation as one very big ball of fog. It knows nothing of the bend, so from far away that
/// ball hung in the sky. Here it sinks with the land, gets thinner from further away, and shows on both sides of the border.
/// </summary>
public static class DustCloud
{
    /// <summary>In blocks to the middle of it. Up to the first it is as thick as in the game, after the second there is nothing.</summary>
    const double Full = 1300, Gone = 2300;

    static readonly AccessTools.FieldRef<ModSystemDevastationEffects, ICoreClientAPI> Client = AccessTools.FieldRefAccess<ModSystemDevastationEffects, ICoreClientAPI>("capi");

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(DustCloud), name));
        harmony.Patch(Patches.Need(typeof(ModSystemDevastationEffects), "updateFogState"), prefix: Mine(nameof(Nearest)), postfix: Mine(nameof(Sink)), finalizer: Mine(nameof(PutBack)));
        harmony.Patch(Patches.Need(typeof(ModSystemDevastationEffects), "clientTick100ms"), prefix: Mine(nameof(Nearest)), finalizer: Mine(nameof(PutBack)));
    }

    /// <summary>The way around the globe can be shorter.</summary>
    static void Nearest(ModSystemDevastationEffects __instance, out Vec3d __state)
    {
        __state = __instance.DevaLocationPresent;
        var player = Client(__instance)?.World?.Player?.Entity;
        if (!Globe.Enabled || __state == null || player == null) return;
        var step = Globe.StepTowards(__state.X, __state.Z, player.Pos.X, player.Pos.Z);
        if (step.IsNone) return;
        var near = __state.Clone();
        step.Apply(near);
        __instance.DevaLocationPresent = near;
    }

    static void PutBack(ModSystemDevastationEffects __instance, Vec3d __state) => __instance.DevaLocationPresent = __state;

    static void Sink(ModSystemDevastationEffects __instance)
    {
        var uniforms = Client(__instance)?.Render?.ShaderUniforms;
        if (!Globe.Enabled || uniforms == null || uniforms.FogSphereQuantity != 1) return;
        var ball = uniforms.FogSpheres;
        double away = Math.Sqrt(ball[0] * (double)ball[0] + ball[2] * (double)ball[2]);
        float thick = Thickness(away) * FromAbove(Client(__instance).World);
        if (thick <= 0)
        {
            uniforms.FogSphereQuantity = 0;
            return;
        }
        ball[1] -= (float)Curve.Drop(away, Curve.Bend);
        ball[4] *= thick;
    }

    /// <summary>From high above it would be a huge brown ball over the land.</summary>
    static float FromAbove(IClientWorldAccessor world)
    {
        double height = (world.Player?.Entity?.Pos.Y ?? 0) - world.SeaLevel;
        return 1 - GameMath.SmoothStep((float)GameMath.Clamp((height - 200) / 250, 0, 1));
    }

    public static float Thickness(double away) => GameMath.SmoothStep((float)GameMath.Clamp((Gone - away) / (Gone - Full), 0, 1));
}
