using System;
using System.Collections.Generic;
using System.IO;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// The shapes of the mod's own land that are too small for its map: craters, steps in dry mountains, dunes and cliffs. They are worked
/// out for each block, so they are as sharp on a huge globe as on a small one.
/// </summary>
public sealed class PlanetShapes
{
    public enum Rock { Usual, Basalt, Gravel, Lava, Ice, Snow, Bare, Scree }

    /// <summary>In blocks: how high one step of a dry mountain is.</summary>
    const double Step = 19;
    const int Width = MadeLand.ZoneWidth, Height = Width / 2;

    /// <summary>See <see cref="Globe.OldClimate"/>.</summary>
    public bool OldClimate { get; init; }
    readonly int around;
    readonly double radius;
    readonly byte[] wet, steps, dunes, cliffs;
    readonly Volcano[] volcanoes;
    /// <summary>How high the edge of each crater is. It takes a few looks to know, so it is kept. 0 when it isn't known yet.</summary>
    readonly double[] rims;
    readonly SimplexNoiseOctave bend = new(900), rough = new(901), edge = new(902);

    public PlanetShapes(MadeLand land, int around)
        : this(around, land.Wet, land.Steps, land.Dunes, land.Cliffs, land.Volcanoes.ToArray()) { }

    PlanetShapes(int around, byte[] wet, byte[] steps, byte[] dunes, byte[] cliffs, Volcano[] volcanoes)
    {
        (this.around, this.wet, this.steps, this.dunes, this.cliffs, this.volcanoes) = (around, wet, steps, dunes, cliffs, volcanoes);
        radius = around / (2 * Math.PI);
        rims = new double[volcanoes.Length];
    }

    public PlanetShapes(BinaryReader from, int around) : this(around, Map(from), Map(from), Map(from), Map(from), Volcanoes(from)) { }

    static byte[] Map(BinaryReader from)
    {
        var map = new byte[Width * Height];
        from.BaseStream.ReadExactly(map);
        return map;
    }

    static Volcano[] Volcanoes(BinaryReader from)
    {
        var all = new Volcano[from.ReadInt32()];
        for (int i = 0; i < all.Length; i++) all[i] = new Volcano(from.ReadDouble(), from.ReadDouble(), from.ReadSingle(), from.ReadSingle(), from.ReadSingle(), from.ReadBoolean());
        return all;
    }

    public void Write(BinaryWriter to)
    {
        foreach (byte[] map in new[] { wet, steps, dunes, cliffs }) to.Write(map);
        to.Write(volcanoes.Length);
        foreach (var one in volcanoes)
        {
            to.Write(one.Around);
            to.Write(one.Latitude);
            to.Write(one.Radius);
            to.Write(one.High);
            to.Write(one.Crater);
            to.Write(one.Active);
        }
    }

    public IReadOnlyList<Volcano> All => volcanoes;

    public BigCaves Caves { get; private set; }

    /// <summary>For worlds with wild mountains.</summary>
    public bool OnlyLowSteps { get; set; }

    /// <summary>Only for worlds that were made with them.</summary>
    public void DigCaves(Planet planet)
    {
        int seed = 17;
        foreach (byte one in wet) seed = seed * 31 + one;
        foreach (var one in volcanoes) seed = seed * 31 + one.Around.GetHashCode();
        Caves = new BigCaves(planet, this, seed, around);
    }

    /// <summary>From 0 to 1, softly between the dots.</summary>
    static double Look(byte[] map, double around, double latitude)
    {
        double x = around * Width - 0.5, y = GameMath.Clamp((1 - latitude) / 2 * Height - 0.5, 0, Height - 1);
        int left = (int)Math.Floor(x), top = (int)y, below = Math.Min(top + 1, Height - 1) * Width, right = left + 1 & Width - 1;
        double fx = x - left, fy = y - top;
        left &= Width - 1;
        top *= Width;
        return ((map[top + left] * (1 - fx) + map[top + right] * fx) * (1 - fy) + (map[below + left] * (1 - fx) + map[below + right] * fx) * fy) / 255;
    }

    public double Damp(double around, double latitude) => Look(wet, around, latitude);

    (double X, double Y, double Z) OnBall(double at, double latitude)
    {
        double turn = at * 2 * Math.PI, up = latitude * Math.PI / 2, wide = Math.Cos(up) * radius;
        return (Math.Cos(turn) * wide, Math.Sin(up) * radius, Math.Sin(turn) * wide);
    }

