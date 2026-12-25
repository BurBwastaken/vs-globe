using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// Bends far land downwards on screen, more the higher you are. Only the picture changes: blocks stay
/// where they are. Nothing within a few blocks of you bends, so building feels normal.
/// </summary>
public class Curve : ModSystem, IRenderer
{
    public class Settings
    {
        /// <summary>Strength in percent. 0 is flat, 100 is normal.</summary>
        public int CurvePercent = 100;
        /// <summary>How far away land is drawn, in blocks. 0 is no further than the game does.</summary>
        public int FarBlocks = 4096;
        /// <summary>Whether far land also shows places where you haven't been yet.</summary>
        public bool FarAhead = true;
        /// <summary>How thick the haze over far land is, in percent. 0 is none.</summary>
        public int HazePercent = 100;
        /// <summary>Whether the clouds go on for as far as far land.</summary>
        public bool FarClouds = true;
        /// <summary>Whether clouds throw shadows on far land.</summary>
        public bool CloudShadows = true;
        /// <summary>Whether far land has smooth edges, which takes the graphics card a bit more work.</summary>
        public bool SmoothFar = true;
        /// <summary>The same for the edges of the game's own land.</summary>
        public bool SmoothNear = true;

        public void Normal()
        {
            var normal = new Settings();
            (CurvePercent, FarBlocks, FarAhead) = (normal.CurvePercent, normal.FarBlocks, normal.FarAhead);
            (HazePercent, FarClouds, CloudShadows, SmoothFar, SmoothNear) = (normal.HazePercent, normal.FarClouds, normal.CloudShadows, normal.SmoothFar, normal.SmoothNear);
        }
    }

    public const int MostPercent = 300, MostHaze = 200;

    const string SettingsFile = "vsglobe-client.json";
    /// <summary>No bend this close to the player.</summary>
    public const float FlatBlocks = 8;
    internal const string Uniform = "globeCurve";
    const string FarUniform = "vsglobeFarLand";
    internal const string DipUniform = "globeDip";

    const string Function = "\nuniform float " + Uniform + ";\n"
        + "vec4 bendGlobe(vec4 pos) {\n"
        + "\tfloat away = max(0.0, length(pos.xz) - 8.0);\n"
        + "\tpos.y -= " + Uniform + " * away * away;\n"
        + "\treturn pos;\n"
        + "}\n";

    /// <summary>How much everything is lowered: this times the squared distance in blocks. 0 while menus are drawn.</summary>
    static float current;
    static float wanted;
    public static float Bend => current;
    /// <summary>How far below level the horizon is, seen from where the player is: 0 on the ground, close to 1 almost straight down.</summary>
    static float dip;
    /// <summary>How many blocks away the horizon is, with some hills behind it.</summary>
    public static float Horizon { get; private set; } = 4096;

    static readonly AccessTools.FieldRef<FrustumCulling, Plane[]> Planes = AccessTools.FieldRefAccess<FrustumCulling, Plane[]>("frustum");

    ICoreClientAPI capi;
    Settings settings;
    SettingsScreen screen;
    double height;
    MenuStart menus;

