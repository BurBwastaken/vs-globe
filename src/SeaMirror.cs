using System;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// SheyderMod mirrors the sky, clouds and hills in water. Where water is, it reads from the game's picture of how far away the water
/// is, and that ends where the game's own land ends. So just before it starts, the far sea is added to that picture. Then the sea has
/// one and the same mirror up to the horizon.
/// </summary>
public static class SeaMirror
{
    /// <summary>Only the shader that makes the mirror picture asks for this.</summary>
    const string Sign = "ssr_gateRadius";
    static long last;

    /// <summary>Whether the far sea was added just now. If it wasn't, far land mirrors the sky by itself.</summary>
    public static bool Works => last != 0 && Environment.TickCount64 - last < 1000;

    /// <summary>Whether that mod's mirror now goes all the way up to the horizon, so far land has nothing to add.</summary>
    public static bool Exact { get; private set; }

    const string SeaUniform = "vsglobeSea", DepthUniform = "vsglobeSeaDepth";
    static readonly Vec4f sea = new();
    static readonly Vec2f depths = new();

    static FarLand land;
    static ILogger log;
    static bool told;

    internal static void Start(FarLand farLand, ILogger logger) => (land, log, last, told, Exact, lastKey) = (farLand, logger, 0, false, false, 0);

    internal static void BeforeUse(ShaderProgramBase __instance)
    {
        if (land == null || ShaderProgramBase.CurrentShaderProgram != null || !__instance.HasUniform(Sign) || !__instance.HasUniform("liquidDepth")) return;
        var buffers = ScreenManager.Platform.FrameBuffers;
        var water = buffers != null && buffers.Count > (int)EnumFrameBuffer.LiquidDepth ? buffers[(int)EnumFrameBuffer.LiquidDepth] : null;
        if (water == null) return;
        try
        {
            var mark = Smoothness.Mark.Now;
            bool added = AddSea(water);
            mark.Next("far sea in the mirror");
            if (!added) return;
            last = Environment.TickCount64;
            if (!told) log.Notification("[vsglobe] The far sea has the same mirror as the water close by");
            told = true;
        }
        catch (Exception e)
        {
            // Then it mirrors the sky the simple way
            log.Warning("[vsglobe] The far sea can't have the same mirror as the water close by: {0}", e);
            Start(null, null);
        }
    }

    static int buffer, array, unit, compare, asks;
    static readonly int[] view = new int[4];
    static bool writes, depth, blend, cull, scissor;
    static long lastKey;

