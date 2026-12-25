using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// The view from space: high above the ground the sky turns black, and the land that is drawn block by block gives way to a
/// picture of the whole planet. On big planets you come away from it faster and faster, or it would take days to see all of it.
/// </summary>
public class Space : ModSystem, IRenderer
{
    /// <summary>Between these heights above the sea the land turns into the planet. In a higher world the clouds and mountains are higher too.</summary>
    public static double FadeStart => 900 + TallWorld.Higher;
    public static double FadeEnd => 1500 + TallWorld.Higher;
    /// <summary>From here on it is the whole planet.</summary>
    public static double WholeAt => 2600 + TallWorld.Higher;
    /// <summary>The game makes the sky darker from 1,000 blocks on, but only black at 31,000.</summary>
    const double DarkStart = 700, DarkRange = 1500;

    ICoreClientAPI capi;
    IShaderProgram shader;
    MeshRef quad;
    LoadedTexture picture;
    LandPicture shown;
    bool broken;

    /// <summary>After everything see-through, and before what you hold in your hand.</summary>
    public double RenderOrder => 0.6;
    public int RenderRange => 0;

    /// <summary>When the planet covers all land there is no need to draw that.</summary>
    public static bool CoversLand => Shown >= 1;
    /// <summary>How much of the planet has appeared, from 0 to 1.</summary>
    public static float Shown { get; private set; }
    /// <summary>How much thinner the clouds are, from 0 to 1. From above they would cover all the land, and make the sea white.</summary>
    public static float CloudsGone => Math.Max(Shown, thinner);
    static float thinner;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        Shown = 0;
        api.Event.ReloadShader += LoadShader;
        api.Event.RegisterRenderer(this, EnumRenderStage.AfterOIT, "vsglobe-space");
        api.Event.LeaveWorld += Forget;
    }

    bool LoadShader()
    {
        shader = capi.Shader.NewShaderProgram();
        shader.AssetDomain = "vsglobe";
        capi.Shader.RegisterFileShaderProgram("space", shader);
        if (shader.Compile()) return true;
        capi.Logger.Warning("[vsglobe] The shader for the view from space doesn't work here, so there will be none");
        shader = null;
        return true;
    }

    void Forget()
    {
        quad?.Dispose();
        quad = null;
        picture?.Dispose();
        picture = null;
        shown = null;
        Shown = 0;
    }

    public override void Dispose()
    {
        if (capi != null) Forget();
    }

    // ---- What you see ----

    /// <summary>How far the camera is above a ball with radius 1, so that its edge is where the horizon of the bent land is.</summary>
    public static double Above(double height, double strength) => Math.Sqrt(1 + 4 * strength * height) - 1;

    /// <summary>Which part of the globe is on that ball: 1 is all of it. Low down the land in the middle has the size of the real land.</summary>
    public static double Zoom(double height, double above, double period)
    {
        double near = Math.Min(2, height / Math.Max(above, 1e-6) / (period / GameMath.TWOPI));
        double t = GameMath.Clamp((height - FadeStart) / (WholeAt - FadeStart), 0, 1);
        t = t * t * (3 - 2 * t);
        return Math.Exp(Math.Log(near) * (1 - t));
    }

    /// <summary>Whether land is drawn up to the real horizon here. Then the planet has its real size until the land is gone.</summary>
    public static bool RealSize => WideView.Current is { Edge: > 0 };
    /// <summary>On such a planet it takes a bit longer until all of it is in sight.</summary>
    static double WholeOfBig => 4000 + TallWorld.Higher;

    /// <summary>The same as <see cref="Above"/> for a planet with its real size: from when the land is gone you come away from it faster and faster.</summary>
    public static double AboveReal(double height, double period, double viewDistance)
    {
        double real = height / (period / GameMath.TWOPI), t = GameMath.Clamp((height - FadeEnd) / (WholeOfBig - FadeEnd), 0, 1);
        if (t <= 0) return real;
        double usual = Above(height, Curve.Strength(height, period, viewDistance, 7500));
        return Math.Exp(GameMath.Lerp(Math.Log(real), Math.Log(Math.Max(usual, real)), t * t * (3 - 2 * t)));
    }

    /// <summary>The place under the camera on a globe with its axis along y, and east and north from there.</summary>
    public static (Vec3f Place, Vec3f East, Vec3f North) Axes(double around, double latitude)
    {
        double longitude = around * 2 * Math.PI, up = latitude * Math.PI / 2;
        double sin = Math.Sin(longitude), cos = Math.Cos(longitude), sinUp = Math.Sin(up), cosUp = Math.Cos(up);
        return (new Vec3f((float)(cosUp * sin), (float)sinUp, (float)(cosUp * cos)), new Vec3f((float)cos, 0, (float)-sin),
            new Vec3f((float)(-sinUp * sin), (float)cosUp, (float)(-sinUp * cos)));
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        Shown = thinner = 0;
        if (broken || shader == null || !Globe.Enabled || !Globe.Islands || capi.World.Player?.Entity is not { } player) return;
        double height = player.CameraPos.Y - capi.World.SeaLevel;
        thinner = GameMath.SmoothStep((float)GameMath.Clamp((height - 380 - TallWorld.Higher) / 220, 0, 1));
        AboveTheWeather(player.Pos.Dimension == 0 ? GameMath.SmoothStep((float)GameMath.Clamp((height - 300 - TallWorld.Higher) / 900, 0, 1)) : 0);
        // Ask in time, because making the picture takes a moment
        if (height < FadeStart) heightBefore = 0;
        if (height < FadeStart * 0.4) return;
        var land = PlanetBall.Land();
        if (height < FadeStart || land == null || player.Pos.Dimension != 0) return;
        try
        {
            Draw(player, height, land);
        }
        catch (Exception e)
        {
            broken = true;
            capi.Logger.Warning("[vsglobe] The view from space can't be drawn: {0}", e);
            if (ShaderProgramBase.CurrentShaderProgram == shader) shader.Stop();
        }
    }

    /// <summary>When it rains down there the game makes all air grey, and in space the whole sky would be grey as well.</summary>
    void AboveTheWeather(float part)
    {
        const string name = "vsglobe-space";
        var all = capi.Ambient.CurrentModifiers;
        if (part <= 0)
        {
            if (all.ContainsKey(name)) all.Remove(name);
            return;
        }
        // The last one counts most
        if (!all.ContainsKey(name) || all.GetKeyAtIndex(all.Count - 1) != name)
        {
            all.Remove(name);
            all[name] = new AmbientModifier().EnsurePopulated();
        }
        var clear = all[name];
        clear.FogDensity = WeightedFloat.New(0.0003f, part);
        clear.FogMin = WeightedFloat.New(0, part);
        clear.FlatFogDensity = WeightedFloat.New(0, part);
    }

    bool bigBefore;
    double heightBefore;
    int closeMap, smallMap, bigMap;

    /// <summary>Tells the shader about the finer pictures of the land around you.</summary>
    void NearMaps(bool big, double x, double z, double above)
    {
        var wide = big ? WideView.Current : null;
        (closeMap, smallMap, bigMap) = (wide?.Close.Texture ?? 0, wide?.Small.Texture ?? 0, wide?.Big.Texture ?? 0);
        shader.Uniform("closePlace", closeMap > 0 ? wide.Close.Place(x, z) : new Vec3f());
        shader.Uniform("smallPlace", smallMap > 0 ? wide.Small.Place(x, z) : new Vec3f());
        shader.Uniform("bigPlace", bigMap > 0 ? wide.Big.Place(x, z) : new Vec3f());
        shader.Uniform("around", (float)Globe.Period);
        // The map is a cylinder: away from the equator land is wider there than on a ball. While the land goes over into the ball it
        // has to be in the same place, and from further away you see the real shape
        double round = GameMath.Clamp(Math.Log(Math.Max(above, 1e-9) / 0.001) / Math.Log(200), 0, 1);
        double narrow = Globe.LidAt(z) != 0 ? 1 : Math.Cos(Globe.Latitude(x, z) * Math.PI / 2);
        shader.Uniform("narrow", big ? (float)GameMath.Lerp(narrow, 1, round * round * (3 - 2 * round)) : 1f);
    }

    void Draw(EntityPlayer player, double height, LandPicture land)
    {
        if (shown != land)
        {
            // One of another size needs a new place on the graphics card
            if (picture != null && (picture.Width, picture.Height) != land.Size)
            {
                picture.Dispose();
                picture = null;
            }
            picture ??= new LoadedTexture(capi);
            (picture.Width, picture.Height) = land.Size;
            capi.Render.LoadOrUpdateTextureFromRgba(land.WithWater(), true, 0, ref picture);
            shown = land;
        }
        quad ??= capi.Render.UploadMesh(new MeshData
        {
            xyz = new float[] { -1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0 }, Indices = new[] { 0, 1, 2, 0, 2, 3 },
            VerticesCount = 4, VerticesMax = 4, IndicesCount = 6, IndicesMax = 6, mode = EnumDrawMode.Triangles
        });
        var render = capi.Render;
        double x = player.CameraPos.X, z = player.CameraPos.Z;
        double strength = Curve.Strength(height, Globe.Period, ClientSettings.ViewDistance, FarLand.Reach), above = Above(height, strength);
        // Up there nothing changes any more. Only somebody who got there all at once hasn't seen any land yet
        bool big = height <= FadeEnd ? RealSize : heightBefore > FadeEnd - 200 ? bigBefore : WideView.Current?.Possible == true;
        (bigBefore, heightBefore) = (big, height);
        if (big) above = AboveReal(height, Globe.Period, ClientSettings.ViewDistance);
        double zoom = big ? 1 : Zoom(height, above, Globe.Period);
        // Land looks good up to there if it goes on to the horizon
        double from = big ? 1200 + TallWorld.Higher : FadeStart;
        float fade = GameMath.SmoothStep((float)GameMath.Clamp((height - from) / (FadeEnd - from), 0, 1));
        Shown = fade;
        var (place, east, north) = Axes(Globe.Around(x, z), Globe.Latitude(x, z));
        // The same turn as the sun and the stars, which go around slowly after you have crossed onto a polar island
        float sin = GameMath.Sin(Sky.Turn), cos = GameMath.Cos(Sky.Turn);

        render.GlToggleBlend(true);
        render.GLDepthMask(false);
        shader.Use();
        shader.UniformMatrix("projectionMatrix", render.CurrentProjectionMatrix);
        shader.UniformMatrix("viewMatrix", render.CameraMatrixOriginf);
        // In front of all land, which is always further down than this
        shader.Uniform("depthAt", (float)(height * 0.5));
        shader.Uniform("above", (float)above);
        shader.Uniform("zoom", (float)zoom);
        shader.Uniform("air", (float)Math.Min(0.05, above * 0.6));
        double cloudy = big ? GameMath.Clamp((above - 0.02) / 0.15, 0, 1) : GameMath.Clamp((zoom - 0.25) / 0.65, 0, 1);
        shader.Uniform("cloudsShown", (float)(cloudy * cloudy * (3 - 2 * cloudy)));
        NearMaps(big, x, z, above);
        shader.Uniform("fade", fade);
        shader.Uniform("sunPosition", capi.World.Calendar.SunPositionNormalized);
        shader.Uniform("place", place);
        shader.Uniform("east", east);
        shader.Uniform("north", north);
        shader.Uniform("mapNorth", new Vec2f(-sin, -cos));
        shader.Uniform("mapEast", new Vec2f(cos, -sin));
        shader.Uniform("cloudCover", GameMath.Clamp(capi.Ambient.BlendedCloudDensity, 0, 1));
        shader.Uniform("cloudTime", (float)(capi.World.Calendar.TotalHours * 0.004 % 1000));
        var (lightsFrom, lightsBest) = AuroraFrom(capi.World.Config.GetString("globalTemperature", "1").ToFloat(1));
        shader.Uniform("aurora", new Vec2f(lightsFrom, lightsBest));
        // As fast as the game's own
        shader.Uniform("auroraTime", (float)(capi.InWorldEllapsedMilliseconds / 5000.0 * capi.World.Calendar.SpeedOfTime / 60 % 5000));
        shader.BindTexture2D("planet", picture.TextureId, 0);
        // Without them any picture will do, as nobody looks at it
        shader.BindTexture2D("nearSmall", smallMap > 0 ? smallMap : picture.TextureId, 1);
        shader.BindTexture2D("nearBig", bigMap > 0 ? bigMap : picture.TextureId, 2);
        shader.BindTexture2D("nearClose", closeMap > 0 ? closeMap : picture.TextureId, 3);
        render.GlDisableCullFace();
        render.RenderMesh(quad);
        shader.Stop();
        render.GlEnableCullFace();
        render.GLDepthMask(true);
    }

    /// <summary>
    /// The game shows auroras at night where the ground is colder than 5 degrees below zero, and the most at 20 below. By our climate
    /// that is from some latitude on. From above the strongest part is a ring, as on a real planet.
    /// </summary>
    public static (float From, float Best) AuroraFrom(float warmth)
    {
        double first = 1 - (Climate.DescaleTemperature(-5) / Math.Max(warmth, 0.05) + 10) / 255;
        return first > 0.97 ? (1, 1) : ((float)Math.Max(first, 0.2), (float)Math.Max(first, 0.2) + 0.1f * (float)Math.Min(1, (1 - first) / 0.25));
    }

    // ---- The sky ----

    public static void ApplyClient(Harmony harmony)
    {
        foreach (string system in new[] { "SystemRenderNightSky", "SystemRenderSkyColor" })
        {
            harmony.Patch(Patches.Need(AccessTools.TypeByName("Vintagestory.Client.NoObf." + system), "OnRenderFrame3D"),
                transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Space), nameof(DarkSooner))));
        }
    }

    static IEnumerable<CodeInstruction> DarkSooner(IEnumerable<CodeInstruction> code)
    {
        foreach (var line in code)
        {
            string instead = line.opcode != OpCodes.Ldc_R8 ? null : (double)line.operand switch { 1000.0 => nameof(SkyDarkFrom), 30000.0 => nameof(SkyDarkOver), _ => null };
            if (instead == null) yield return line;
            else yield return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(Space), instead)).MoveLabelsFrom(line);
        }
    }

    public static double SkyDarkFrom() => Globe.Enabled && Globe.Islands ? DarkStart + TallWorld.Higher : 1000;
    public static double SkyDarkOver() => Globe.Enabled && Globe.Islands ? DarkRange : 30000;
}