    public double RenderOrder => -0.4;
    public int RenderRange => 0;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(Curve), name));
        harmony.Patch(Patches.Need(typeof(ShaderRegistry), "LoadShader"), postfix: Mine(nameof(AddBend)));
        harmony.Patch(Patches.Need(typeof(ShaderProgramBase), "Use"), postfix: Mine(nameof(SendCurve)));
        harmony.Patch(Patches.Need(typeof(ShaderProgramBase), "Use"), prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(SeaMirror), nameof(SeaMirror.BeforeUse))));
        harmony.Patch(Patches.Need(typeof(FrustumCulling), "CalcFrustumEquations", typeof(BlockPos), typeof(double[]), typeof(double[])), postfix: Mine(nameof(SeeBentLand)));
        harmony.Patch(Patches.Need(typeof(MatrixToolsd), "Project"), prefix: Mine(nameof(BendLabel)));
        Clouds.ApplyClient(harmony);
        Space.ApplyClient(harmony);
        OtherShaders.ApplyClient(harmony);
        CloudsInFront.ApplyClient(harmony);
        CeilingFog.ApplyClient(harmony);
    }

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        client = (ClientMain)api.World;
        OtherShaders.Start(api);
        try { settings = api.LoadModConfig<Settings>(SettingsFile); }
        catch (Exception e) { api.Logger.Warning("[vsglobe] Could not read {0}: {1}", SettingsFile, e.Message); }
        settings ??= new Settings();
        Use();
        menus = new MenuStart();
        api.Event.RegisterRenderer(this, EnumRenderStage.Before, "vsglobe-curve");
        api.Event.RegisterRenderer(menus, EnumRenderStage.Ortho, "vsglobe-curve-menus");
        CloudsInFront.Start();
        CeilingFog.Start(api);
        api.Event.LevelFinalize += LoadShaders;
        api.ChatCommands.GetOrCreate("globe").BeginSubCommand("curve")
            .WithDescription("How strongly far land bends away, in percent. 0 is flat, 100 is normal, 300 is the most.")
            .WithArgs(api.ChatCommands.Parsers.OptionalInt("percent", -1))
            .HandleWith(OnCommand)
            .EndSubCommand()
            .BeginSubCommand("settings")
            .WithDescription("Opens the window with the settings for how the globe looks")
            .HandleWith(_ =>
            {
                // The chat closes after a command, and would take the mouse with it
                api.Event.EnqueueMainThreadTask(() => screen.TryOpen(), SettingsScreen.Key);
                return TextCommandResult.Success();
            })
            .EndSubCommand();
        screen = new SettingsScreen(api, this);
        api.Input.RegisterHotKey(SettingsScreen.Key, "Globe settings", GlKeys.M, HotkeyType.GUIOrOtherControls, shiftPressed: true);
        api.Input.SetHotKeyHandler(SettingsScreen.Key, _ => screen.IsOpened() ? screen.TryClose() : screen.TryOpen());
    }

    /// <summary>The game made its shaders before the mod was there.</summary>
    void LoadShaders()
    {
        if (!Globe.Enabled) return;
        if (!capi.Shader.ReloadShaders()) capi.Logger.Warning("[vsglobe] Not all shaders loaded, see the lines above");
    }

    /// <summary>The settings now. After a change call <see cref="Use"/>, and <see cref="Save"/> when it has to stay.</summary>
    public Settings Now => settings;

    public void Use()
    {
        int far = GameMath.Clamp(settings.FarBlocks, 0, FarLand.Most);
        bool clouds = FarLand.Wanted != far || Clouds.Far != settings.FarClouds;
        FarLand.Wanted = far;
        FarLand.Ahead = settings.FarAhead;
        FarLand.Haze = GameMath.Clamp(settings.HazePercent, 0, MostHaze) / 100f;
        Clouds.Far = settings.FarClouds;
        Clouds.Shadows = settings.CloudShadows;
        FarLand.Smooth = settings.SmoothFar;
        NearPicture.Wanted = settings.SmoothNear;
        if (clouds) Clouds.Resize();
    }

    public void Save() => capi.StoreModConfig(settings, SettingsFile);

    public void SetFar(int blocks)
    {
        settings.FarBlocks = blocks;
        Use();
        Save();
    }

    public void SetAhead(bool on)
    {
        settings.FarAhead = on;
        Use();
        Save();
    }

    TextCommandResult OnCommand(TextCommandCallingArgs args)
    {
        int percent = (int)args[0];
        if (percent >= 0)
        {
            settings.CurvePercent = Math.Min(percent, MostPercent);
            Save();
        }
        return TextCommandResult.Success("The curve is at " + settings.CurvePercent + " percent. Change it with '.globe curve 150' for example.");
    }

    /// <summary>
    /// The bend for a height above the sea. The planet looks about as big as it is, but on small globes
    /// that would be like standing on a football, so there it is flatter than the real thing.
    /// </summary>
    public static double Strength(double height, double period, double viewDistance, double far = 0)
    {
        double real = period / GameMath.TWOPI;
        double low = Math.Max(GameMath.Clamp(real, 2500, 16000), viewDistance * 5);
        double high = Math.Max(GameMath.Clamp(real / 8, 350, 2000), viewDistance * 0.9);
        double t = GameMath.SmoothStep(GameMath.Clamp((height - 5) / 135, 0, 1));
        double strength = GameMath.Lerp(0.5 / low, 0.5 / high, t);
        if (far <= viewDistance * 1.2) return strength;
        // With far land the horizon can be further away. So bend only as much as hides where the far land ends
        // Hills behind the horizon count less the further away it is
        double horizon = far * GameMath.Lerp(0.6, 0.77, GameMath.Clamp((far - 12000) / 28000, 0, 1));
        return Math.Min(strength, Math.Max(0.5 / Math.Max(real, 16000), 2 * Math.Max(height, 5) / (2 * horizon * horizon)));
    }

    public static double Drop(double distance, double strength)
    {
        double away = Math.Max(0, distance - FlatBlocks);
        return strength * away * away;
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        var player = capi.World.Player?.Entity;
        if (!Globe.Enabled || player == null)
        {
            current = wanted = dip = 0;
            return;
        }
        // Follow slowly, so that jumping doesn't make the land wobble
        double now = Math.Max(0, player.CameraPos.Y - capi.World.SeaLevel);
        height = Math.Abs(now - height) > 80 ? now : height + (now - height) * Math.Min(1, deltaTime * 1.5);
        wanted = (float)(Strength(height, Globe.Period, ClientSettings.ViewDistance, FarLand.Reach) * settings.CurvePercent / 100);
        current = wanted;
        Horizon = (float)HorizonFor(height, wanted, 40);
        dip = (float)DipFor(height, wanted, Math.Max(ClientSettings.ViewDistance, FarLand.Reach));
    }

    /// <summary>How far you can see land that is this high, over the bend.</summary>
    public static double HorizonFor(double height, double strength, double hills) =>
        strength <= 0 ? 1e6 : (Math.Sqrt(Math.Max(height, 2)) + Math.Sqrt(hills)) / Math.Sqrt(strength);

    /// <summary>The land ends at the horizon or where nothing further is drawn, whatever comes first.</summary>
    public static double DipFor(double height, double strength, double drawn)
    {
        if (height <= 0) return 0;
        double away = Math.Min(drawn, strength <= 0 ? drawn : Math.Sqrt(height / strength));
        double down = (height + strength * away * away) / Math.Max(1, away);
        return down / Math.Sqrt(1 + down * down);
    }

    /// <summary>Menus use the same shaders with pixels instead of blocks.</summary>
    class MenuStart : IRenderer
    {
        public double RenderOrder => -1;
        public int RenderRange => 0;
        public void OnRenderFrame(float deltaTime, EnumRenderStage stage) => current = 0;
        public void Dispose() { }
    }

    // ---- Changes to the game ----

    static void AddBend(ShaderProgram program, EnumShaderType shaderType)
    {
        var shader = (shaderType switch { EnumShaderType.VertexShader => program?.VertexShader, EnumShaderType.FragmentShader => program?.FragmentShader, _ => null }) as Shader;
        if (shader?.Code is not { } code || program.PassName == null) return;
        shader.Code = shaderType == EnumShaderType.VertexShader ? AddBendTo(code, program.PassName) : OtherShaders.Fragment(code, program.PassName, false, client?.Logger);
        if (shader.Code != code) OtherShaders.Remember(shader, code);
    }

    /// <summary>Plants at the end of the view fade into the colour of the sky. In front of far land that is a pale ring, so there they just end.</summary>
    public static string KeepPlants(string code)
    {
        const string fade = "if (haxyFade > 0)";
        return code.Contains(FarUniform) || !code.Contains(fade) ? code
            : AtTheTop(code.Replace(fade, "if (haxyFade > 0 && " + FarUniform + " <= 0.0)"), "\nuniform float " + FarUniform + ";\n");
    }

    /// <summary>
    /// The sky is lightest at eye level. High above a globe the horizon is lower than that, and the light band has to go down with
    /// it, or the planet lies in a dark blue sky without any air around it.
    /// </summary>
    public static string LowerSky(string code)
    {
        const string level = "vec3 V2 = normalize(vec3(skyPosition.x, skyPosition.y + sealevelOffsetFactor * playerToSealevelOffset, skyPosition.z));";
        return code.Contains(DipUniform) || !code.Contains(level) ? code
            : AtTheTop(code.Replace(level, level + " if (" + DipUniform + " > 0.0) V2 = normalize(normalize(skyPosition) + vec3(0.0, " + DipUniform + ", 0.0));"), "\nuniform float " + DipUniform + ";\n");
    }

    /// <summary>
    /// Most things in the world already go through the game's own "global warping", so the bend goes at
    /// the end of that. Water, quad particles, lightning, clouds and moving machine parts don't, so they get their own.
    /// </summary>
    public static string AddBendTo(string code, string name)
    {
        code = DustCloud.SoftRim(code);
        if (code.Contains("bendGlobe(")) return code;
        string bent = Regex.Replace(code, @"(vec4\s+applyGlobalWarping\s*\(\s*vec4\s+worldPos\s*\)\s*\{.*?\n)(\s*)return worldPos;(\s*\})", "$1$2return bendGlobe(worldPos);$3", RegexOptions.Singleline);
        bent = name switch
        {
            "chunkliquid" or "chunkliquiddepth" => MurkyFromHigh(Before(bent, "vec4 cameraPos = modelViewMatrix * worldPos;", "worldPos = bendGlobe(worldPos);\n\t")),
            "instanced" => Before(bent, "vec4 cameraPos = modelViewMatrix * worldPos;", "worldPos = bendGlobe(worldPos);\n\t"),
            // The flat clouds. These have a small bend of their own, which this takes the place of
            "clouds" => bent.Replace("vexPos.y -= max(length(vexPos.xz + windOffset.xz) / 10 - 50, 0);",
                "if (" + Uniform + " > 0.0) vexPos.y = bendGlobe(vec4(vexPos + windOffset, 1.0)).y; else vexPos.y -= max(length(vexPos.xz + windOffset.xz) / 10 - 50, 0);"),
            "particlesquad" => bent.Replace("mvmat[3] = mvmat * vec4(particlePosition, 1.0);", "mvmat[3] = mvmat * bendGlobe(vec4(particlePosition, 1.0));"),
            _ => bent,
        };
        bent = TallWorld.LessColdIn(bent);
        if (bent == code) return code;
        string mist = name is "clouds" or "particlesquad" or "particlescube" ? "" : CeilingFog.Flat(ref bent);
        return AtTheTop(bent, Function + mist);
    }

    /// <summary>
    /// The game's water is clear when you look straight down. From high up that made a dark disc in the sea, as far as the view
    /// distance goes, because far land doesn't know what is under water. So the higher you are, the less you see through it.
    /// </summary>
    static string MurkyFromHigh(string code)
    {
        const string high = "smoothstep(30.0, 110.0, -worldPos.y)";
        return code.Replace("fresnel = max(0.2, ", "fresnel = max(max(0.2, 1.4 * " + high + "), ")
            .Replace("rgba.a = clamp(0.8*fresnel, 0, 2);", "rgba.a = clamp((0.8 + 1.4 * " + high + ") * fresnel, 0.0, 3.5);");
    }

    internal static string AtTheTop(string code, string added)
    {
        // The version and extension lines have to stay first
        int start = 0;
        foreach (Match line in Regex.Matches(code, @"^[ \t]*#(version|extension)[^\n]*", RegexOptions.Multiline)) start = line.Index + line.Length;
        return code.Insert(start, added);
    }

    static string Before(string code, string line, string added) => code.Replace(line, added + line);

    static void SendCurve(ShaderProgramBase __instance)
    {
        if (__instance.HasUniform(Uniform)) __instance.Uniform(Uniform, current);
        if (__instance.HasUniform(FarUniform)) __instance.Uniform(FarUniform, FarLand.Reach > ClientSettings.ViewDistance ? 1f : 0f);
        if (__instance.HasUniform(DipUniform)) __instance.Uniform(DipUniform, dip);
        TallWorld.Send(__instance);
        Clouds.SendDepth(__instance);
        CeilingFog.Send(__instance);
        DustCloud.Send(__instance);
        OtherShaders.Send(__instance);
    }

    /// <summary>Land that is too high to be on screen can bend down into it, so look a bit further up for land to draw.</summary>
    static void SeeBentLand(FrustumCulling __instance)
    {
        if (current <= 0) return;
        double drop = Drop(Math.Sqrt(__instance.ViewDistanceSq), current);
        var planes = Planes(__instance);
        for (int i = 0; i < planes.Length; i++)
        {
            if (planes[i].normalY < 0) planes[i].D -= planes[i].normalY * drop;
        }
    }

    static ClientMain client;
    internal static double[] Projection => client?.PerspectiveProjectionMat;

    /// <summary>Name tags and floating windows are placed over a spot in the world.</summary>
    static void BendLabel(ref Vec3d pos, double[] projection)
    {
        var camera = client?.EntityPlayer?.CameraPos;
        if (wanted <= 0 || camera == null || projection != client.PerspectiveProjectionMat) return;
        double drop = Drop(Math.Sqrt((pos.X - camera.X) * (pos.X - camera.X) + (pos.Z - camera.Z) * (pos.Z - camera.Z)), wanted);
        if (drop > 0) pos = new Vec3d(pos.X, pos.Y - drop, pos.Z);
    }

    public override void Dispose()
    {
        if (capi == null) return;
        capi.Event.UnregisterRenderer(this, EnumRenderStage.Before);
        capi.Event.UnregisterRenderer(menus, EnumRenderStage.Ortho);
        current = wanted = dip = 0;
        FlattenShaders();
        NearPicture.Leave();
        capi = null;
        client = null;
    }

    /// <summary>The next world may not have this mod, but keeps using the same shaders.</summary>
    void FlattenShaders()
    {
        if (ShaderProgramBase.CurrentShaderProgram != null) return;
        try
        {
            // Leaving a world resets the shared shader values, and Use() would then give the graphics driver
            // an empty list of 40 rectangles. That kills the game on the spot, before the world is saved.
            ScreenManager.Platform.ShaderUniforms.ColorMapRects4 ??= new float[160];
            foreach (var program in AccessTools.StaticFieldRefAccess<ShaderRegistry, ShaderProgram[]>("shaderPrograms"))
            {
                if (program == null || program.Disposed || !program.HasUniform(Uniform) && !program.HasUniform(DipUniform) && !program.HasUniform(OtherShaders.EdgeUniform)) continue;
                program.Use();
                if (program.HasUniform(Uniform)) program.Uniform(Uniform, 0f);
                if (program.HasUniform(DipUniform)) program.Uniform(DipUniform, 0f);
                if (program.HasUniform(FarUniform)) program.Uniform(FarUniform, 0f);
                if (program.HasUniform(OtherShaders.EdgeUniform)) program.Uniform(OtherShaders.EdgeUniform, 0f);
                if (program.HasUniform(Clouds.DepthUniform)) program.Uniform(Clouds.DepthUniform, 0f);
                program.Stop();
            }
        }
        catch (Exception e)
        {
            capi.Logger.Warning("[vsglobe] Could not flatten the shaders again: {0}", e.Message);
        }
        finally
        {
            ShaderProgramBase.CurrentShaderProgram?.Stop();
        }
    }
}
