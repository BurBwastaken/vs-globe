using System;
using System.Linq;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// A size to choose from. Around is the way around the equator in blocks. From pole to pole is half of that, like on
/// a real globe. On all sides lies a strip with copies of the land across the border.
/// </summary>
public readonly record struct GlobeSize(int Around)
{
    /// <summary>In blocks per second on flat ground, worked out from the game's own movement code.</summary>
    public const double WalkSpeed = 3.5, SprintSpeed = 7;
    /// <summary>Real seconds in one day of the game.</summary>
    public const double DaySeconds = 48 * 60;

    public static readonly GlobeSize[] All = new[]
    {
        1024, 2048, 3072, 4096, 6144, 8192, 12288, 16384, 24576, 32768, 40960, 49152, 65536, 98304, 131072, 196608, 262144, 400384, 524288,
        // 1:50, 1:20, 1:10, 1:5, 1:2 and 1:1 of the real Earth, and the biggest that fits on the biggest map of the game
        801792, 1048576, 2003968, 4007936, 8015872, 20037632, 40075264, 67099648
    }.Select(around => new GlobeSize(around)).ToArray();

    public const int Usual = 8192;

    /// <summary>Wide enough to look across the border, but not wider than the poles have room for.</summary>
    public int Strip => GameMath.Clamp(Around / 4, 256, 1536);
    public int Width => Around + 2 * Strip;
    public int Length => Around / 2 + 2 * Strip;

    /// <summary>The size with exactly this map, or nothing.</summary>
    public static GlobeSize? Matching(int width, int length)
    {
        foreach (var size in All)
        {
            if (size.Width == width && size.Length == length) return size;
        }
        return null;
    }

    public static int IndexClosestTo(int around) =>
        Enumerable.Range(0, All.Length).MinBy(i => Math.Abs(Math.Log(All[i].Around / (double)around)));

    /// <summary>The real Earth, in blocks of one metre.</summary>
    public const double Earth = 40075017;

    /// <summary>For example "1:10".</summary>
    public string Scale
    {
        get
        {
            double times = Earth / Around;
            if (times < 0.95) return $"{1 / times:0.0} times the real Earth";
            // Two digits are enough
            double step = Math.Max(1, Math.Pow(10, Math.Floor(Math.Log10(times)) - 1));
            return $"1:{Math.Round(times / step) * step:N0} of the real Earth";
        }
    }

    public double SecondsAround(double speed) => Around / speed;

    /// <summary>For example "5 minutes" or "2 hours 36 minutes".</summary>
    public static string Time(double seconds)
    {
        static string Count(int number, string what) => number + " " + what + (number == 1 ? "" : "s");
        int minutes = (int)Math.Round(seconds / 60);
        if (minutes < 60) return Count(Math.Max(1, minutes), "minute");
        if (minutes < 600) minutes = (minutes + 2) / 5 * 5;
        int hours = minutes / 60, rest = minutes % 60;
        if (minutes >= 600) (hours, rest) = ((int)Math.Round(minutes / 60.0), 0);
        if (hours >= 72) return Count((int)Math.Round(hours / 24.0), "day");
        return Count(hours, "hour") + (rest == 0 ? "" : " " + Count(rest, "minute"));
    }

    /// <summary>How much time that is in the game.</summary>
    public static string Days(double seconds)
    {
        double days = seconds / DaySeconds;
        if (days < 0.2) return "a short walk";
        if (days < 0.75) return "half a game day";
        return days < 1.25 ? "about 1 game day" : $"about {days:N0} game days";
    }

    public string Verdict => SecondsAround(SprintSpeed) switch
    {
        < 6 * 60 => "Tiny. You can run around it before lunch.",
        < 16 * 60 => "Small. An easy trip, but room for a few biomes.",
        < 45 * 60 => "Medium. Going around is a proper day trip.",
        < 3 * 3600 => "Large. Going around is an expedition.",
        < 12 * 3600 => "Huge. Going around takes many evenings.",
        > 1000 * 3600 => "As big as a real planet. You will only ever see a small part of it.",
        _ => "Enormous. Almost nobody will ever get around it."
    };
}