    /// <summary>The other mod may be in the middle of its work, so everything has to be as it was afterwards.</summary>
    static bool AddSea(FrameBufferRef water)
    {
        // The same in every frame, see FarPicture.cs
        long key = HashCode.Combine(water.FboId, water.Width, water.Height);
        if (key != lastKey || ++asks >= 90)
        {
            (lastKey, asks) = (key, 0);
            (buffer, array) = (GL.GetInteger(GetPName.DrawFramebufferBinding), GL.GetInteger(GetPName.VertexArrayBinding));
            (unit, compare) = (GL.GetInteger(GetPName.ActiveTexture), GL.GetInteger(GetPName.DepthFunc));
            GL.GetInteger(GetPName.Viewport, view);
            writes = GL.GetBoolean(GetPName.DepthWritemask);
            (depth, blend) = (GL.IsEnabled(EnableCap.DepthTest), GL.IsEnabled(EnableCap.Blend));
            (cull, scissor) = (GL.IsEnabled(EnableCap.CullFace), GL.IsEnabled(EnableCap.ScissorTest));
        }
        try
        {
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, water.FboId);
            GL.Viewport(0, 0, water.Width, water.Height);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
            GL.Enable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            // Far sea is solid, and only water in front of something solid counts. This picture is coarser too, so a bit more where the
            // sea is seen at a flat angle
            GL.Enable(EnableCap.PolygonOffsetFill);
            GL.PolygonOffset(-2f, -16f);
            return land.DrawSea(water.Height);
        }
        finally
        {
            GL.PolygonOffset(0f, 0f);
            GL.Disable(EnableCap.PolygonOffsetFill);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, buffer);
            GL.Viewport(view[0], view[1], view[2], view[3]);
            GL.DepthMask(writes);
            GL.DepthFunc((DepthFunction)compare);
            Set(EnableCap.DepthTest, depth);
            Set(EnableCap.Blend, blend);
            Set(EnableCap.CullFace, cull);
            Set(EnableCap.ScissorTest, scissor);
            GL.BindVertexArray(array);
            GL.ActiveTexture((TextureUnit)unit);
        }
    }

    // ---- The last bit below the horizon ----

    /// <summary>
    /// That mod's picture of the water is four times as coarse as the screen, and it takes everything from about 1900 blocks on for
    /// "no water". So its mirror stopped in steps, a bit below the horizon. But the sea is a simple shape: from the bend and the height
    /// of the camera follows for every dot of the screen where the sea is. So close to the horizon it uses that.
    /// </summary>
    public static string ToTheHorizon(string code)
    {
        if (code.Contains(SeaUniform)) return code;
        string own = code.Replace("\r\n", "\n");
        const string ends = "0.99999)", further = "0.999998)";
        const string test = "    if (wd >= 0.99999) discard;\n    float sd = texture(sceneDepth, texcoord).r;\n    if (wd >= sd) discard;\n";
        const string look = "texture(ssrTex, texcoord + grad", strong = "* fogVis * rippleCut);";
        if (!own.Contains("ssrTex")) return own.Contains(Sign) && own.Contains("liquidDepth") ? own.Replace(ends, further) : code;
        int start = own.IndexOf("void main(", StringComparison.Ordinal);
        if (start < 0 || !own.Contains(test) || !own.Contains(look) || !own.Contains(strong) || !own.Contains("ssr_fogDensity") || !own.Contains("float viewDist ")) return code;
        own = own.Insert(start, Horizon + "\n");
        return Curve.AtTheTop(own
            .Replace(test, "    float sd = texture(sceneDepth, texcoord).r, seaPart = 1.0, seaLower = 0.0;\n    wd = globeSea(wd, sd, seaPart, seaLower);\n    if (wd >= 0.999998 || wd >= sd || seaPart <= 0.0) discard;\n")
            .Replace(look, "texture(ssrTex, texcoord - vec2(0.0, seaLower) + grad")
            // The mist goes by the real height, not by the bend, see CeilingFog.cs
            .Replace("worldPos.y - ssr_flatFogStart", "worldPos.y + " + Curve.Uniform + " * pow(max(0.0, length(worldPos.xz) - 8.0), 2.0) - ssr_flatFogStart")
            .Replace(strong, "* fogVis * rippleCut * seaPart * exp(-280.0 * pow(max(0.0, ssr_fogDensity - 0.002), 2.0) * max(0.0, viewDist - 250.0)));"),
            "\nuniform float " + Curve.Uniform + ";\nuniform vec4 " + SeaUniform + ";\nuniform vec2 " + DepthUniform + ";\n");
    }

    /// <summary>vsglobeSea: the bend, how high the camera is above the sea, and where far land ends. All 0 is no far sea.</summary>
    const string Horizon = """
        // The same distances as in farland.vsh
        float globeDepth(float away) {
            float near = min(away, 2000.0), there = (-vsglobeSeaDepth.x * near + vsglobeSeaDepth.y) / near;
            if (away > 2000.0) there = mix(there, 0.99999, 1.0 - 2000.0 / away);
            return 0.5 * there + 0.5;
        }

        // How far away the water is at this dot. seaPart: how much of the dot is below the horizon. seaLower: how much further down
        // on the screen to look for what it mirrors, because the picture of that is coarse too
        float globeSea(float wd, float sd, out float seaPart, out float seaLower) {
            seaPart = 1.0;
            seaLower = 0.0;
            vec3 eye = normalize(nvec3(ssr_invProj * vec4(texcoord * 2.0 - 1.0, 0.5, 1.0)));
            vec3 look = mat3(ssr_invModelView) * eye;
            float flatPart = max(length(look.xz), 0.0001), steep = -look.y / flatPart;
            float dotSteep = max(length(vec2(dFdx(steep), dFdy(steep))), 0.000001);
            float bend = vsglobeSea.x, above = vsglobeSea.y, end = 0.97 * vsglobeSea.z;
            if (bend <= 0.0 || above < 1.0) return wd;

            // The horizon: where a line from the eye only just touches the sea, which starts to bend 8 blocks away
            float horizon = sqrt(256.0 * bend * bend + 4.0 * bend * above) - 16.0 * bend, last = 8.0 + horizon / (2.0 * bend);
            if (last > end) {
                last = end;
                horizon = (above + bend * (end - 8.0) * (end - 8.0)) / end;
            }
            float below = (steep - horizon) / dotSteep;
            if (below > 24.0) return wd;

            // Something closer, such as a lake in the hills, has nothing to do with this sea
            if (below <= 0.0) steep = horizon;
            float down = above - 8.0 * steep, straight = -eye.z / flatPart;
            float away = min(8.0 + 2.0 * down / (steep + sqrt(max(steep * steep - 4.0 * bend * down, 0.0))), last);
            if (sd < globeDepth(0.9 * away * straight)) return wd;
            seaPart = clamp(0.5 + 0.7 * below, 0.0, 1.0);
            bool wet = false;
            float dotHigh = 1.0 / float(textureSize(sceneDepth, 0).y);
            for (int i = 0; i < 6; i++) wet = wet || texture(liquidDepth, texcoord - vec2(0.0, 6.0 * float(i) * dotHigh)).r < 0.999998;
            if (!wet) return 1.0;
            seaLower = max(0.0, 16.0 - below) * dotHigh;
            // Far sea is solid, and only what is in front of it counts
            return globeDepth(0.97 * away * straight);
        }
        """;

    internal static void Send(ShaderProgramBase program)
    {
        if (!program.HasUniform(SeaUniform)) return;
        bool on = false;
        if (Works && land != null) on = land.SeaNow(sea, depths);
        if (!on) (sea.X, sea.Y, sea.Z, sea.W) = (0, 0, 0, 0);
        program.Uniform(SeaUniform, sea);
        program.Uniform(DepthUniform, depths);
        Exact = on;
    }

    static void Set(EnableCap what, bool on)
    {
        if (on) GL.Enable(what);
        else GL.Disable(what);
    }
}
