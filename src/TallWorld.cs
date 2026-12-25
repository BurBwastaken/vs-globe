using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// A world that is much higher than the game expects, for real mountains at their real size. The game cools the air 16 degrees for
/// every 100 blocks, makes it a lot wetter up there, and counts where plants grow in parts of the world's height. All of that is
/// made for its own mountains, so here it follows real metres instead.
/// </summary>
public static class TallWorld
{
    /// <summary>In the settings of a world, so that players who join know it too: <see cref="Higher"/>.</summary>
    public const string ConfigKey = "vsglobeTall";
    /// <summary>Up to this height worlds are left as the game has them.</summary>
    public const int Usual = 512;
    /// <summary>How much less it cools for each block than the game has it, which takes off 1 / 1.5 / 4.25 degrees.</summary>
    public const double Lapse = EarthClimate.Lapse * 1.5 * 4.25;
    /// <summary>For what grows where, and how deep the soil is: how much of its height above the sea high land counts for.</summary>
    const double Growing = 0.35;
    /// <summary>The part of the way up where the game has its sea.</summary>
    const double UsualSea = 0.4313725490196078;
    const string Uniform = "vsglobeWarmth", CoolingUniform = "vsglobeCooling";

    static volatile bool on;
    static volatile int higher;
    public static bool On => on;
    /// <summary>In blocks: how much higher than usual the world is, and so its clouds.</summary>
    public static int Higher => higher;

    public static void Set(int blocks)
    {
        higher = Math.Max(0, blocks);
        on = higher > 0;
    }

    /// <summary>Whether this mod makes the ground by itself, without asking the game for its shapes first.</summary>
    public static bool MakesLand => on && makesLand;
    static volatile bool makesLand;

    /// <summary>What the game takes off for the height, compared to what it is used to.</summary>
    public static double Cooling => on ? Lapse : 1;

    public static void UseOwnLand(bool own) => makesLand = own;

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(TallWorld), name));
        foreach (string name in new[] { "GetScaledAdjustedTemperature", "GetScaledAdjustedTemperatureFloat", "GetScaledAdjustedTemperatureFloatClient", "GetAdjustedTemperature" })
        {
            harmony.Patch(Patches.Need(typeof(Climate), name), prefix: Mine(nameof(LessCold)));
        }
        harmony.Patch(Patches.Need(typeof(Climate), "GetRainFall"), prefix: Mine(nameof(LessWet)));
        harmony.Patch(Patches.Need(typeof(TerraGenConfig), "SoilThickness"), prefix: Mine(nameof(MoreSoil)));
        harmony.Patch(Patches.Need(typeof(BlockLayer), "CalcYDistance"), prefix: Mine(nameof(LayerHeight)));
        harmony.Patch(Patches.Need(typeof(WgenTreeSupplier), "GetRandomGenForClimate"), prefix: Mine(nameof(TreeHeight)));
        harmony.Patch(Patches.Need(typeof(GenTerra), "OnChunkColumnGen"), prefix: Mine(nameof(NotNeeded)));
        // It looks for loose blocks in the air, which our own ground doesn't have, and it can't deal with mountains this high
        harmony.Patch(Patches.Need(typeof(GenTerraPostProcess), "OnChunkColumnGen"), prefix: Mine(nameof(NotNeeded)));
    }

    static void LessCold(ref int distToSealevel)
    {
        if (on && distToSealevel > 0) distToSealevel = (int)(distToSealevel * Lapse + 0.5);
    }

    static void LessWet(ref int y)
    {
        if (on && y > Climate.Sealevel) y = Climate.Sealevel + (int)((y - Climate.Sealevel) * Lapse);
    }

    static void MoreSoil(ref int distToSealevel)
    {
        if (on && distToSealevel > 0) distToSealevel = (int)(distToSealevel * Growing);
    }

    /// <summary>Where a block would be in a world of the usual shape, as a height in the same world.</summary>
    static void LayerHeight(ref int posY, int mapheight)
    {
        if (!on) return;
        double sea = TerraGenConfig.seaLevel, usual = mapheight * UsualSea;
        posY = (int)(posY <= sea ? posY / sea * usual : Math.Min(mapheight, usual + (posY - sea) * Growing * mapheight / (sea / UsualSea)));
    }

    /// <summary>The same for trees and bushes. They are asked about with one height, so what the air loses with it goes onto the climate.</summary>
    static void TreeHeight(ref int climate, ref int y, ref float ___worldheight)
    {
        if (!on) return;
        int sea = TerraGenConfig.seaLevel, above = y - sea;
        ___worldheight = (float)(sea / UsualSea);
        if (above <= 0) return;
        int warm = climate >> 16 & 255;
        climate = climate & 0xFFFF | Math.Max(0, warm - (int)(above * Lapse * (1 - Growing) / 1.5)) << 16;
        y = sea + (int)(above * Growing);
    }

    static bool NotNeeded(IChunkColumnGenerateRequest request) => !MakesLand;

    // ---- In the shaders ----

    /// <summary>Grass and leaves find out in which season they are from how warm it would be at the sea, with the game's own sum.</summary>
    public static string LessColdIn(string code)
    {
        const string sum = "seaLevelDist * 1.5";
        return code.Contains(Uniform) || !code.Contains(sum) ? code : Curve.AtTheTop(code.Replace(sum, "seaLevelDist * (1.5 - " + Uniform + ")"), "\nuniform float " + Uniform + ";\n");
    }

    public static void Send(Vintagestory.Client.NoObf.ShaderProgramBase program)
    {
        if (program.HasUniform(Uniform)) program.Uniform(Uniform, on ? (float)(1.5 * (1 - Lapse)) : 0f);
        if (program.HasUniform(CoolingUniform)) program.Uniform(CoolingUniform, (float)Cooling);
    }

    // ---- Small hills ----

    static readonly SimplexNoiseOctave[] hills = { new(701), new(702), new(703), new(704) };

    /// <summary>
    /// Small hills in place of those of the game, from about -1 to 1. They follow from the place on the ball, so they go on over the
    /// border by themselves.
    /// </summary>
    public static double Hills(double around, double latitude)
    {
        double radius = Globe.Period / (2 * Math.PI), turn = around * 2 * Math.PI, up = latitude * Math.PI / 2, wide = Math.Cos(up) * radius;
        double x = Math.Cos(turn) * wide, y = Math.Sin(up) * radius, z = Math.Sin(turn) * wide, wave = 260, high = 0.55, sum = 0;
        foreach (var noise in hills)
        {
            sum += noise.Evaluate(x / wave, y / wave, z / wave) * high;
            wave /= 2.2;
            high *= 0.5;
        }
        return sum;
    }
}