    /// <summary>How much of the game's own small hills fits there. Steps, dunes and craters have to stay clean.</summary>
    public double Rough(double at, double latitude)
    {
        if (Near(at, latitude, 0.6, out _, out _) >= 0) return 0;
        return 0.45 * (1 - Math.Max(Look(steps, at, latitude), Look(dunes, at, latitude)));
    }

    /// <summary>Moves a few blocks, so that rivers and coasts don't follow the dots of the map.</summary>
    public void Bend(ref double at, ref double latitude)
    {
        var (x, y, z) = OnBall(at, latitude);
        double east = bend.Evaluate(x / 52, y / 52, z / 52) * 9 + rough.Evaluate(x / 19, y / 19, z / 19) * 2.5, north = edge.Evaluate(x / 52, y / 52, z / 52) * 9 + bend.Evaluate(x / 19, y / 19, z / 19) * 2.5;
        at += east / (around * Math.Max(0.2, Math.Cos(latitude * Math.PI / 2)));
        at -= Math.Floor(at);
        latitude = GameMath.Clamp(latitude + north / (around / 4.0), -1, 1);
    }

    static double Soft(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);

    /// <summary>The ground with everything on it, in blocks above the water.</summary>
    public double Finish(Planet planet, double at, double latitude, double rise, int room)
    {
        if (rise > 0)
        {
            double stepped = Look(steps, at, latitude), sandy = Look(dunes, at, latitude), steep = Look(cliffs, at, latitude);
            // High up the mountain's own walls take over
            if (OnlyLowSteps) stepped *= 1 - 0.85 * Soft((rise / room - 0.22) / 0.25);
            // A volcano keeps its smooth slopes, also in a dry place
            if (Near(at, latitude, 1, out _, out double slope) >= 0)
            {
                double keep = Soft((slope - 0.5) / 0.5);
                (stepped, sandy) = (stepped * keep, sandy * keep);
            }
            var (x, y, z) = OnBall(at, latitude);
            // A wall right behind the beach, that the land behind it slowly goes down from
            if (steep > 0) rise += steep * 17 * (1 - Math.Exp(-Math.Max(0, rise - 1.6) / 1.1)) * Math.Exp(-rise / 34);
            if (stepped > 0)
            {
                // Hard layers of rock stay as flat tops with cliffs, and soft ones wash away
                double wave = bend.Evaluate(x / 90, y / 90, z / 90) * 3, high = rise * (1 + 0.35 * stepped) + wave, floor = Math.Floor(high / Step);
                double wanted = (floor + Soft((high / Step - floor - 0.34) / 0.34)) * Step + 2;
                rise = GameMath.Lerp(rise, Math.Max(1, wanted), Math.Min(1, stepped * 1.6) * Soft((rise - 3) / 6));
            }
            if (sandy > 0 && rise < 60)
            {
                // Long on the side of the wind, steep behind it
                double turned = bend.Evaluate(x / 160, y / 160, z / 160) * 1.5, along = (at * this.around * Math.Cos(latitude * Math.PI / 2) + turned * 30) / 46;
                double part = along - Math.Floor(along), dune = part < 0.72 ? Soft(part / 0.72) : 1 - Soft((part - 0.72) / 0.28);
                double size = 0.5 + 0.5 * GameMath.Clamp(rough.Evaluate(x / 70, y / 70, z / 70) * 1.6 + 0.4, 0, 1);
                rise += sandy * 10 * size * dune * Soft((rise - 2) / 5) * Soft((60 - rise) / 20);
            }
        }
        int volcano = Near(at, latitude, 0, out double far, out _);
        return volcano < 0 ? rise : Crater(planet, volcano, far, rise, room);
    }

    // ---- High mountains ----

    /// <summary>From 0 to 1: a sharp line where the noise is 0, and soft hollows between.</summary>
    static double Ridge(double noise)
    {
        double part = 1 - Math.Min(1, Math.Abs(noise) * 1.25);
        return part * part;
    }

