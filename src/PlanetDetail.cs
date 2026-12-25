using System;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// On a big globe one dot of the picture can be many kilometres wide. In between that would only be smooth slopes and round coasts,
/// so this adds bays, islands and hills of all smaller sizes. It follows from the place on the ball itself, so it goes on over the
/// border and the poles, and is the same in every world of that size.
/// </summary>
public sealed class PlanetDetail
{
    /// <summary>In blocks: smaller than this is left to the game's own land, and hills are never wider than this.</summary>
    const double Smallest = 48, WidestHill = 1400;

    readonly double radius, dot, roughness;
    readonly SimplexNoiseOctave[] east, north, hills;

    PlanetDetail(int around, double dot)
    {
        radius = around / (2 * Math.PI);
        this.dot = dot;
        roughness = GameMath.Clamp((dot - 16) / 240, 0, 1);
        int coasts = Math.Max(1, (int)Math.Ceiling(Math.Log2(2 * dot / Smallest)));
        (east, north, hills) = (Octaves(coasts, 100), Octaves(coasts, 200), Octaves(5, 300));
    }

    static SimplexNoiseOctave[] Octaves(int count, int seed)
    {
        var result = new SimplexNoiseOctave[count];
        for (int i = 0; i < count; i++) result[i] = new SimplexNoiseOctave(seed + i);
        return result;
    }

    /// <summary>Null when the picture is fine enough by itself.</summary>
    public static PlanetDetail For(int around, int dots) => around / (double)dots <= 16.5 ? null : new PlanetDetail(around, around / (double)dots);

    (double X, double Y, double Z) OnBall(double around, double latitude)
    {
        double turn = around * 2 * Math.PI, up = latitude * Math.PI / 2, wide = Math.Cos(up) * radius;
        return (Math.Cos(turn) * wide, Math.Sin(up) * radius, Math.Sin(turn) * wide);
    }

    /// <summary>Moves to a place close by, where the picture is looked at instead. That gives coasts their bays.</summary>
    public void Shift(ref double around, ref double latitude)
    {
        var (x, y, z) = OnBall(around, latitude);
        double wave = 2 * dot, far = 0.5 * dot, toEast = 0, toNorth = 0;
        for (int i = 0; i < east.Length; i++)
        {
            toEast += east[i].Evaluate(x / wave, y / wave, z / wave) * far;
            toNorth += north[i].Evaluate(x / wave, y / wave, z / wave) * far;
            wave /= 2;
            far *= 0.6;
        }
        around += toEast / (2 * Math.PI * radius * Math.Max(0.2, Math.Cos(latitude * Math.PI / 2)));
        around -= Math.Floor(around);
        latitude = GameMath.Clamp(latitude + toNorth / (radius * Math.PI / 2), -1, 1);
    }

    /// <summary>How much higher or lower than the picture says, as a part of the height. Ridges and valleys, about -0.7 to 0.7.</summary>
    public double Rough(double around, double latitude)
    {
        var (x, y, z) = OnBall(around, latitude);
        double wave = Math.Min(2 * dot, WidestHill), part = 0.62, sum = 0;
        for (int i = 0; i < hills.Length && wave > Smallest; i++)
        {
            sum += (0.62 - 2 * Math.Abs(hills[i].Evaluate(x / wave, y / wave, z / wave))) * part;
            wave /= 2;
            part *= 0.5;
        }
        return Math.Max(-0.75, sum * roughness);
    }
}
