using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// The places of the story need ground like the game makes for them: level, dry and just above the sea. A planet with its own heights
/// knows nothing of that, so they stood on the sea floor or inside a mountain. Around each of them the game's own land comes back.
/// </summary>
public static class StoryGround
{
    /// <summary>In blocks: over how much the game's land goes over into the planet's.</summary>
    public const int Fade = 200;
    const string DataKey = "vsglobeStoryGround";

    static (double X, double Z, double Radius)[] places = Array.Empty<(double, double, double)>();

    public static void Apply(Harmony harmony) =>
        harmony.Patch(Patches.Need(typeof(GenStoryStructures), "DetermineStoryStructures"), postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(StoryGround), nameof(Find))));

    public static void Clear() => places = Array.Empty<(double, double, double)>();

    /// <summary>From 0 on the planet's own land to 1 where it is all for the story.</summary>
    public static double Part(double x, double z)
    {
        double most = 0;
        foreach (var place in places)
        {
            double dx = x - place.X, dz = z - place.Z, reach = place.Radius + Fade, far = dx * dx + dz * dz;
            if (far >= reach * reach) continue;
            most = Math.Max(most, 1 - GameMath.SmoothStep(GameMath.Clamp((Math.Sqrt(far) - place.Radius) / Fade, 0, 1)));
        }
        return most;
    }

    static int RadiusOf(StoryStructureLocation place) => Math.Max(place.LandformRadius, place.GenerationRadius);

    static void Find(GenStoryStructures __instance, ICoreServerAPI ___api)
    {
        Clear();
        if (!Globe.Enabled || Planet.Current == null) return;
        // Worlds from before this keep the land they have. There it only helps where nobody has been yet
        var save = ___api.WorldManager.SaveGame;
        var known = save.GetData<Dictionary<string, bool>>(DataKey) ?? new Dictionary<string, bool>();
        var found = new List<(double, double, double)>();
        foreach (var (code, place) in __instance.Structures)
        {
            // Left out, because the globe is too small
            if (place.CenterPos.Z < 0) continue;
            if (!known.TryGetValue(code, out bool ours)) known[code] = ours = !place.DidGenerate && !AnyLand(___api, place.CenterPos, RadiusOf(place) + Fade);
            if (ours) found.Add((place.CenterPos.X, place.CenterPos.Z, RadiusOf(place)));
            else ___api.Logger.Notification("[vsglobe] The land around the story place {0} is there already, so it stays as it is", code);
        }
        save.StoreData(DataKey, known);
        places = found.ToArray();
    }

    static bool AnyLand(ICoreServerAPI api, BlockPos middle, int reach)
    {
        for (int cz = (middle.Z - reach) / 32; cz <= (middle.Z + reach) / 32; cz++)
        {
            for (int cx = (middle.X - reach) / 32; cx <= (middle.X + reach) / 32; cx++)
            {
                if (api.WorldManager.BlockingTestMapChunkExists(cx, cz)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// How bad a place is for a building of the story: 0 for low, level land. A place in the sea would become an island, and one in the
    /// mountains a hole.
    /// </summary>
    public static double Cost(Planet planet, double x, double z, int radius, int room)
    {
        double sum = 0;
        for (int i = 0; i < 17; i++)
        {
            double turn = i * Math.PI / 4 + (i > 8 ? Math.PI / 8 : 0), far = i == 0 ? 0 : i <= 8 ? radius * 0.55 : radius + Fade * 0.6;
            double px = x + Math.Cos(turn) * far, pz = z + Math.Sin(turn) * far, ground = planet.Ground(px, pz, 9, 1, room, out _);
            sum += ground < 0 ? 40 : Math.Min(60, Math.Max(0, ground - 8));
            if (!planet.WaterAt(px, pz, room).IsNone) sum += 30;
        }
        return sum / 17;
    }
}
