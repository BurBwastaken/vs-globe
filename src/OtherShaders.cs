using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// Makes this mod work together with mods that change how the game looks. They all change the same shaders, so this looks at every
/// shader just before it goes to the graphics card, when all the other mods are done with it.
/// </summary>
public static class OtherShaders
{
    internal const string EdgeUniform = "vsglobeLandEnd";
    const string FloatingUniform = "vsglobeFloating";
    /// <summary>While the plants that float on water are drawn. The game does that after everything else.</summary>
    static bool floating;
    /// <summary>Without an end: the game's own land doesn't have to fade away, because far land goes on behind it.</summary>
    const float NoEnd = 1e9f;

    static ILogger log;
    static bool agx, sheyder;
    static long lookedAt;
    static DateTime written;

    /// <summary>How much of the sky water mirrors when you look along it, with SheyderMod. Far sea has to do the same.</summary>
    public static float Mirror { get; private set; }

    /// <summary>Shaders this mod has changed: how they were before, and after.</summary>
    static readonly ConditionalWeakTable<Shader, string[]> changed = new();
    static readonly HashSet<string> told = new();
    static bool again;
    static readonly AccessTools.FieldRef<Shader, string> FileName = AccessTools.FieldRefAccess<Shader, string>("Filename");
    static string NameOf(Shader shader) => FileName(shader) ?? "";

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name, int priority) => new(AccessTools.DeclaredMethod(typeof(OtherShaders), name)) { priority = priority };
        harmony.Patch(Patches.Need(typeof(ClientPlatformWindows), "CompileShader"), prefix: Mine(nameof(LastLook), Priority.Last), postfix: Mine(nameof(OrWithoutUs), Priority.First));
        harmony.Patch(Patches.Need(typeof(ChunkRenderer), "RenderAfterOIT"), prefix: Mine(nameof(Float), Priority.First), finalizer: Mine(nameof(NoLonger), Priority.Last));
    }

    public static void Start(ICoreClientAPI api)
    {
        log = api.Logger;
        agx = api.ModLoader.IsModEnabled("drtagx");
        sheyder = api.ModLoader.IsModEnabled("sheydermod");
        (written, lookedAt, Mirror) = (default, 0, 0);
        told.Clear();
    }

    /// <summary>What the player has chosen in the other mod can change while playing.</summary>
    public static void Update()
    {
        if (!sheyder || Environment.TickCount64 - lookedAt < 3000) return;
        lookedAt = Environment.TickCount64;
        try
        {
            string file = Path.Combine(GamePaths.ModConfig, "sheydermod.json");
            var now = File.GetLastWriteTimeUtc(file);
            if (now == written) return;
            Mirror = MirrorIn(File.ReadAllText(file));
            written = now;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException or FormatException or InvalidCastException)
        {
            // It is being written, or looks different from what this mod knows. Then far sea just doesn't mirror
        }
    }

    public static float MirrorIn(string settings)
    {
        var water = JObject.Parse(settings)["Water"];
        return water?.Value<bool?>("Enabled") == true ? Math.Clamp(water.Value<float?>("Strength") ?? 1, 0, 1) : 0;
    }

    internal static void Remember(Shader shader, string before) => changed.AddOrUpdate(shader, new[] { before, shader.Code });

    static void Float() => floating = true;
    static void NoLonger() => floating = false;

    static void LastLook(Shader shader, out string __state)
    {
        __state = shader?.Code;
        if (again || __state == null) return;
        try
        {
            string name = Path.GetFileNameWithoutExtension(NameOf(shader));
            shader.Code = shader.Type switch
            {
                EnumShaderType.VertexShader => Vertex(__state, name),
                EnumShaderType.FragmentShader => Fragment(__state, name, agx, log),
                _ => __state,
            };
        }
        catch (Exception e)
        {
            shader.Code = __state;
            Tell(NameOf(shader), "Could not look at the shader " + NameOf(shader) + ": " + e.Message);
        }
    }

    /// <summary>A world without its ground is far worse than one that doesn't bend. So if a shader doesn't work, try it without the changes of this mod.</summary>
    static void OrWithoutUs(ClientPlatformWindows __instance, Shader shader, string __state, ref bool __result)
    {
        if (__result || again || __state == null) return;
        again = true;
        try
        {
            var tries = new List<string>();
            if (shader.Code != __state) tries.Add(__state);
            if (changed.TryGetValue(shader, out var ours) && ours[1] == __state) tries.Add(ours[0]);
            string code = shader.Code;
            foreach (string without in tries)
            {
                shader.Code = without;
                if (!__instance.CompileShader(shader)) continue;
                __result = true;
                Tell(NameOf(shader), "The shader " + NameOf(shader) + " only works without the changes for the globe, because of another mod. So what it draws won't bend");
                return;
            }
            shader.Code = code;
        }
        finally { again = false; }
    }

    static void Tell(string about, string message)
    {
        if (told.Add(about ?? "")) log?.Warning("[vsglobe] {0}", message);
    }

    // ---- What changes in which shader ----

    public static string Vertex(string code, string name) => Ground(name, ForAgx(Rain(Curve.AddBendTo(code, name))));

    static string Ground(string name, string code) => name is "chunkopaque" or "chunktopsoil" ? NearPicture.Inside(code) : code;

    public static string Fragment(string code, string name, bool agx, ILogger logger = null)
    {
        code = DustCloud.SoftRim(code);
        if (name == "cloudvolumetric") code = Clouds.AddGlobe(code, logger);
        if (name == "cloudmap") code = Clouds.TurnWaves(code);
        if (name is "clouds" or "cloudvolumetric") code = Clouds.FadeInSpace(code);
        if (name != "clouds" && name != "cloudmap") code = Curve.LowerSky(code);
        if (name == "chunkopaque") code = Floating(Curve.KeepPlants(code));
        if (name == "vfscatter") code = Shafts(code);
        if (name is "ssr" or "ssrcomposite") code = SeaMirror.ToTheHorizon(code);
        if (name == "farland" && code.Contains("vec4 applyWorldFog(") && !code.Contains("DRT_FOG_TRANSPORT")) code = Define(code, "WORLDFOG");
        if (name == "space" && agx) code = Define(code, "AGX");
        return Ground(name, ForAgx(WholeNumbers(code)));
    }

    /// <summary>
    /// Water lilies stayed bright green in thick rain. The game leaves the fog out for what is under water, because the water gets it,
    /// and from a distance a lily seems to be just under it. With SheyderMod, only what is drawn before the water gets its light and fog
    /// afterwards. Lilies are always on the water and drawn last, so they need neither.
    /// </summary>
    public static string Floating(string code)
    {
        if (code.Contains(FloatingUniform)) return code;
        string own = Regex.Replace(code, @"float murkiness\s*=\s*getUnderwaterMurkiness\(\);", "float murkiness = " + FloatingUniform + " > 0.0 ? 0.0 : getUnderwaterMurkiness();")
            .Replace("if (deferredMode > 0)", "if (deferredMode > 0 && " + FloatingUniform + " <= 0.0)");
        return own == code ? code : Curve.AtTheTop(own, "\nuniform float " + FloatingUniform + ";\n");
    }

    static string Define(string code, string name) => code.Contains("#define " + name + " ") ? code : Curve.AtTheTop(code, "\n#define " + name + " 1\n");

    /// <summary>
    /// DRT AgX asks for a newer kind of shader, and in that a whole number can become two kinds of broken number. Dark Vision mixes
    /// the two, so the graphics card refuses all shaders of the ground, and the whole world is see-through.
    /// </summary>
    public static string WholeNumbers(string code) => !code.Contains("vec3 applyDesaturation(") ? code : code
        .Replace("mix(1, 0.7, smoothstep(", "mix(1.0, 0.7, smoothstep(")
        .Replace("smoothstep(0, 0.6, lightLevel)", "smoothstep(0.0, 0.6, lightLevel)");

    /// <summary>
    /// DRT AgX has its own sky and its own air. The game's land goes over into the sky where it ends, which would be a pale ring in
    /// front of far land. And the light band of the sky has to go down with the horizon, see <see cref="Curve.LowerSky"/>.
    /// </summary>
    public static string ForAgx(string code)
    {
        if (!code.Contains("#define DRT_FOG_TRANSPORT")) return code;
        string top = "";
        if (!code.Contains(EdgeUniform) && code.Contains("drtFogEnvironment.z"))
        {
            code = code.Replace("drtFogEnvironment.z", "max(drtFogEnvironment.z, " + EdgeUniform + ")");
            top += "uniform float " + EdgeUniform + ";\n";
        }
        const string sky = "vec2 drtSkyCoordinates(vec3 direction) {\n    direction = normalize(direction);";
        const string air = "vec3 endpoint = normalize(direction) * 8000.0;";
        if (!code.Contains("globeSky("))
        {
            string plain = code.Contains(sky) ? code : code.Replace("\r\n", "\n");
            if (plain.Contains(sky))
            {
                code = plain.Replace(sky, "vec2 drtSkyCoordinates(vec3 direction) {\n    direction = globeSky(direction);").Replace(air, "vec3 endpoint = globeSky(direction) * 8000.0;");
                if (!code.Contains("uniform float " + Curve.DipUniform + ";")) top += "uniform float " + Curve.DipUniform + ";\n";
                top += "vec3 globeSky(vec3 direction) { return normalize(normalize(direction) + vec3(0.0, " + Curve.DipUniform + ", 0.0)); }\n";
            }
        }
        return top == "" ? code : Curve.AtTheTop(code, "\n" + top);
    }

    /// <summary>SheyderMod's rays of light end where the game's land ends. On far land they fade away, or there is a ring.</summary>
    public static string Shafts(string code)
    {
        const string end = "if (dist >= vf_RenderRange || dist < 1e-4)", much = "* vf_Intensity * distGain;";
        return code.Contains(EdgeUniform) || !code.Contains(end) || !code.Contains(much) ? code
            : Curve.AtTheTop(code
                .Replace(end, "bool beyond = " + EdgeUniform + " > 0.0 && dist >= vf_RenderRange && effDepth < 0.999995;\n    if (dist >= vf_RenderRange && !beyond || dist < 1e-4)")
                .Replace(much, "* vf_Intensity * (beyond ? vf_DistantDensity * (1.0 - smoothstep(vf_RenderRange, max(vf_RenderRange * 1.2, 2400.0), dist)) : distGain);"),
                "\nuniform float " + EdgeUniform + ";\n");
    }

    /// <summary>Rain Curtains bends its rain the way the game bends clouds. Here clouds and land bend with the globe instead.</summary>
    public static string Rain(string code)
    {
        const string thick = "pos.y = camRelPos.y + horiz * tan(shown);", flat = "pos.y -= max(dist / 10.0 - 50.0, 0.0);", sea = "pos.y = max(pos.y, seaLevelY);";
        if (code.Contains(Curve.Uniform) || !code.Contains(thick) || !code.Contains(flat) || !code.Contains(sea)) return code;
        string on = "if (" + Curve.Uniform + " <= 0.0) ";
        return Curve.AtTheTop(code.Replace(thick, on + thick).Replace(flat, on + flat)
            .Replace(sea, on + sea + "\n    else { vec2 globeAway = pos.xz - camRelPos.xz; float globeFar = max(0.0, length(globeAway) - 8.0); pos.y -= " + Curve.Uniform + " * globeFar * globeFar; }"),
            "\nuniform float " + Curve.Uniform + ";\n");
    }

    internal static void Send(ShaderProgramBase program)
    {
        if (program.HasUniform(FloatingUniform)) program.Uniform(FloatingUniform, floating ? 1f : 0f);
        SeaMirror.Send(program);
        if (program.HasUniform(EdgeUniform)) program.Uniform(EdgeUniform, !Globe.Enabled || FarLand.Reach <= ClientSettings.ViewDistance ? 0 : program.PassName?.StartsWith("cloud") == true ? Math.Min(FarLand.Reach, FarLand.Wanted) : NoEnd);
    }
}