    /// <summary>
    /// Wind, frost and falling rock leave sharp ridges, towers and walls with ledges on a high mountain. The map has a dot for every
    /// few blocks at best, so this is worked out for each block.
    /// </summary>
    /// <param name="wild">0 next to water, so that it stays in its bed.</param>
    public double Peaks(double at, double latitude, double rise, int room, double wild)
    {
        double high = Soft((rise / room - 0.2) / 0.4) * wild;
        if (high <= 0) return rise;
        // A volcano keeps its shape
        if (Near(at, latitude, 1, out _, out double slope) >= 0) high *= Soft((slope - 0.6) / 0.4);
        if (high <= 0) return rise;
        var (x, y, z) = OnBall(at, latitude);
        double bentX = x + 9 * rough.Evaluate(x / 37, y / 37, z / 37), bentZ = z + 9 * edge.Evaluate(x / 37, y / 37, z / 37);
        double big = Ridge(bend.Evaluate(bentX / 105, y / 105, bentZ / 105)), middle = Ridge(edge.Evaluate(bentX / 48, y / 48, bentZ / 48)), small = Ridge(rough.Evaluate(bentX / 21, y / 21, bentZ / 21));
        // Small ridges only on the big ones, as on a real mountain
        double ridges = 0.17 * (big - 0.35) + 0.085 * (middle - 0.3) * (0.5 + 0.6 * big) + 0.035 * (small - 0.3) * (0.4 + middle);
        // Where many of them cross there would be a needle
        rise += high * room * (ridges > 0.05 ? 0.05 + 0.09 * Math.Tanh((ridges - 0.05) / 0.09) : ridges);
        // Walls of hard rock with ledges between them
        double walls = high * Soft(edge.Evaluate(x / 130, y / 130, z / 130) * 2.2 + 0.55);
        if (walls > 0)
        {
            const double Wall = 27;
            double tilted = rise + 17 * bend.Evaluate(x / 110, y / 110, z / 110) + 5 * edge.Evaluate(x / 29, y / 29, z / 29), floor = Math.Floor(tilted / Wall), part = tilted / Wall - floor;
            double wanted = (floor + 0.35 * part + 0.65 * Soft((part - 0.45) / 0.3)) * Wall;
            rise += (wanted - tilted) * 0.7 * walls;
        }
        return Math.Max(2, rise);
    }

    /// <summary>Whether bare rock and snow are possible there.</summary>
    public bool IsHigh(double rise, int room) => rise > room * 0.2;

    /// <summary>What the ground is made of on a mountain.</summary>
    public Rock OnPeak(double at, double latitude, double rise, double steep)
    {
        var (x, y, z) = OnBall(at, latitude);
        double spot = bend.Evaluate(x / 40, y / 40, z / 40), small = rough.Evaluate(x / 7, y / 7, z / 7);
        // In blocks above the sea: from where on snow stays all year
        double snow = Math.Max(20, (GlobeLook.Temperature(latitude, 1, old: OldClimate) + 3.5) * 5) + 14 * spot + 4 * small, soil = 0.5 * Soft((snow - rise) / 60);
        if (rise > snow && steep < 1.7 + 0.02 * (rise - snow) + 0.3 * small) return Rock.Snow;
        if (steep > 1.3 + soil + 0.25 * small) return Rock.Bare;
        // Loose stones below the walls, and no more soil close to the snow
        if (steep > 1 + soil + 0.2 * small) return small > 0 ? Rock.Scree : Rock.Bare;
        return rise > snow - 16 + 12 * small ? (spot + small > 0 ? Rock.Scree : Rock.Bare) : Rock.Usual;
    }

    // ---- Volcanoes ----

    /// <summary>Which volcano it is, or -1. Far is counted in craters, and out in how wide the whole mountain is.</summary>
    /// <param name="part">How much of the mountain counts. The crater always does.</param>
    int Near(double at, double latitude, double part, out double far, out double outside)
    {
        (far, outside) = (0, 0);
        for (int i = 0; i < volcanoes.Length; i++)
        {
            var one = volcanoes[i];
            double reach = Math.Max(one.Crater * 1.9, one.Radius * part), dy = (latitude - one.Latitude) * around / 4;
            if (one.High <= 0 || Math.Abs(dy) > reach) continue;
            double dx = at - one.Around;
            dx = (dx - Math.Round(dx)) * around * Math.Cos((latitude + one.Latitude) * Math.PI / 4);
            double away = Math.Sqrt(dx * dx + dy * dy);
            if (away > reach) continue;
            double turn = Math.Atan2(dy, dx);
            away *= 1 + 0.07 * Math.Sin(turn * 3 + i) + 0.04 * Math.Sin(turn * 7 + i * 2);
            (far, outside) = (away / one.Crater, away / one.Radius);
            return i;
        }
        return -1;
    }

    static double Deep(Volcano one) => GameMath.Clamp(one.Crater * 0.85, 8, 24);

    double RimOf(Planet planet, int i, int room)
    {
        if (rims[i] != 0) return rims[i];
        var one = volcanoes[i];
        double sum = 0;
        for (int k = 0; k < 8; k++)
        {
            double turn = k * Math.PI / 4;
            sum += planet.Smooth(one.Around + Math.Cos(turn) * one.Crater / (around * Math.Cos(one.Latitude * Math.PI / 2)), one.Latitude + Math.Sin(turn) * one.Crater / (around / 4.0), room);
        }
        return rims[i] = Math.Max(6, sum / 8);
    }

