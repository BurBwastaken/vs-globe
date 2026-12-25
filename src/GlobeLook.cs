using System;
using System.Globalization;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace VSGlobe;

/// <summary>What a new globe will look like. Mostly the game's own settings, but the size of the seas goes with the size of the globe.</summary>
/// <param name="Water">Part of the globe that is sea, 0 to 1.</param>
/// <param name="Seas">Which of <see cref="SeasAround"/>.</param>
/// <param name="SeaLevel">In blocks, compared to the game's usual one.</param>
/// <param name="Warmth">1 is the game's usual temperature.</param>
/// <param name="Rain">1 is the game's usual rainfall.</param>
/// <param name="Hills">Part of the land that is lifted up, 0 to 1.</param>
/// <param name="Picture">Which <see cref="PlanetPicture"/> the land comes from. Null for the game's own land.</param>
/// <param name="RealHeights">Whether to download <see cref="VSGlobe.RealHeights"/>.</param>
public readonly record struct GlobeLook(double Water, int Seas, int SeaLevel, double Warmth, double Rain, double Hills, string Picture = null, bool RealHeights = true)
{
    public const string SeaLevelKey = "vsglobeSeaLevel";
    public const int LowestSea = 0, HighestSea = 20;
    /// <summary>How many patches of sea or land fit around the equator.</summary>
    public static readonly int[] SeasAround = { 32, 20, 14, 10, 7, 5 };
    public static readonly string[] SeaNames = { "tiny", "small", "medium", "large", "very large", "huge" };

    /// <summary>How high mountains are on a planet from a picture, from 0 to 1. For those that is what Hills means.</summary>
    public const double PlanetMountains = 0.7;

    public static readonly GlobeLook Usual = new(0.3, 3, 0, 1, 1, 0.3);

    /// <summary>What was chosen in the game's own screen for new worlds.</summary>
    public static GlobeLook From(ITreeAttribute config)
    {
        double Number(string key, float usual) => config.GetString(key, usual.ToString(CultureInfo.InvariantCulture)).ToFloat(usual);
        return new GlobeLook(1 - GameMath.Clamp(Number("landcover", 1), 0, 1), Usual.Seas, 0,
            GameMath.Clamp(Number("globalTemperature", 1), 0.2, 2), GameMath.Clamp(Number("globalPrecipitation", 1), 0, 2),
            GameMath.Clamp(Number("upheavelCommonness", 0.3f), 0, 1));
    }

    /// <summary>The game's scale of 1 is a patch of 1024 blocks.</summary>
    public static double OceanScale(int around, int seas) => Math.Round(Math.Max(around / (double)SeasAround[seas], 96) / 1024, 4);

    public void Save(ITreeAttribute config, int around, int seed)
    {
        void Set(string key, double value) => config.SetString(key, value.ToString("0.####", CultureInfo.InvariantCulture));
        // The picture says where the land is and how high, so the game shouldn't
        if (Picture != null)
        {
            Set("landcover", 1);
            Set("upheavelCommonness", 0);
        }
        else
        {
            Set("landcover", new SeaPlan(seed, around, Seas).LandCoverFor(Water));
            Set("upheavelCommonness", Hills);
            if (Water > 0) Set("oceanscale", OceanScale(around, Seas));
        }
        Set("globalTemperature", Warmth);
        Set("globalPrecipitation", Rain);
        config.SetInt(SeaLevelKey, SeaLevel);
    }

    /// <summary>The usual temperature in °C at sea level, from 0 at the equator to 1 at a pole. The same sum as in <see cref="LatitudeLayer"/>.</summary>
    public static double Temperature(double latitude, double warmth, double noise = 0.5, bool old = false) => GameMath.Clamp(Scaled(latitude, noise, old) * warmth, 0, 255) / 4.25 - 20;

    /// <summary>The same on the game's scale from 0 to 255, for the usual warmth.</summary>
    public static double Scaled(double latitude, double noise, bool old)
    {
        latitude = Math.Abs(latitude);
        if (old) return 255 * (1 - latitude) - 25 + 30 * noise;
        double at = Math.Min(latitude, 1) * (Belts.Length - 1);
        int i = Math.Min((int)at, Belts.Length - 2);
        return (GameMath.Lerp(Belts[i], Belts[i + 1], at - i) + 20) * 4.25 + 34 * (noise - 0.5);
    }

    /// <summary>The usual temperature in °C at sea level for every 10 degrees from the equator to a pole. As on Earth it hardly changes in the tropics, and quickly further away.</summary>
    static readonly double[] Belts = { 31, 30, 26.5, 20.5, 12.5, 4, -5, -12.5, -18, -21 };

    /// <summary>How far from the equator it is usually that warm, from 0 to 1.</summary>
    public static double LatitudeOf(double temperature, double warmth)
    {
        double low = 0, high = 1;
        for (int i = 0; i < 30; i++)
        {
            double middle = (low + high) / 2;
            if (Temperature(middle, warmth) > temperature) low = middle;
            else high = middle;
        }
        return low;
    }
}

/// <summary>What the player chose for a new world.</summary>
public record GlobeChoice(GlobeAnswer Answer, GlobeSize Size, bool TimeZones, GlobeLook Look, int Seed)
{
    /// <summary>The map shows the whole planet from the start.</summary>
    public bool Discovered { get; init; }
    /// <summary>What the globe looked like on the screen.</summary>
    public LandPicture Land { get; init; }
}
