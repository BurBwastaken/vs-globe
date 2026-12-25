using System;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// How warm and how wet it is on the real Earth. How far north a place is doesn't tell enough: Wales has 10 degrees in an average
/// year, and the coast of Labrador, as far north, has less than zero. The numbers are rounded, one for every 20 degrees of longitude
/// (from 180 west) and every 10 degrees of latitude (from the North Pole).
/// </summary>
public static class EarthClimate
{
    const int Columns = 18, Rows = 19;

    /// <summary>The average of a year in °C, as it would be at sea level.</summary>
    static readonly double[] Warmth =
    {
        -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18, -18,
        -16, -17, -18, -18, -18, -18, -16, -14, -9, -4, -4, -9, -12, -14, -15, -16, -16, -16,
        -11, -11, -11, -11, -13, -14, -9, -5, -3, 3, 2, -2, -7, -10, -12, -14, -14, -12,
        -2, 0, 3, 1, -4, -5, 0, 3, 7, 8, 5, 3, 1, -1, -3, -6, -4, -1,
        5, 6, 8, 9, 4, 1, 4, 10, 12, 11, 9, 7, 4, 4, 3, 2, 2, 3,
        12, 13, 14, 16, 17, 13, 15, 18, 17, 17, 17, 17, 16, 16, 14, 12, 12, 11,
        22, 22, 20, 20, 21, 21, 22, 21, 20, 22, 21, 24, 25, 27, 23, 17, 20, 22,
        26, 25, 23, 22, 26, 26, 26, 24, 22, 28, 28, 28, 27, 27, 25, 25, 27, 27,
        28, 28, 27, 27, 28, 28, 27, 26, 26, 28, 29, 29, 28, 28, 28, 28, 28, 28,
        28, 28, 27, 25, 24, 26, 27, 27, 26, 26, 27, 28, 28, 28, 27, 28, 28, 29,
        29, 28, 28, 26, 24, 23, 27, 26, 25, 24, 26, 27, 27, 28, 28, 28, 28, 28,
        26, 26, 26, 25, 23, 20, 25, 24, 22, 20, 24, 26, 25, 25, 25, 26, 27, 26,
        21, 22, 22, 21, 19, 17, 19, 21, 20, 18, 19, 22, 21, 21, 20, 20, 21, 20,
        14, 14, 13, 14, 13, 13, 15, 14, 13, 13, 14, 15, 14, 14, 14, 14, 14, 14,
        8, 8, 7, 7, 7, 8, 8, 7, 5, 4, 4, 4, 3, 5, 7, 8, 8, 9,
        1, 1, 1, 2, 3, 3, -1, -4, -4, -4, -4, -3, -3, -2, -1, -1, 0, 1,
        -11, -11, -9, -9, -9, -8, -12, -15, -14, -14, -15, -15, -15, -15, -15, -16, -15, -14,
        -19, -19, -19, -19, -19, -19, -20, -20, -20, -20, -20, -20, -20, -20, -20, -20, -20, -20,
        -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22, -22,
    };

    /// <summary>On the game's scale, where 0.1 is a desert, 0.5 has woods and 0.85 is a rain forest.</summary>
    static readonly double[] Wetness =
    {
        .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3,
        .3, .3, .3, .3, .3, .3, .3, .3, .4, .4, .4, .35, .35, .3, .3, .3, .3, .3,
        .35, .35, .35, .35, .3, .35, .4, .35, .5, .6, .55, .5, .45, .45, .42, .4, .35, .35,
        .5, .55, .7, .45, .45, .5, .6, .6, .7, .7, .55, .55, .52, .52, .48, .45, .42, .45,
        .6, .65, .7, .62, .42, .58, .65, .68, .68, .58, .55, .48, .4, .4, .42, .45, .55, .6,
        .65, .6, .5, .32, .46, .62, .65, .55, .5, .42, .5, .42, .18, .12, .2, .52, .68, .65,
        .5, .5, .35, .25, .42, .65, .6, .4, .25, .08, .08, .12, .12, .5, .68, .7, .65, .55,
        .45, .5, .35, .25, .5, .62, .55, .3, .12, .04, .04, .12, .15, .6, .75, .7, .6, .5,
        .75, .75, .75, .75, .75, .78, .75, .65, .65, .62, .52, .42, .5, .65, .75, .78, .8, .78,
        .6, .5, .4, .4, .5, .78, .88, .7, .6, .65, .85, .4, .6, .8, .9, .9, .88, .85,
        .75, .6, .5, .4, .3, .35, .85, .5, .3, .3, .68, .6, .65, .7, .72, .62, .7, .8,
        .7, .65, .6, .4, .2, .1, .58, .5, .3, .12, .25, .6, .6, .55, .4, .25, .25, .6,
        .6, .55, .5, .4, .3, .3, .5, .6, .45, .3, .25, .55, .5, .45, .4, .3, .15, .6,
        .65, .6, .6, .6, .6, .7, .35, .6, .6, .6, .6, .6, .6, .6, .6, .6, .58, .65,
        .6, .6, .6, .6, .6, .75, .42, .55, .6, .6, .6, .6, .6, .6, .6, .6, .6, .65,
        .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5, .5,
        .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3, .3,
        .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2,
        .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2, .2,
    };

    /// <summary>Around goes from 0 at 180 west to 1, latitude from 1 at the North Pole to -1.</summary>
    static double In(double[] table, double around, double latitude)
    {
        double x = around * Columns, y = GameMath.Clamp((1 - latitude) / 2 * (Rows - 1), 0, Rows - 1);
        int column = (int)Math.Floor(x), row = Math.Min((int)y, Rows - 2), left = GameMath.Mod(column, Columns), right = GameMath.Mod(column + 1, Columns);
        double fx = x - column, fy = y - row;
        double Row(int at) => GameMath.Lerp(table[at * Columns + left], table[at * Columns + right], fx);
        return GameMath.Lerp(Row(row), Row(row + 1), fy);
    }

    /// <summary>In °C for each metre up. Less than in free air, because high plains warm up in the sun.</summary>
    public const double Lapse = 0.0055;

    /// <summary>In °C, with chance from 0 to 1 for warmer and colder areas.</summary>
    public static double Temperature(double around, double latitude, double chance) => In(Warmth, around, latitude) + 4 * (chance - 0.5);

    public static double Rain(double around, double latitude, double chance)
    {
        double usual = In(Wetness, around, latitude);
        return GameMath.Clamp(usual + (chance - 0.5) * Math.Min(0.3, usual), 0, 1);
    }
}
