using System;
using Vintagestory.API.MathTools;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// Knows where the oceans of a new world will be before it is made, by following the game's own rules for its ocean map.
/// The game only takes a chance for each patch, so on a small globe the oceans could cover twice as much
/// as wanted, or nothing. This tries out the chances for the world's own seed until the oceans have the right size.
/// </summary>
public class SeaPlan
{
    /// <summary>The game thinks of oceans in squares this big.</summary>
    static readonly int Square = TerraGenConfig.oceanMapScale;
    /// <summary>In squares: how far the game smooths its map, and how far the seam is faded.</summary>
    const int Smoothing = 2, Fade = RoundLayer.Blend / 32;

    /// <summary>How high the game's usual land lies above the sea, counted in real worlds: this part of it is lower.</summary>
    static readonly (double Height, double Part)[] Heights =
    {
        (-3, 0), (0, 0.016), (3, 0.2), (6, 0.34), (10, 0.56), (15, 0.73), (20, 0.79), (30, 0.88), (50, 0.96), (85, 1)
    };

    readonly int width, length, step, around;
    /// <summary>For every square: with how much land in the world it is still ocean. The last ones once more as they are west of the start.</summary>
    readonly short[] chance, chanceBefore;

    sealed class Dice(long seed) : NoiseBase(seed)
    {
        public int Throw(int x, int z)
        {
            InitPositionSeed(x, z);
            return NextInt(10000);
        }
    }

    public SeaPlan(int worldSeed, int around, int seas)
    {
        this.around = around;
        var size = new GlobeSize(around);
        step = Math.Max(1, around / Square / 1024);
        width = around / Square / step;
        length = width / 2;
        long seed = worldSeed + 1873;
        float scale = Square * (float)GlobeLook.OceanScale(around, seas);
        var wobbleX = NormalizedSimplexNoise.FromDefaultOctaves(3, 1f / scale, 0.9f, seed + 2);
        var wobbleZ = NormalizedSimplexNoise.FromDefaultOctaves(3, 1f / scale, 0.9f, seed + 1231296);
        var dice = new Dice(seed);
        short At(int x, int z)
        {
            int movedX = x + (int)(scale * wobbleX.Noise(x, z)), movedZ = z + (int)(scale * wobbleZ.Noise(x, z));
            return (short)dice.Throw((int)(movedX / scale), (int)(movedZ / scale));
        }
        chance = new short[width * length];
        chanceBefore = new short[width * length];
        for (int z = 0; z < length; z++)
        {
            for (int x = 0; x < width; x++)
            {
                int realX = size.Strip / Square + x * step, realZ = size.Strip / Square + z * step;
                chance[z * width + x] = At(realX, realZ);
                if ((width - x) * step <= Fade + 1) chanceBefore[z * width + x] = At(realX - around / Square, realZ);
            }
        }
    }

    /// <summary>Which part of the land is under water where the sea reaches so many blocks up.</summary>
    public static double Flooded(double height)
    {
        for (int i = 1; i < Heights.Length; i++)
        {
            if (height >= Heights[i].Height) continue;
            var (low, high) = (Heights[i - 1], Heights[i]);
            return low.Part + (high.Part - low.Part) * Math.Max(0, (height - low.Height) / (high.Height - low.Height));
        }
        return 1;
    }

    /// <summary>For every square how many blocks the ground is pulled down to make an ocean.</summary>
    public float[] Depths(double landCover)
    {
        const float deepest = 255 * 0.33333f;
        int reach = Smoothing / step, cover = (int)Math.Ceiling((float)landCover * 10000.0);
        var rows = new float[width * length];
        var result = new float[width * length];
        for (int z = 0; z < length; z++)
        {
            for (int x = 0; x < width; x++)
            {
                float sum = 0;
                for (int dx = -reach; dx <= reach; dx++)
                {
                    int at = z * width + GameMath.Mod(x + dx, width);
                    float ocean = chance[at] >= cover ? 1 : 0;
                    int faded = Fade - (width - GameMath.Mod(x + dx, width)) * step;
                    if (faded > 0) ocean += ((chanceBefore[at] >= cover ? 1 : 0) - ocean) * faded / Fade;
                    sum += ocean;
                }
                rows[z * width + x] = sum / (2 * reach + 1);
            }
        }
        for (int z = 0; z < length; z++)
        {
            for (int x = 0; x < width; x++)
            {
                float sum = 0;
                for (int dz = -reach; dz <= reach; dz++) sum += rows[GameMath.Clamp(z + dz, 0, length - 1) * width + x];
                result[z * width + x] = sum / (2 * reach + 1) * deepest;
            }
        }
        return result;
    }

    /// <summary>What the game has to be told so that about this part of the globe becomes ocean.</summary>
    public double LandCoverFor(double water)
    {
        if (water <= 0) return 1;
        double least = 0, most = 1, best = 1, error = double.MaxValue;
        for (int i = 0; i < 10; i++)
        {
            double cover = Math.Round((least + most) / 2, 4), sum = 0;
            foreach (float depth in Depths(cover)) sum += depth <= 0 ? 0 : Flooded(depth);
            double part = sum / chance.Length;
            if (Math.Abs(part - water) < error) (best, error) = (cover, Math.Abs(part - water));
            if (part > water) least = cover;
            else most = cover;
        }
        return best;
    }

    /// <summary>The depth somewhere on the band: along the equator from 0 to 1, and from its top to its bottom.</summary>
    public float DepthAt(float[] depths, double along, double down)
    {
        double x = along * width, z = GameMath.Clamp(down * length, 0, length - 1.001);
        int x0 = (int)Math.Floor(x), z0 = (int)z;
        float right = (float)(x - x0), below = (float)(z - z0);
        int west = GameMath.Mod(x0, width), east = GameMath.Mod(x0 + 1, width);
        return GameMath.BiLerp(depths[z0 * width + west], depths[z0 * width + east], depths[(z0 + 1) * width + west], depths[(z0 + 1) * width + east], right, below);
    }
}
