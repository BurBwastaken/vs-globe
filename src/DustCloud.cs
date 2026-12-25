using System;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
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

    const string SoftUniform = "vsglobeSoftDust";
    static readonly Regex Amount = new(@"\bfogamount\s*(\+?=)\s*(thc|\(t1 - t0\))\s*\*\s*density;");

    /// <summary>
    /// The ball is so big that a look just past its rim already goes through hundreds of blocks of dust. So it had a hard edge, a line
    /// right across the sea and the sky. Now the dust gets thinner towards the rim.
    /// (The game doubles the amount, so half of it already hides everything.) Goes into every shader that draws the ball.
    /// </summary>
    public static string SoftRim(string code)
    {
        if (code.Contains(SoftUniform) || !code.Contains("uniform float fogSpheres[")) return code;
        string soft = Amount.Replace(code, "fogamount $1 globeRim($2 * density, dot(L, L) - tca * tca, radius);");
        return soft == code ? code : Curve.AtTheTop(soft, "\nuniform float " + SoftUniform + ";\n"
            + "float globeRim(float dust, float past, float radius) {\n"
            + "\tif (" + SoftUniform + " <= 0.0) return dust;\n"
            + "\tfloat deep = clamp(1.0 - past / (radius * radius), 0.0, 1.0);\n"
            + "\treturn min(dust, 1.0) * 0.5 * (smoothstep(0.0, 0.8, deep) + smoothstep(0.6, 1.0, deep));\n"
            + "}\n");
    }

    internal static void Send(ShaderProgramBase program)
    {
        if (program.HasUniform(SoftUniform)) program.Uniform(SoftUniform, Globe.Enabled ? 1f : 0f);
    }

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