    double Crater(Planet planet, int i, double far, double rise, int room)
    {
        double rim = RimOf(planet, i, room), floor = Math.Max(3, rim - Deep(volcanoes[i]));
        if (far >= 1.8) return rise;
        // The edge is as high all around, so that the lava stays in
        if (far >= 1) return GameMath.Lerp(rise, rim, Soft((1.8 - far) / 0.8));
        return GameMath.Lerp(floor, rim, Soft((far - 0.42) / 0.58));
    }

    /// <summary>What the ground is made of on a volcano.</summary>
    /// <param name="lava">How high the lava stands, in blocks above the water.</param>
    public Rock RockAt(Planet planet, double at, double latitude, double rise, int room, out double lava)
    {
        lava = 0;
        int i = Near(at, latitude, 0.75, out double far, out double outside);
        if (i < 0 || rise < 2) return Rock.Usual;
        var one = volcanoes[i];
        double rim = RimOf(planet, i, room), floor = Math.Max(3, rim - Deep(one));
        if (one.Active && far < 1)
        {
            lava = floor + Math.Max(2, (rim - floor) * 0.35);
            if (rise < lava) return Rock.Lava;
            lava = 0;
        }
        var (x, y, z) = OnBall(at, latitude);
        double spot = edge.Evaluate(x / 26, y / 26, z / 26), small = edge.Evaluate(x / 5, y / 5, z / 5);
        // Nothing grows near the top yet. On an old one only the crater is still bare.
        double bare = (one.Active ? 0.4 : 0.14) + spot * 0.17 + small * 0.05;
        if (far > 1.2 && outside > bare) return Rock.Usual;
        return small > 0.32 ? Rock.Gravel : Rock.Basalt;
    }

    /// <summary>Rain fills the crater of a volcano that is asleep, unless it stands in a dry place.</summary>
    public bool CraterLake(Planet planet, double at, double latitude, int room, out PlanetWater.Spot lake)
    {
        lake = default;
        int i = Near(at, latitude, 0, out double far, out _);
        if (i < 0 || volcanoes[i].Active || far >= 1 || Damp(volcanoes[i].Around, volcanoes[i].Latitude) < 0.22) return false;
        double rim = RimOf(planet, i, room), floor = Math.Max(3, rim - Deep(volcanoes[i]));
        int level = (int)(floor + (rim - floor) * 0.45);
        if (GameMath.Lerp(floor, rim, Soft((far - 0.42) / 0.58)) < level - 1) lake = new PlanetWater.Spot(true, level, level - 1);
        return true;
    }

    /// <param name="more">In blocks.</param>
    public bool VolcanoNear(double at, double latitude, double more)
    {
        foreach (var one in volcanoes)
        {
            double dx = at - one.Around, dy = (latitude - one.Latitude) * around / 4;
            dx = (dx - Math.Round(dx)) * around * Math.Cos((latitude + one.Latitude) * Math.PI / 4);
            if (one.High > 0 && dx * dx + dy * dy < (one.Crater * 1.2 + more) * (one.Crater * 1.2 + more)) return true;
        }
        return false;
    }

    /// <summary>Whether it is on a volcano with lava in it, where rain dries up before it gets anywhere.</summary>
    /// <param name="more">In blocks.</param>
    public bool TooHot(double at, double latitude, double more)
    {
        foreach (var one in volcanoes)
        {
            if (one.High <= 0 || !one.Active) continue;
            double dx = at - one.Around, dy = (latitude - one.Latitude) * around / 4, reach = one.Radius + more;
            dx = (dx - Math.Round(dx)) * around * Math.Cos((latitude + one.Latitude) * Math.PI / 4);
            if (dx * dx + dy * dy < reach * reach) return true;
        }
        return false;
    }

    /// <summary>What lies on a glacier: snow, and bare ice where the wind took it away.</summary>
    public Rock OnIce(double at, double latitude)
    {
        var (x, y, z) = OnBall(at, latitude);
        return edge.Evaluate(x / 30, y / 30, z / 30) + 0.5 * rough.Evaluate(x / 7, y / 7, z / 7) > -0.1 ? Rock.Snow : Rock.Ice;
    }

    public bool InCrater(double at, double latitude) => Near(at, latitude, 0, out double far, out _) >= 0 && far < 1.25;

    public double HeatAt(double at, double latitude)
    {
        int i = Near(at, latitude, 1, out _, out double outside);
        return i < 0 ? 0 : (volcanoes[i].Active ? 1 : 0.6) * Soft((1 - outside) * 2);
    }
}
