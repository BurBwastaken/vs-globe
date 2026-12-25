using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// The thick clouds: bends them with the globe and lets them go on for as far as far land is drawn. Works on the clouds of
/// the game and on those of the mod Valk's Fuzzy Clouds, which brings its own version of the same shader.
/// </summary>
public static class Clouds
{
    /// <summary>The depth value from where on far land is squeezed together, see farland.vsh. 0 leaves everything as it was.</summary>
    internal const string DepthUniform = "globeSqueezeDepth";
    /// <summary>The same as in farland.vsh: far land is squeezed from this many blocks away.</summary>
    const float Squeeze = 2000;
    /// <summary>The game never has more than 200 cloud squares in a row, 50 blocks each. More would cost too much time.</summary>
    const int MostSquares = 260, SquareSize = 50;
    /// <summary>The game lets clouds fade out from this part of their map on.</summary>
    const float FadeStart = 0.9f;

    const string Functions = "\nuniform float " + Curve.Uniform + ";\nuniform float " + DepthUniform + ";\n"
        + "// Where a line of sight is between two heights, on a globe. The land falls away, so seen from there the line goes up like a bowl\n"
        + "vec2 intersectBent(float o, float d, vec2 m, float bend) {\n"
        + "\tfloat bottom = min(m.x, m.y), top = max(m.x, m.y);\n"
        + "\tfloat inside = d * d + 4.0 * bend * (top - o);\n"
        + "\tif (inside < 0.0 || o > top && d >= 0.0) return vec2(-1.0);\n"
        + "\tfloat end = (sqrt(inside) - d) / (2.0 * bend), start = 0.0;\n"
        + "\tif (o > top) start = (-d - sqrt(inside)) / (2.0 * bend);\n"
        + "\tif (o < bottom) start = (sqrt(d * d + 4.0 * bend * (bottom - o)) - d) / (2.0 * bend);\n"
        + "\treturn vec2(max(0.0, start), max(0.0, end - max(0.0, start)));\n"
        + "}\n"
        + "// The game's picture ends 3000 blocks away, so clouds stopped there too. This gives the real distance of far land, and no end for the sky\n"
        + "float farSight(float distance, float depth, mat4 inverse, vec2 spot) {\n"
        + "\tfloat z = depth * 2.0 - 1.0, start = " + DepthUniform + ";\n"
        + "\tif (start <= 0.0 || z <= start) return distance;\n"
        + "\tif (z > 0.999995) return 1e6;\n"
        + "\tfloat real = 2000.0 / max(0.0001, 1.0 - (z - start) / (0.99999 - start));\n"
        + "\treturn distance * real * (inverse * vec4(spot, z, 1.0)).w;\n"
        + "}\n";

    internal const string TurnUniform = "globeCloudTurn", MoveUniform = "globeCloudMove";
    const string TurnFunction = "uniform vec2 " + TurnUniform + ";\n"
        + "// The map of the clouds turns when you cross onto a pole, and patterns have to turn along\n"
        + "vec2 turnedCloud(vec2 p) {\n\treturn vec2(p.x * globeCloudTurn.x - p.y * globeCloudTurn.y, p.x * globeCloudTurn.y + p.y * globeCloudTurn.x);\n}\n";

    /// <summary>The shader that makes the map of the thick clouds has waves of its own.</summary>
    public static string TurnWaves(string code)
    {
        const string wave = "(v + mapOffsetCentre) * vec2(0.5, 0.2)";
        return code.Contains(TurnUniform) || !code.Contains(wave) ? code
            : Curve.AtTheTop(code.Replace(wave, "(turnedCloud(v + mapOffsetCentre) + " + MoveUniform + ") * vec2(0.5, 0.2)"), "\n" + TurnFunction + "uniform vec2 " + MoveUniform + ";\n");
    }

    internal const string GoneUniform = "globeCloudsGone";

