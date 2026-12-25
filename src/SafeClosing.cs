using System.Diagnostics;
using System.Threading;
using HarmonyLib;
using Vintagestory.Client;

namespace VSGlobe;

/// <summary>
/// Closing the window with the X ends the whole program while the world is still being saved. The land of the last minutes is
/// lost then, and in a globe there is a lot to save. So the program waits for it, like it does with "Save & Leave world".
/// </summary>
public static class SafeClosing
{
    /// <summary>In seconds. Something must be wrong if it takes longer, and then the window has to close anyway.</summary>
    const int Longest = 60;

    public static void ApplyClient(Harmony harmony) => harmony.Patch(Patches.Need(typeof(GuiScreenRunningGame), "OnWindowClosed"),
        prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(SafeClosing), nameof(Before))),
        postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(SafeClosing), nameof(After))));

    // Leaving the world turns the globe off, so this has to be asked first
    static void Before(out bool __state) => __state = Globe.Enabled;

    static void After(bool __state)
    {
        var platform = ScreenManager.Platform;
        if (!__state || platform == null || !platform.IsServerRunning) return;
        var watch = Stopwatch.StartNew();
        while (platform.IsServerRunning && watch.Elapsed.TotalSeconds < Longest) Thread.Sleep(20);
        platform.Logger?.Notification("[vsglobe] Waited {0:0.0} seconds for the world to be saved{1}", watch.Elapsed.TotalSeconds, platform.IsServerRunning ? ", but it isn't done yet" : "");
    }
}
