using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// The sun goes around the globe: further east it is later in the day, and on the other side it is night. The game
/// keeps one clock for the whole world, which shows the time in the middle of the map, where the world starts.
/// </summary>
public static class TimeZones
{
    public const string ConfigKey = "vsglobeTimeZones";
    /// <summary>On smaller globes the sun would race through the sky while you walk.</summary>
    public const int SmallestUsual = 4096;
    const double AxialTilt = 0.40910518, Tau = 2 * Math.PI;
    /// <summary>So close to a pole the game's own sums get too rough to say where the sun is.</summary>
    const double NearPole = 0.98;

    static readonly AccessTools.FieldRef<GameCalendar, double> MoonHeight = AccessTools.FieldRefAccess<GameCalendar, double>("moonSinDeltaCached");
    static readonly AccessTools.FieldRef<GameCalendar, double> MoonTurn = AccessTools.FieldRefAccess<GameCalendar, double>("moonTauCached");
    static readonly System.Func<GameCalendar, double, Vec3f> GameMoon = AccessTools.MethodDelegate<System.Func<GameCalendar, double, Vec3f>>(
        Patches.Need(typeof(GameCalendar), "GetMoonPosition", typeof(double)));
    static readonly AccessTools.FieldRef<TimeOfDayCondition, EntityActivitySystem> ConditionSystem = AccessTools.FieldRefAccess<TimeOfDayCondition, EntityActivitySystem>("vas");
    static readonly AccessTools.FieldRef<EntityActionBase, EntityActivitySystem> ActionSystem = AccessTools.FieldRefAccess<EntityActionBase, EntityActivitySystem>("vas");
    static readonly AccessTools.FieldRef<AiTaskBaseR, EntityAgent> TaskEntity = AccessTools.FieldRefAccess<AiTaskBaseR, EntityAgent>("entity");

    static ICoreClientAPI capi;

    public static bool On => Globe.Enabled && Globe.HasTimeZones;

    /// <summary>How many days the time at a place is ahead of the world's clock: from -0.5 to 0.5.</summary>
    public static double Ahead(double x, double z) => On ? Globe.Around(x, z) - 0.5 : 0;

    static double AheadAt(double x) => GameMath.Mod((x - Globe.West) / Globe.Period, 1) - 0.5;

    static double Ahead(Entity entity) => entity == null ? 0 : Ahead(entity.Pos.X, entity.Pos.Z);

    static double PlayerAhead => Ahead(capi?.World?.Player?.Entity);

    public static void StartClient(ICoreClientAPI api) => capi = api;

    public static void Stop() => capi = null;