    /// <summary>
    /// From space the planet has clouds of its own. Those around you would then stick out behind it, so they fade away while it appears.
    /// All kinds of clouds throw away what can't be seen in their own way, and just before that is where they get thinner.
    /// </summary>
    public static string FadeInSpace(string code)
    {
        if (code.Contains(GoneUniform)) return code;
        const string left = "(1.0 - " + GoneUniform + ")";
        string faded = code;
        foreach (var (line, thinner) in new[] { ("if(k.a <= 0.0) discard;", "k *= " + left), ("if (finalColor.a < 0.002) discard;", "finalColor *= " + left), ("if (col.a < 0.005) discard;", "col.a *= " + left) })
        {
            int at = faded.IndexOf(line, StringComparison.Ordinal);
            if (at >= 0) faded = faded.Insert(at, thinner + ";\n\t");
        }
        if (faded == code) return code;
        // Looking for clouds takes long, so not when none of them would be seen
        faded = System.Text.RegularExpressions.Regex.Replace(faded, @"void\s+main\s*\(\s*(void)?\s*\)\s*\{", start => start.Value + "\n\tif (" + GoneUniform + " >= 1.0) discard;");
        return Curve.AtTheTop(faded, "\nuniform float " + GoneUniform + ";\n");
    }

    /// <summary>What the player wants: clouds as far as far land, and their shadows on it.</summary>
    internal static bool Far = true, Shadows = true;
    static object map;

