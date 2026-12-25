using HarmonyLib;
using FluffyClouds;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace VSGlobe;

/// <summary>
/// The game mixes see-through things that are about equally far away, whatever is in front. So from inside a cloud, which happens on high
/// mountains, flowing water shone through it, while the ground next to it was gone. Clouds stop at the first water they meet, so
/// whatever is seen of them is in front of all water. Here they are drawn after the water, and cover it.
/// Other mods change how clouds are drawn too, and count on it that they are drawn right after they got ready for it. So this only
/// says that it is a bit later its turn, and never skips it.
/// </summary>
public static class CloudsInFront
{
    /// <summary>After the water and other see-through things in the world, before little things like rain.</summary>
    const double Later = 0.45;

    /// <summary>Whether the game has put the clouds after the water.</summary>
    static bool moved;

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Own(string name) => new(AccessTools.DeclaredMethod(typeof(CloudsInFront), name));
        harmony.Patch(AccessTools.PropertyGetter(typeof(CloudRendererVolumetric), nameof(IRenderer.RenderOrder)), postfix: Own(nameof(OrderOf)));
        harmony.Patch(Patches.Need(typeof(CloudRendererVolumetric), "OnRenderFrame"), prefix: Own(nameof(Before)), finalizer: Own(nameof(After)));
    }

    /// <summary>For each world anew: the game asks for the order when the world has been loaded.</summary>
    public static void Start() => moved = false;

    static void OrderOf(ref double __result)
    {
        if (moved = Globe.Enabled) __result = Later;
    }

    static void Before(out bool __state)
    {
        __state = false;
        if (!moved) return;
        // The three pictures in which the game adds up colours, each for another distance
        for (int i = 3; i < 6; i++) GL.BlendFunc(i, BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);
        __state = GL.IsEnabled(EnableCap.CullFace);
        if (__state) GL.Disable(EnableCap.CullFace);
    }

    static void After(bool __state)
    {
        if (!moved) return;
        if (__state) GL.Enable(EnableCap.CullFace);
        for (int i = 3; i < 6; i++) GL.BlendFunc(i, BlendingFactorSrc.One, BlendingFactorDest.One);
    }
}