    /// <summary>Where the player is, if the question is about that place.</summary>
    public static double? PlayerX(double z) => capi?.World?.Player?.Entity?.Pos is { } pos && Math.Abs(pos.Z - z) < 1 ? pos.X : null;

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(TimeZones), name));
        harmony.Patch(Patches.Need(typeof(GameCalendar), "GetDayLightStrength", typeof(double), typeof(double)), transpiler: Mine(nameof(MoonLightTranspiler)));
        harmony.Patch(Patches.Need(typeof(ModTemperature), "updateTemperature"), prefix: Mine(nameof(LocalTemperature)), finalizer: Mine(nameof(TemperatureDone)));
        // Animals and villagers get up and go to bed by the time where they are
        harmony.Patch(Patches.Need(typeof(AiTaskBase), "IsInValidDayTimeHours"), transpiler: Mine(nameof(HourTranspiler)));
        harmony.Patch(Patches.Need(typeof(AiTaskBaseR), "CheckDayTimeFrames"), transpiler: Mine(nameof(HourTranspiler)));
        harmony.Patch(Patches.Need(typeof(TimeOfDayCondition), "ConditionSatisfied"), transpiler: Mine(nameof(HourTranspiler)));
        harmony.Patch(Patches.Need(typeof(JumpAction), "Start"), transpiler: Mine(nameof(HourTranspiler)));
        // "/time set day" makes it day where the one who asks is
        var commands = AccessTools.TypeByName("Vintagestory.Server.CmdTime");
        foreach (var name in new[] { "cmdGetTime", "cmdTimeSet", "cmdTimeAdd", "cmdTimeSetMonth" })
        {
            harmony.Patch(Patches.Need(commands, name), prefix: Mine(nameof(CommandStarts)), finalizer: Mine(nameof(CommandDone)));
        }
        harmony.Patch(Patches.Need(typeof(GameCalendar), nameof(GameCalendar.SetDayTime)), prefix: Mine(nameof(SetLocalTime)));
        harmony.Patch(Patches.Need(typeof(GameCalendar), nameof(GameCalendar.PrettyDate)), prefix: Mine(nameof(CommandDate)));
    }

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(TimeZones), name));
        harmony.Patch(Patches.Need(typeof(ClientGameCalendar), "Update"), transpiler: Mine(nameof(MoonTranspiler)));
        harmony.Patch(Patches.Need(typeof(SurfaceMusicTrack), "GetPlayTestCode"), transpiler: Mine(nameof(HourTranspiler)));
        harmony.Patch(Patches.Need(typeof(DefaultShaderUniforms), "Update"), transpiler: Mine(nameof(DuskTranspiler)));
        harmony.Patch(Patches.Need(typeof(GameCalendar), nameof(GameCalendar.PrettyDate)), prefix: Mine(nameof(LocalDate)));
    }

    // ---- The sun ----

    /// <summary>Makes the calendar's rule for the sun follow the globe.</summary>
    public static SolarSphericalCoordsDelegate Around(SolarSphericalCoordsDelegate rule, IGameCalendar calendar) => (posX, posZ, yearRel, dayRel) =>
    {
        if (Globe.Islands) return OnIslands(rule, posX, posZ, yearRel, dayRel);
        if (!On) return rule(posX, posZ, yearRel, dayRel);
        var home = Globe.HomeStep(posX, posZ);
        var (x, z) = home.To(posX, posZ);
        double latitude = calendar.OnGetLatitude(z);
        float Day(double at) => (float)GameMath.Mod(dayRel + AheadAt(at), 1);
        if (Math.Abs(latitude) < NearPole) return rule(x, z, yearRel, Day(x));
        var place = SunNearPole(latitude, yearRel, Day(x));
        // Just past a pole the sun may not jump, so there it stands where it stood on the pole. See PoleTurn.
        if (home.Turn) place.AzimuthAngle = SunNearPole(Math.Sign(latitude), yearRel, Day(posX)).AzimuthAngle;
        return place;
    };

    static SolarSphericalCoords OnIslands(SolarSphericalCoordsDelegate rule, double posX, double posZ, float yearRel, float dayRel)
    {
        double latitude = Globe.Latitude(posX, posZ);
        float day = (float)GameMath.Mod(dayRel + Ahead(posX, posZ), 1);
        var asked = GlobeClimate.AskingFor;
        GlobeClimate.AskingFor = posX;
        try
        {
            var place = Math.Abs(latitude) < NearPole ? rule(posX, posZ, yearRel, day) : SunNearPole(latitude, yearRel, day);
            place.AzimuthAngle += (float)Globe.SkyTurn(posX, posZ);
            return place;
        }
        finally { GlobeClimate.AskingFor = asked; }
    }

    /// <summary>
    /// Over a pole you come out at another longitude, so at another time of day. The height of the sun, moon and stars is
    /// the same at every time there, but they stand in another direction. This says how much further they are turned.
    /// </summary>
    public static float PoleTurn(double fromX, double toX, bool north) =>
        On ? (float)(Tau * (AheadAt(toX) - AheadAt(fromX)) * (north ? 1 : -1)) : 0;

    /// <summary>The same sum as the game does, but written in a way that also works right at the pole.</summary>
    static SolarSphericalCoords SunNearPole(double latitude, float yearRel, float dayRel)
    {
        var place = Place(latitude, Math.Sin(-AxialTilt * Math.Cos(Tau * (yearRel + 10 / 365.0))), Tau * (dayRel - 0.5));
        return new SolarSphericalCoords((float)Math.Acos(GameMath.Clamp(place.Up, -1, 1)), (float)Math.Atan2(place.East, place.South));
    }

    /// <summary>Where something in the sky stands. sinHeight says how far north it is, turn how long ago it was at its highest.</summary>
    static (double East, double Up, double South) Place(double latitude, double sinHeight, double turn)
    {
        double angle = latitude * Math.PI / 2, cosHeight = Math.Sqrt(1 - sinHeight * sinHeight);
        return (-cosHeight * Math.Sin(turn),
            Math.Sin(angle) * sinHeight + Math.Cos(angle) * cosHeight * Math.Cos(turn),
            Math.Sin(angle) * cosHeight * Math.Cos(turn) - Math.Cos(angle) * sinHeight);
    }

    // ---- The moon ----

    static IEnumerable<CodeInstruction> MoonTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        Patches.Need(typeof(GameCalendar), "GetMoonPosition", typeof(double)), Patches.Need(typeof(TimeZones), nameof(MoonForPlayer)), "the moon");

    static IEnumerable<CodeInstruction> MoonLightTranspiler(IEnumerable<CodeInstruction> code)
    {
        var moon = Patches.Need(typeof(GameCalendar), "GetMoonPosition", typeof(double));
        foreach (var instruction in Patches.Swap(code, moon, Patches.Need(typeof(TimeZones), nameof(MoonAt)), "moonlight"))
        {
            if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, Patches.Need(typeof(TimeZones), nameof(MoonAt)))) yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return instruction;
        }
    }

    public static Vec3f MoonForPlayer(GameCalendar calendar, double z) => MoonAt(calendar, z, capi?.World?.Player?.Entity?.Pos.X ?? 0);

    public static Vec3f MoonAt(GameCalendar calendar, double z, double x)
    {
        if (!On && !Globe.Islands) return GameMoon(calendar, z);
        double latitude = Globe.Islands ? Globe.Latitude(x, z) : calendar.OnGetLatitude(z), sinHeight = MoonHeight(calendar);
        var place = Place(latitude, sinHeight, MoonTurn(calendar) + Tau * Ahead(x, z));
        if (Globe.Islands)
        {
            double turn = Globe.SkyTurn(x, z), sin = Math.Sin(turn), cos = Math.Cos(turn);
            place = (place.East * cos + place.South * sin, place.Up, place.South * cos - place.East * sin);
        }
        else if (Globe.HomeStep(x, z).Turn && Math.Abs(latitude) > NearPole)
        {
            // Like the sun: only as high as it should be, but where it stood on the pole
            var pole = Place(Math.Sign(latitude), sinHeight, MoonTurn(calendar) + Tau * AheadAt(x));
            double wider = Math.Sqrt((1 - place.Up * place.Up) / Math.Max(1e-9, 1 - pole.Up * pole.Up));
            place = (pole.East * wider, place.Up, pole.South * wider);
        }
        return new Vec3f((float)place.East, (float)place.Up, (float)place.South);
    }

    // ---- The stars ----

    /// <summary>
    /// Turns the stars like Mat4f.Rotate would, but by the time where the player is and around the true north.
    /// The game leans its stars a bit too far, which would show as a jump at a pole.
    /// </summary>
    public static float[] TurnStars(float[] output, float[] matrix, float angle, float[] axis)
    {
        var pos = capi?.World?.Player?.Entity?.Pos;
        if (!On || pos == null) return Mat4f.Rotate(output, matrix, angle, axis);
        float north = (float)(capi.World.Calendar.OnGetLatitude(pos.Z) * Math.PI / 2);
        return Mat4f.Rotate(output, matrix, angle + (float)(Tau * Ahead(pos.X, pos.Z)), new[] { 0, -GameMath.Sin(north), GameMath.Cos(north) });
    }

    // ---- Commands ----

    /// <summary>While someone uses a time command: how far ahead of the world's clock it is where they are.</summary>
    [ThreadStatic] static double? commandAhead;

    static void CommandStarts(TextCommandCallingArgs args)
    {
        var place = args.Caller.Entity?.Pos.XYZ ?? args.Caller.Pos;
        commandAhead = On && place != null ? Ahead(place.X, place.Z) : null;
    }

    static void CommandDone() => commandAhead = null;

    static void SetLocalTime(GameCalendar __instance, ref float wantHourOfDay)
    {
        if (commandAhead is { } ahead) wantHourOfDay = (float)GameMath.Mod(wantHourOfDay - ahead * __instance.HoursPerDay, __instance.HoursPerDay);
    }

    static bool CommandDate(GameCalendar __instance, ref string __result)
    {
        if (commandAhead is not { } ahead) return true;
        __result = DateAt(__instance, ahead);
        return false;
    }

    /// <summary>Short forms of "/time set day" and "/time set night".</summary>
    public static void AddCommands(ICoreServerAPI api)
    {
        foreach (var time in new[] { "day", "night" })
        {
            if (api.ChatCommands.Get(time) != null) continue;
            api.ChatCommands.Create(time).WithDescription($"Makes it {time} where you are. The same as /time set {time}").RequiresPrivilege(Privilege.time)
                .HandleWith(args => api.ChatCommands.Get("time").AllSubcommands.TryGetValue("set", out var set) ? Run(api, set, time, args) : TextCommandResult.Error("The game has no time command"));
        }
    }

    static TextCommandResult Run(ICoreServerAPI api, IChatCommand set, string time, TextCommandCallingArgs args)
    {
        TextCommandResult result = null;
        set.Execute(new TextCommandCallingArgs { Caller = args.Caller, LanguageCode = args.LanguageCode, RawArgs = new CmdArgs(time) }, done => result = done);
        return result ?? TextCommandResult.Deferred;
    }

    // ---- The clock ----

    /// <summary>Nights are colder than days.</summary>
    static void LocalTemperature(BlockPos pos, ref double hourOfDay)
    {
        if (Globe.Islands) GlobeClimate.AskingFor = pos.X + 0.5;
        if (On) hourOfDay = GameMath.Mod(hourOfDay + 24 * Ahead(pos.X + 0.5, pos.Z + 0.5), 24);
    }

    static void TemperatureDone() => GlobeClimate.AskingFor = null;

    /// <summary>Asks for the hour where the thing is that wants to know it, instead of the hour of the world's clock.</summary>
    static IEnumerable<CodeInstruction> HourTranspiler(IEnumerable<CodeInstruction> code)
    {
        var hour = Patches.Need(typeof(TimeZones), nameof(LocalHour));
        foreach (var instruction in Patches.Swap(code, AccessTools.PropertyGetter(typeof(IGameCalendar), nameof(IGameCalendar.HourOfDay)), hour, "the hour"))
        {
            if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, hour)) yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return instruction;
        }
    }

    static IEnumerable<CodeInstruction> DuskTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        AccessTools.PropertyGetter(typeof(IClientGameCalendar), nameof(IClientGameCalendar.Dusk)), Patches.Need(typeof(TimeZones), nameof(LocalDusk)), "dusk");

    public static float LocalHour(IGameCalendar calendar, object asking)
    {
        if (!On) return calendar.HourOfDay;
        double ahead = asking switch
        {
            AiTaskBase task => Ahead(task.entity),
            AiTaskBaseR task => Ahead(TaskEntity(task)),
            TimeOfDayCondition condition => Ahead(ConditionSystem(condition)?.Entity),
            EntityActionBase action => Ahead(ActionSystem(action)?.Entity),
            _ => PlayerAhead
        };
        return HourAt(calendar, ahead);
    }

    static float HourAt(IGameCalendar calendar, double ahead) => (float)GameMath.Mod(calendar.HourOfDay + ahead * calendar.HoursPerDay, calendar.HoursPerDay);

    public static bool LocalDusk(IClientGameCalendar calendar) => HourAt(calendar, PlayerAhead) > calendar.HoursPerDay / 2;

    /// <summary>The date and time that a player gets to see. On the far side of the globe the date changes, too.</summary>
    static bool LocalDate(GameCalendar __instance, ref string __result)
    {
        if (!On || __instance is not ClientGameCalendar) return true;
        __result = DateAt(__instance, PlayerAhead);
        return false;
    }

    public static string DateAt(IGameCalendar calendar, double ahead)
    {
        double days = Math.Max(0, calendar.TotalDays + ahead);
        int day = (int)days, minutes = (int)((days - day) * calendar.HoursPerDay * 60);
        int month = day % calendar.DaysPerYear / calendar.DaysPerMonth + 1;
        return Lang.Get("dateformat", day % calendar.DaysPerMonth + 1, Lang.Get("month-" + (EnumMonth)month), (day / calendar.DaysPerYear).ToString("0"), (minutes / 60).ToString("00"), (minutes % 60).ToString("00"));
    }
}