    internal static void ApplyClient(Harmony harmony)
    {
        harmony.Patch(Patches.Need(AccessTools.TypeByName("FluffyClouds.CloudRendererMap"), "InitCloudTiles"),
            prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Clouds), nameof(AsFarAsLand))),
            transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Clouds), nameof(MoreSquares))));
    }

    /// <summary>How many squares of clouds there are in a row.</summary>
    public static int Squares(int asked, int farLand)
    {
        int normal = GameMath.Clamp(asked / SquareSize, 20, 200);
        // An even number has its middle between two squares, so that all of it can turn around that
        return farLand <= 0 ? normal : Math.Max(normal, Math.Min(MostSquares, (int)(farLand * 2 / FadeStart / SquareSize))) & ~1;
    }

    static void AsFarAsLand(object __instance, ref int viewDistance)
    {
        map = __instance;
        viewDistance = Squares(viewDistance, Globe.Enabled && Far ? FarLand.Wanted : 0) * SquareSize;
    }

    static System.Collections.Generic.IEnumerable<CodeInstruction> MoreSquares(System.Collections.Generic.IEnumerable<CodeInstruction> code)
    {
        foreach (var line in code)
        {
            if (line.LoadsConstant(200)) yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Ldc_I4, MostSquares).MoveLabelsFrom(line);
            else yield return line;
        }
    }

    // ---- Shadows on far land, and clouds in far water ----

    static readonly AccessTools.FieldRef<FluffyClouds.CloudRendererMap, bool> InUse = AccessTools.FieldRefAccess<FluffyClouds.CloudRendererMap, bool>("renderCloudMap");
    static long lookedAt = -10000;
    static float covered;

    /// <summary>The game's own map of the thick clouds, for the shader of far land. False when there is none.</summary>
    internal static bool ForFarLand(out int texture, out int colours, out Vec3f middle, out int squares, out float cover)
    {
        (texture, colours, middle, squares, cover) = (0, 0, null, 0, 0);
        if (map is not FluffyClouds.CloudRendererMap clouds || !InUse(clouds) || clouds.TextureMap == 0) return false;
        if (Environment.TickCount64 - lookedAt > 1000)
        {
            lookedAt = Environment.TickCount64;
            covered = Covered(clouds.Tiles);
        }
        (texture, colours, middle, squares, cover) = (clouds.TextureMap, clouds.TextureCol, clouds.offset, clouds.CloudTileLength, covered);
        return true;
    }

    /// <summary>Which part of the sky has clouds, from 0 to 1.</summary>
    static float Covered(FluffyClouds.CloudTile[] tiles)
    {
        int seen = 0, clouds = 0;
        for (int i = 0; i < tiles.Length; i += 7)
        {
            if (tiles[i] is not { } tile) continue;
            seen++;
            if (tile.SelfThickness > 1600 && tile.CloudOpaqueness > 1600) clouds++;
        }
        return seen == 0 ? 0 : (float)clouds / seen;
    }

    /// <summary>The distance of far land has changed.</summary>
    internal static void Resize()
    {
        if (map != null) AccessTools.Field(map.GetType(), "requireTileRebuild").SetValue(map, true);
    }

    internal static void SendDepth(ShaderProgramBase program)
    {
        if (program.HasUniform(TurnUniform)) program.Uniform(TurnUniform, Globe.Enabled ? CloudLayer.ShaderTurn : new Vec2f(1, 0));
        if (program.HasUniform(MoveUniform)) program.Uniform(MoveUniform, Globe.Enabled ? CloudLayer.ShaderMove : new Vec2f());
        if (program.HasUniform(GoneUniform)) program.Uniform(GoneUniform, Space.CloudsGone);
        if (!program.HasUniform(DepthUniform)) return;
        var projection = Curve.Projection;
        program.Uniform(DepthUniform, Globe.Enabled && projection != null ? (float)((projection[14] - projection[10] * Squeeze) / Squeeze) : 0f);
    }

    /// <summary>
    /// The thick clouds are not made of points that can be moved: every pixel looks along a line for clouds. So that line gets the bend.
    /// </summary>
    public static string AddGlobe(string code, ILogger logger = null)
    {
        if (code.Contains(Curve.Uniform)) return code;
        string plain = code.Replace("\r", ""), missing = null;
        string bent = plain;
        void Change(string from, string to)
        {
            if (!bent.Contains(from)) missing ??= from.Trim();
            bent = bent.Replace(from, to);
        }
        if (plain.Contains("swg_mainCurve")) ChangeFuzzy(Change);
        else if (plain.Contains("drtCloudInterval(")) ChangeAgx(Change);
        else ChangeNormal(Change);
        if (missing == null) return Curve.AtTheTop(bent, bent.Contains("turnedCloud(") ? Functions + TurnFunction : Functions);
        logger?.Warning("[vsglobe] Another mod changes the clouds in a way this mod doesn't know, so they won't bend with the globe. Not found: {0}", missing);
        return code;
    }

    static void ChangeNormal(Action<string, string> change)
    {
        change("vec4 traverse(vec3 o, vec3 d, float far, float T){", "vec4 traverse(vec3 o, vec3 d, float far, float T, float bend){");
        change("i < 200;", "i < " + MostSquares * 3 / 2 + ";");
        change("float v = volume(", "float w = min(far, min(tmax.x, tmax.y)) - t;\n            float v = volume(");
        change("o.y + d.y * t,", "o.y + d.y * t + bend * t * t,");
        change("                d.y,\n", "                d.y + bend * (2.0 * t + w),\n");
        change("distance(origin, world)", "farSight(distance(origin, world), texelFetch(depthTex, ivec2(gl_FragCoord), 0).r, iMvpMatrix, ndc)");
        change("distance(origin, liquid)", "farSight(distance(origin, liquid), texelFetch(liquidDepth, ivec2(gl_FragCoord / 4.0), 0).r, iMvpMatrix, ndc)");
        // The game has a small bend of its own
        change("direction = curve(direction, 0.07);", "if (" + Curve.Uniform + " <= 0.0) direction = curve(direction, 0.07);");
        change("vec2 plane = intersect(", Bend + "vec2 plane = bend > 1e-8 ? intersectBent(origin.y, direction.y, vec2(-12.5 - 500 * 0.1, 12.5 + 500.0), bend) : intersect(");
        change("origin += direction * near;", "origin += direction * near;\n    origin.y += bend * near * near;\n    direction.y += 2.0 * bend * near;");
        change("far /= cloudTileSize;", "far /= cloudTileSize;\n    if (far <= 0.0) discard;");
        change("plane.x / cloudTileSize)", "plane.x / cloudTileSize, bend * cloudTileSize)");
    }

    /// <summary>The game's clouds as DRT AgX draws them.</summary>
    static void ChangeAgx(Action<string, string> change)
    {
        change("float far, float T, vec3 rayOrigin){", "float far, float T, vec3 rayOrigin, float bend){");
        change("i < 200;", "i < " + MostSquares * 3 / 2 + ";");
        change("drtCloudInterval(o.y + d.y * t, d.y, map.ba,", "drtCloudInterval(o.y + d.y * t + bend * t * t, d.y + bend * (t + min(far, min(tmax.x, tmax.y))), map.ba,");
        // The line starts further away than where you are, and there it already goes up a bit
        change("rayOrigin + d * sampleDistance;", "rayOrigin + (d - vec3(0.0, 2.0 * bend * T, 0.0)) * sampleDistance;");
        change("distance(origin, world)", "farSight(distance(origin, world), texelFetch(depthTex, ivec2(gl_FragCoord), 0).r, iMvpMatrix, ndc)");
        change("distance(origin, liquid)", "farSight(distance(origin, liquid), liquidZ, iMvpMatrix, ndc)");
        change("direction = curve(direction, 0.07);", "if (" + Curve.Uniform + " <= 0.0) direction = curve(direction, 0.07);");
        change("vec2 plane = intersect(", Bend + "vec2 plane = bend > 1e-8 ? intersectBent(origin.y, direction.y, vec2(-12.5 - 500 * 0.1, 12.5 + 500.0), bend) : intersect(");
        change("origin += direction * near;", "origin += direction * near;\n    origin.y += bend * near * near;\n    direction.y += 2.0 * bend * near;");
        change("far /= cloudTileSize;", "far /= cloudTileSize;\n    if (far <= 0.0) discard;");
        change("plane.x / cloudTileSize, rayOrigin)", "plane.x / cloudTileSize, rayOrigin, bend * cloudTileSize)");
    }

    /// <summary>Valk's Fuzzy Clouds.</summary>
    static void ChangeFuzzy(Action<string, string> change)
    {
        change("float maxDistance, float distanceOffset)", "float maxDistance, float distanceOffset, float bend)");
        // Longer lines need more steps, or clouds far away get rough. 60 squares is where the game's picture ended
        change("int(swg_traverseStepsMax));", "int(swg_traverseStepsMax * clamp(maxDistance / 60.0, 1.0, 2.0)));");
        change("vec3 position = origin + direction * distance;", "vec3 position = origin + direction * distance;\n        position.y += bend * distance * distance;");
        change("distance(origin, unprojectDepth(texture(depthTex, uv).r))", "farSight(distance(origin, unprojectDepth(texture(depthTex, uv).r)), texture(depthTex, uv).r, iMvpMatrix, ndc)");
        change("distance(origin, unprojectDepth(texelFetch(liquidDepth, ivec2(gl_FragCoord.xy / 4.0), 0).r))",
            "farSight(distance(origin, unprojectDepth(texelFetch(liquidDepth, ivec2(gl_FragCoord.xy / 4.0), 0).r)), texelFetch(liquidDepth, ivec2(gl_FragCoord.xy / 4.0), 0).r, iMvpMatrix, ndc)");
        change("direction = curve(direction, swg_mainCurve);", "if (" + Curve.Uniform + " <= 0.0) direction = curve(direction, swg_mainCurve);");
        change("vec2 planeDistances = intersect(", Bend + "vec2 planeDistances = bend > 1e-8 ? intersectBent(origin.y, direction.y, vec2(swg_mainPlaneLow, swg_mainPlaneHigh), bend) : intersect(");
        change("origin += direction * entryDistance;", "origin += direction * entryDistance;\n    origin.y += bend * entryDistance * entryDistance;\n    direction.y += 2.0 * bend * entryDistance;");
        change("outGlow = OITaccumulation0", "if (marchingDistance <= 0.0) discard;\n\n    outGlow = OITaccumulation0");
        change("vec3 noisePos = worldPos / swg_noisPosDiv;", "worldPos.xz = turnedCloud(worldPos.xz);\n    vec3 noisePos = worldPos / swg_noisPosDiv;");
        change("texel * vec2( 1.0,  1.0)", "texel * turnedCloud(vec2(1.0, 1.0))");
        change("texel * vec2(-1.0, -1.0)", "texel * turnedCloud(vec2(-1.0, -1.0))");
        change("entryDistance / cloudTileSize);", "entryDistance / cloudTileSize, bend * cloudTileSize);");
    }

    const string Bend = "float bend = " + Curve.Uniform + " * dot(direction.xz, direction.xz);\n    ";
}
