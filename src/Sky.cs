using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace VSGlobe;

/// <summary>
/// Walking over a pole turns the player half around on the map. The sky turns along, so that the sun, moon and
/// stars stay where they were. After that it slowly turns back to where the game wants it.
/// With time zones it is another time of day on the other side of a pole too, so then the turn is not exactly half.
/// </summary>
public static class Sky
{
    const float SecondsToTurnBack = 60;

    static float turned;
    /// <summary>How far the stars stand turned where the player is. The sun and moon work that out themselves.</summary>
    static float standing;
    /// <summary>How far everything in the sky is turned here, in radians.</summary>
    public static float Turn => turned + standing;
    static SolarSphericalCoordsDelegate original, ours;

    public static void OverPole(double fromX, double toX, bool north) =>
        turned = GameMath.Mod(turned + GameMath.PI + TimeZones.PoleTurn(fromX, toX, north) + GameMath.PI, GameMath.TWOPI) - GameMath.PI;

    // ---- Polar islands ----

    // On a lid the sky stands turned, see Globe.SkyTurn. Right on the edge that starts all at once, and without time zones it
    // goes around quickly close to a pole. Both are taken back at first, and then given slowly.
    static double lastTurn = double.NaN;
    static int lastLid;

    /// <summary>The player was turned with the land, and so was the sky.</summary>
    public static void Turned(float yaw) => lastTurn += yaw;

    static void Follow(double x, double z)
    {
        double turn = Globe.SkyTurn(x, z);
        int lid = Globe.LidAt(Globe.HomeStep(x, z).ToZ(x, z));
        if (!double.IsNaN(lastTurn) && (lid != lastLid || !TimeZones.On)) turned = (float)System.Math.IEEERemainder(turned - (turn - lastTurn), GameMath.TWOPI);
        (lastTurn, lastLid) = (turn, lid);
    }

    public static void Update(ICoreClientAPI capi, float seconds)
    {
        var pos = capi.World.Player.Entity.Pos;
        if (Globe.Islands) Follow(pos.X, pos.Z);
        standing = Globe.Islands ? (float)Globe.SkyTurn(pos.X, pos.Z) : 0;
        float step = GameMath.PI / SecondsToTurnBack * seconds;
        turned = turned > 0 ? GameMath.Max(0, turned - step) : GameMath.Min(0, turned + step);

        // The game sets its own rule for the sun when a world loads
        var calendar = capi.World.Calendar;
        if (calendar == null || calendar.OnGetSolarSphericalCoords == ours && ours != null) return;
        original = TimeZones.Around(calendar.OnGetSolarSphericalCoords, calendar);
        calendar.OnGetSolarSphericalCoords = ours = Sun;
    }

    static SolarSphericalCoords Sun(double posX, double posZ, float yearRel, float dayRel)
    {
        var place = original(posX, posZ, yearRel, dayRel);
        place.AzimuthAngle += turned;
        return place;
    }

    public static void Reset()
    {
        turned = standing = 0;
        lastTurn = double.NaN;
        original = ours = null;
    }

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(Sky), name));
        harmony.Patch(Patches.Need(typeof(GameCalendar), "GetMoonPosition", typeof(double)), postfix: Mine(nameof(Moon)));
        harmony.Patch(Patches.Need(AccessTools.TypeByName("Vintagestory.Client.NoObf.SystemRenderNightSky"), "OnRenderFrame3D"), transpiler: Mine(nameof(StarsTranspiler)));
    }

    static void Moon(GameCalendar __instance, Vec3f __result)
    {
        if (turned == 0 || __instance is not ClientGameCalendar) return;
        float sin = GameMath.Sin(turned), cos = GameMath.Cos(turned);
        (__result.X, __result.Z) = (__result.X * cos + __result.Z * sin, __result.Z * cos - __result.X * sin);
    }

    static IEnumerable<CodeInstruction> StarsTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(Patches.Swap(code,
        Patches.Need(typeof(Mat4f), nameof(Mat4f.Identity), typeof(float[])), Patches.Need(typeof(Sky), nameof(TurnedIdentity)), "stars"),
        Patches.Need(typeof(Mat4f), nameof(Mat4f.Rotate), typeof(float[]), typeof(float[]), typeof(float), typeof(float[])), Patches.Need(typeof(TimeZones), nameof(TimeZones.TurnStars)), "stars");

    public static float[] TurnedIdentity(float[] matrix) => Mat4f.RotateY(matrix, Mat4f.Identity(matrix), turned + standing);
}
