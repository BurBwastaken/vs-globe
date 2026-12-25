using System;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// The shape of the land around the poles in worlds with polar islands: an island in the middle of each lid, and open sea
/// where the lids meet the band. All land is pulled down to the same flat sea floor there, so it always joins up, also in the
/// corners of the lids where land could not.
/// </summary>
public class PolarSea
{
    /// <summary>How deep the sea is where the lids and the band meet.</summary>
    public const int Depth = 14;

    readonly NormalizedSimplexNoise coast;

    public PolarSea(long seed) => coast = Coast(seed, Globe.Lid);

    public static NormalizedSimplexNoise Coast(long seed, int lid) => NormalizedSimplexNoise.FromDefaultOctaves(4, 3.0 / lid, 0.55, seed + 73);

    /// <summary>So many blocks from the edge it is all sea.</summary>
    internal static double OpenWater(double lid) => GameMath.Clamp(lid / 16, 16, 96);
    static double Shore(double lid) => GameMath.Clamp(lid / 5, 48, 384);
    /// <summary>From here on the band has its ordinary land.</summary>
    public static double Reach => OpenWater(Globe.Lid) + Shore(Globe.Lid);

    static double Smooth(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);

    /// <summary>Whether any of it reaches this chunk.</summary>
    public static bool Reaches(int chunkX, int chunkZ) => Globe.Islands && (Globe.LidAt(chunkZ * 32) != 0 || Globe.DistanceToLids(chunkX * 32 + 16, chunkZ * 32 + 16) < Reach + 32);

    /// <summary>
    /// How much further in or out the coast is here. Before the east end it slowly becomes what it is at the west end. Worlds from
    /// before that keep a step in the coast at the border.
    /// </summary>
    double Wild(double x, double z)
    {
        double here = coast.Noise(x, z);
        if (Globe.TerrainVersion >= 7 && Globe.LidAt(z) == 0 && x > Globe.East - RoundLayer.Blend)
            here = GameMath.Lerp(here, coast.Noise(x - Globe.Period, z), Smooth((x - Globe.East + RoundLayer.Blend) / RoundLayer.Blend));
        return here - 0.5;
    }

    /// <summary>1 is open sea, 0 is land.</summary>
    public double At(double x, double z)
    {
        double wild = Wild(x, z), edge = Globe.DistanceToLids(x, z);
        if (Globe.LidAt(z) == 0) return OnBand(Globe.Lid, edge, wild);
        var (dx, dz) = Globe.PoleOffset(x, z);
        return OnLid(Globe.Lid, edge, Math.Sqrt(dx * dx + dz * dz), wild);
    }

    /// <summary>
    /// The same for a planet from a picture. That has its own coasts, so only a narrow sea is left where the lids and the band meet.
    /// </summary>
    public double Narrow(double x, double z)
    {
        double wild = Wild(x, z), narrow = Narrow(Globe.Lid, Globe.DistanceToLids(x, z), wild);
        if (!Globe.RoundPoles || Globe.LidAt(z) == 0) return narrow;
        var (dx, dz) = Globe.PoleOffset(x, z);
        return Math.Max(narrow, Globe.RoundSea(Math.Sqrt(dx * dx + dz * dz) * 2 / Globe.Lid, wild));
    }

    public static double Narrow(int lid, double edge, double wild)
    {
        double open = OpenWater(lid);
        return 1 - Smooth((edge - open) / open + wild * Smooth(edge / open - 1));
    }

    public static double OnBand(int lid, double edge, double wild) => 1 - Smooth((edge - OpenWater(lid)) / Shore(lid) + wild * Smooth(edge / OpenWater(lid) - 1));

    public static double OnLid(int lid, double edge, double fromPole, double wild) =>
        Math.Max(Smooth((fromPole * 2 / lid + wild * 0.45 - 0.45) / 0.22), 1 - Smooth((edge - OpenWater(lid)) / OpenWater(lid)));
}
