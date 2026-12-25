using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>
/// How to get from one place to another place that shows the same land. Around the globe that is one world
/// width along x. Over a pole everything also turns: Turns counts quarter turns, clockwise on the map.
/// </summary>
public readonly record struct Step(int Turns, int X, int Z)
{
    public static readonly Step None = default;

    public Step(bool half, int x, int z) : this(half ? 2 : 0, x, z) { }

    public bool IsNone => this == None;
    public bool Turn => Turns != 0;
    /// <summary>How much to add to anything that says which way something faces.</summary>
    public float Yaw => Turns switch { 1 => -GameMath.PIHALF, 2 => GameMath.PI, 3 => GameMath.PIHALF, _ => 0 };

    public double ToX(double x, double z) => Turns switch { 0 => X + x, 1 => X - z, 2 => X - x, _ => X + z };
    public double ToZ(double x, double z) => Turns switch { 0 => Z + z, 1 => Z + x, 2 => Z - z, _ => Z - x };
    public (double X, double Z) To(double x, double z) => (ToX(x, z), ToZ(x, z));

    // Blocks and chunks have a size, so after a turn another corner is the one that counts
    static int Cell(int turns, int x, int z, int X, int Z, bool wantX) => turns switch
    {
        0 => wantX ? X + x : Z + z,
        1 => wantX ? X - 1 - z : Z + x,
        2 => wantX ? X - 1 - x : Z - 1 - z,
        _ => wantX ? X + z : Z - 1 - x,
    };
    public int BlockX(int x, int z) => Cell(Turns, x, z, X, Z, true);
    public int BlockZ(int x, int z) => Cell(Turns, x, z, X, Z, false);
    public int ChunkX(int cx, int cz) => Cell(Turns, cx, cz, X / 32, Z / 32, true);
    public int ChunkZ(int cx, int cz) => Cell(Turns, cx, cz, X / 32, Z / 32, false);
    public BlockPos Block(BlockPos pos) => new(BlockX(pos.X, pos.Z), pos.Y, BlockZ(pos.X, pos.Z), pos.dimension);

    /// <summary>First this step, then another one.</summary>
    public Step Then(Step next)
    {
        var (x, z) = next.To(X, Z);
        return new Step((Turns + next.Turns) & 3, (int)x, (int)z);
    }

    public Step Back => Turns switch { 0 => new Step(0, -X, -Z), 1 => new Step(3, -Z, X), 2 => this, _ => new Step(1, Z, -X) };

    /// <summary>A direction or speed, which turns but doesn't move.</summary>
    public (double X, double Z) Direction(double x, double z) => new Step(Turns, 0, 0).To(x, z);

    public void Apply(EntityPos pos)
    {
        (pos.X, pos.Z) = To(pos.X, pos.Z);
        if (!Turn) return;
        pos.Yaw += Yaw;
        pos.HeadYaw += Yaw;
        (pos.Motion.X, pos.Motion.Z) = Direction(pos.Motion.X, pos.Motion.Z);
    }

    public void Apply(Vec3d pos) => (pos.X, pos.Z) = To(pos.X, pos.Z);

    public static implicit operator Step(int x) => new(0, x, 0);
}

/// <summary>
/// The shape of the wrapped world. The map is Width blocks wide. The outer Strip blocks on the west and
/// east side are copies of land from the opposite side, so the real world is [Strip, Width - Strip) and
/// Period blocks around. In worlds with poles the outer blocks at the top and bottom are copies too: of the land
/// on the other side of the pole, turned half around.
/// In worlds with polar islands (made with 0.4.0 or newer) the globe is put together like a box: the real land above is the
/// band around the middle, and each pole is a square lid as wide as a quarter of the globe. The lids are kept further down
/// on the map, with strips on all four sides. Walking north from the band you come onto a lid, straight on, and
/// leaving it on the opposite side you are on the other side of the world.
/// </summary>
public static class Globe
{
    public const string ConfigKey = "vsglobeStrip";
    public const string WidthKey = "vsglobeWidth";
    public const string TerrainKey = "vsglobeTerrain";
    public const string LengthKey = "vsglobeLength";
    /// <summary>How new worlds make their land. Old worlds keep the way they were made with.</summary>
    public static int NewestTerrain { get; set; } = 8;
    /// <summary>How far past the seam you walk before being moved. Stops flickering back and forth.</summary>
    public const int Margin = 4;
    /// <summary>How far from the seam the server still accepts a crossing. Covers fast flying and lost packets.</summary>
    public const int CrossingReach = 64;

    public static bool Enabled { get; private set; }
    public static int Width { get; private set; }
    public static int Strip { get; private set; }
    public static int TerrainVersion { get; private set; }
    public static int Length { get; private set; }
    public static bool HasTimeZones { get; private set; }
    public static int Period => Width - 2 * Strip;
    public static int West => Strip;
    public static int East => Width - Strip;

    // The top and bottom of the globe. The land past them is kept free for the poles.
    public static int North => Strip;
    public static int South => Length - Strip;
    /// <summary>Before 0.16 it got colder in a straight line from the equator to the poles, and the deserts and rain forests were closed belts.</summary>
    public static bool OldClimate => TerrainVersion < 8;
    public static bool HasClimate => Enabled && TerrainVersion >= 3 && Length >= 4 * Strip;

    /// <summary>Weather comes in areas of 512 blocks, and a pole has to be in the middle or on the edge of one.</summary>
    public static bool HasPoles => HasClimate && !Islands && TerrainVersion >= 4 && Length % 256 == 0 && Width % 512 == 0;

    // ---- Polar islands ----

    public const string IslandsKey = "vsglobeIslands";
    public static bool Islands { get; private set; }

    /// <summary>
    /// In new worlds with land from MadeLand the polar islands are round, with more sea around them. A lid is a square, and land made
    /// for it used to fill that up to its corners. Older worlds keep that, or their land would get cliffs.
    /// </summary>
    public const string RoundKey = "vsglobeRoundPoles";
    public static bool RoundPoles { get; private set; }
    /// <summary>On a round pole: up to here from the pole (0) to the edge of its square (1) every latitude is a circle, and that is so wide. The rest is sea.</summary>
    const double RoundUntil = 0.88, RoundWide = 0.78;

    /// <summary>
    /// How far from the pole a latitude is, as a part of the way from the pole to the edge of the lid.
    /// </summary>
    /// <param name="part">The latitude: 0 at the pole, 1 where the lid ends.</param>
    /// <param name="corner">How far the edge is in this direction, from 1 in the middle of a side to 1.41 in a corner.</param>
    public static double LidPart(double part, double corner) =>
        (part < RoundUntil ? part / RoundUntil * RoundWide : RoundWide + (part - RoundUntil) / (1 - RoundUntil) * (corner - RoundWide)) / corner;

    /// <summary>The other way around: the latitude at a part of the way to the edge.</summary>
    static double PartAt(double way, double corner)
    {
        double round = way * corner;
        return round < RoundWide ? round / RoundWide * RoundUntil : RoundUntil + (round - RoundWide) / (corner - RoundWide) * (1 - RoundUntil);
    }

    /// <summary>From 0 to 1: the sea around a round island, for land that would still go out too far.</summary>
    public static double RoundSea(double round, double wild) => GameMath.SmoothStep(GameMath.Clamp((round + 0.08 * wild - RoundWide + 0.03) / 0.06, 0, 1));
    /// <summary>How wide and long a lid is.</summary>
    public static int Lid => Period / 4;
    public static int LidWest => Strip;
    public static int LidNorth(bool north) => Length + Strip + (north ? 0 : LidRoom);
    /// <summary>A lid with its strips. The weather needs a bit more room between them than that.</summary>
    static int LidRoom => RoomFor(Lid, Strip);
    public static int RoomFor(int lid, int strip) => lid + 2 * Math.Max(strip, 512);
    /// <summary>The latitude where the band ends and the lids begin. The walk from there to the pole is half as long as from the equator.</summary>
    public const double LidLatitude = 2 / 3.0;

    public static bool IslandsFit(int width, int length, int strip)
    {
        int period = width - 2 * strip;
        return period >= 1024 && period % 1024 == 0 && length == period / 2 + 2 * strip && period >= 4 * strip;
    }

    /// <summary>How long the map has to be to have room for the lids.</summary>
    public static int MapLength(int width, int length, int strip) => length + 2 * ((width - 2 * strip) / 4 + 2 * Math.Max(strip, 512));

    /// <summary>1 for the north lid with its strips, -1 for the south one, 0 for the band.</summary>
    public static int LidAt(double z) => !Islands || z < Length ? 0 : z < Length + LidRoom ? 1 : -1;

    /// <summary>The way from the band onto a lid, for one of its four sides, counted from the start of the world going east.</summary>
    static Step OntoLid(bool north, int side, int sideWest)
    {
        int x = LidWest, z = LidNorth(north), far = Lid;
        return (north, side) switch
        {
            (true, 0) => new Step(0, x - sideWest, z + far - North),
            (true, 1) => new Step(3, x + far - North, z + far + sideWest),
            (true, 2) => new Step(2, x + far + sideWest, z + North),
            (true, _) => new Step(1, x + North, z - sideWest),
            (false, 0) => new Step(0, x - sideWest, z - South),
            (false, 1) => new Step(1, x + far + South, z - sideWest),
            (false, 2) => new Step(2, x + far + sideWest, z + far + South),
            (false, _) => new Step(3, x - South, z + far + sideWest),
        };
    }

    /// <summary>The way from the band onto a lid over one of its four sides. The first side is the one in the middle of the map.</summary>
    public static Step SideOfLid(bool north, int side) => OntoLid(north, side, FirstSide + side * Lid);

    /// <summary>
    /// The real land at a place that is counted from the camera on, as if the map never ended: further than the copies next to a border go.
    /// Lid says which one the camera is on, or 0 for the band. Only with islands.
    /// </summary>
    public static (double X, double Z) RealPlace(double x, double z, int lid)
    {
        double Round(double at) => West + GameMath.Mod(at - West, Period);
        if (lid == 0)
        {
            if (z >= North && z < South) return (Round(x), z);
            bool north = z < North;
            int side = (int)Math.Floor((x - FirstSide) / Lid);
            var (onX, onZ) = OntoLid(north, side & 3, FirstSide + side * Lid).To(x, z);
            // Past the other side of the island it would go down to the band again, but nobody sees that far
            return (GameMath.Clamp(onX, LidWest, LidWest + Lid - 1), GameMath.Clamp(onZ, LidNorth(north), LidNorth(north) + Lid - 1));
        }
        int top = LidNorth(lid > 0);
        double left = LidWest - x, right = x - LidWest - Lid, up = top - z, down = z - top - Lid, most = Math.Max(Math.Max(left, right), Math.Max(up, down));
        if (most < 0) return (x, z);
        int off = most == down ? 0 : most == right ? 1 : most == up ? 2 : 3;
        if (lid < 0) off = most == up ? 0 : most == right ? 1 : most == down ? 2 : 3;
        var (toX, toZ) = SideOfLid(lid > 0, off).Back.To(x, z);
        return (Round(toX), GameMath.Clamp(toZ, North, South - 1));
    }

    static int FirstSide => Width / 2 - Lid / 2;

    static Step HomeOnIslands(double x, double z)
    {
        int lid = LidAt(z);
        if (lid == 0)
        {
            if (z >= North && z < South) return x < West ? Period : x >= East ? -Period : 0;
            int side = (int)Math.Floor((x - FirstSide) / Lid);
            return OntoLid(z < North, side & 3, FirstSide + side * Lid);
        }
        // Whole chunks go to one side, also in the corners
        double midX = Math.Floor(x / 32) * 32 + 16, midZ = Math.Floor(z / 32) * 32 + 16;
        double left = LidWest - midX, right = midX - LidWest - Lid, up = LidNorth(lid > 0) - midZ, down = midZ - LidNorth(lid > 0) - Lid;
        double most = Math.Max(Math.Max(left, right), Math.Max(up, down));
        if (most <= 0 || most > Strip) return 0;
        int off = most == down ? 0 : most == right ? 1 : most == up ? 2 : 3;
        if (lid < 0) off = most == up ? 0 : most == right ? 1 : most == down ? 2 : 3;
        var step = OntoLid(lid > 0, off, FirstSide + off * Lid).Back;
        double toX = step.ToX(midX, midZ);
        return toX < West ? step.Then(Period) : toX >= East ? step.Then(-Period) : step;
    }

    /// <summary>How far outside of the band or its lid a place is. Below 0 inside.</summary>
    static double Past(double x, double z) => LidAt(z) != 0 ? (FromPole(x, z) - 1) * Lid / 2
        : Math.Max(Math.Max(West - x, x - East), Math.Max(North - z, z - South));

    /// <summary>How far from the edge of a lid, inside or outside of it.</summary>
    static double DistanceToLidEdge(double x, double z)
    {
        double fromMiddle = FromPole(x, z) * Lid / 2;
        return Math.Abs(fromMiddle - Lid / 2.0);
    }

    /// <summary>On a lid: 0 at the pole, 1 on the edge. Counted in squares, because the edge is a square.</summary>
    public static double FromPole(double x, double z)
    {
        var (dx, dz) = PoleOffset(x, z);
        return Math.Max(Math.Abs(dx), Math.Abs(dz)) * 2 / Lid;
    }

    /// <summary>On a lid: blocks east and south of the pole, as the map has it.</summary>
    public static (double X, double Z) PoleOffset(double x, double z) => (x - LidWest - Lid / 2.0, z - LidNorth(LidAt(z) > 0) - Lid / 2.0);

    /// <summary>How far the band is from the lids, or a place on a lid from the edge of it. Huge in worlds without islands.</summary>
    public static double DistanceToLids(double x, double z) => !Islands ? double.MaxValue
        : LidAt(z) != 0 ? DistanceToLidEdge(x, z) : Math.Min(Math.Abs(z - North), Math.Abs(z - South));

    /// <summary>
    /// How far around the globe a place is, from 0 at the west end of the band to 1 at the east end. On a lid it is counted
    /// along the square around the pole, so that it goes on where the band had it.
    /// </summary>
    public static double Around(double x, double z)
    {
        (x, z) = HomeStep(x, z).To(x, z);
        int lid = LidAt(z);
        if (lid == 0) return GameMath.Mod((x - West) / Period, 1);
        var (dx, dz) = PoleOffset(x, z);
        dz *= lid;
        double far = Math.Max(Math.Max(Math.Abs(dx), Math.Abs(dz)), 1e-9);
        // The first side is the one towards the start of the world, and then it goes on to the east
        double side = dz == far ? dx / far : dx == far ? 2 - dz / far : dz == -far ? 4 - dx / far : 6 + dz / far;
        return GameMath.Mod(0.5 + side / 8, 1);
    }

    /// <summary>1 at the north pole, 0 at the equator, -1 at the south pole.</summary>
    public static double Latitude(double x, double z)
    {
        (x, z) = HomeStep(x, z).To(x, z);
        int lid = LidAt(z);
        if (lid == 0) return Latitude(z) * (Islands ? LidLatitude : 1);
        double part = Math.Min(1, FromPole(x, z));
        if (RoundPoles && part > 0)
        {
            var (dx, dz) = PoleOffset(x, z);
            part = Math.Min(1, PartAt(part, Math.Sqrt(dx * dx + dz * dz) / Math.Max(Math.Abs(dx), Math.Abs(dz))));
        }
        return lid * (1 - (1 - LidLatitude) * part);
    }

    /// <summary>The real land at a longitude (0 to 1, from the west end) and latitude (-1 to 1).</summary>
    public static (double X, double Z) PlaceAt(double around, double latitude)
    {
        around = GameMath.Mod(around, 1);
        latitude = GameMath.Clamp(latitude, -1, 1);
        double edge = Islands ? LidLatitude : 1;
        if (Math.Abs(latitude) <= edge) return (West + around * Period, North + GameMath.Clamp((1 - latitude / edge) / 2, 0, 0.99999) * (South - North));
        bool north = latitude > 0;
        var (dx, dz) = OnSquare(around);
        double part = (1 - Math.Abs(latitude)) / (1 - edge);
        if (RoundPoles) part = LidPart(part, Math.Sqrt(dx * dx + dz * dz));
        double half = Lid / 2.0 * Math.Min(part, 0.99999);
        return (LidWest + Lid / 2.0 + dx * half, LidNorth(north) + Lid / 2.0 + dz * half * (north ? 1 : -1));
    }

    /// <summary>Where a longitude (0 to 1) meets the edge of a lid, from -1 to 1 seen from its middle.</summary>
    public static (double X, double Z) OnSquare(double around)
    {
        double side = GameMath.Mod((around - 0.5) * 8 + 1, 8) - 1;
        return side < 1 ? (side, 1.0) : side < 3 ? (1.0, 2 - side) : side < 5 ? (4 - side, -1.0) : (-1.0, side - 6);
    }

    /// <summary>
    /// Seen from above, the direction north is somewhere else for every place on a lid. This says how far
    /// everything in the sky has to turn there. On the band it is 0.
    /// </summary>
    public static double SkyTurn(double x, double z)
    {
        if (!Islands) return 0;
        var home = HomeStep(x, z);
        var (homeX, homeZ) = home.To(x, z);
        int lid = LidAt(homeZ);
        return (lid == 0 ? 0 : lid * 2 * Math.PI * (Around(homeX, homeZ) - 0.5)) - home.Yaw;
    }

    /// <summary>
    /// Over a pole you come out at PoleTurn - x. Every line that is folded onto itself like that has two places where you
    /// come out right where you went in. Worlds from 0.3.0 have those a quarter of the globe away from the start, so that
    /// going straight north from there leads to exactly the other side of the world.
    /// </summary>
    static int PoleTurn => TerrainVersion >= 5 && Period % 1024 == 0 ? Width + Period / 2 : Width;

    /// <summary>The way over a pole that ends on the real land.</summary>
    static Step OverPole(double x, bool north)
    {
        int turn = PoleTurn;
        while (turn - x > East) turn -= Period;
        while (turn - x <= West) turn += Period;
        return new Step(true, turn, 2 * (north ? North : South));
    }

    /// <summary>1 at the top of the band, 0 at the equator, -1 at the bottom.</summary>
    public static double Latitude(double z)
    {
        double along = Math.Abs((z - North) / (South - North)) % 2;
        return 1 - 2 * (along > 1 ? 2 - along : along);
    }

    public static int StripForWidth(int width) => width >= 2048 ? 512 : 256;

    public static bool WidthIsSupported(int width) => width >= 1024 && width % 32 == 0;

    public static void Configure(int width, int strip)
    {
        Width = width;
        Strip = strip;
        Enabled = strip > 0 && width > 2 * strip;
    }

    static void FindSteps()
    {
        var steps = new List<Step> { Period, -Period };
        if (HasPoles)
        {
            foreach (int pole in new[] { North, South })
            {
                foreach (int laps in new[] { 0, 1, -1, 2, -2 }) steps.Add(new Step(true, PoleTurn + laps * Period, 2 * pole));
            }
        }
        if (Islands)
        {
            foreach (bool north in new[] { true, false })
            {
                for (int side = -3; side < 5; side++)
                {
                    var onto = OntoLid(north, side & 3, FirstSide + side * Lid);
                    steps.Add(onto);
                    steps.Add(onto.Back);
                }
            }
        }
        Steps = steps.ToArray();
    }

    public static void Disable()
    {
        Enabled = false;
        TallWorld.Set(0);
    }

    public static bool ReadConfig(ITreeAttribute config, int width)
    {
        TallWorld.Set(0);
        int strip = config?.GetInt(ConfigKey, 0) ?? 0;
        // If the map was resized after creation the copies no longer line up, so leave the land alone
        if (strip <= 0 || config.GetInt(WidthKey, 0) != width) return false;
        Configure(width, strip);
        TerrainVersion = config.GetInt(TerrainKey, 1);
        Length = config.GetInt(LengthKey, 0);
        Islands = TerrainVersion >= 6 && config.GetBool(IslandsKey);
        RoundPoles = Islands && config.GetBool(RoundKey);
        HasTimeZones = HasClimate && config.GetBool(TimeZones.ConfigKey);
        FindSteps();
        TallWorld.Set(Enabled ? config.GetInt(TallWorld.ConfigKey) : 0);
        return Enabled;
    }

    /// <summary>Whether the seam or a pole lies within so many blocks, or the place is in a copied strip.</summary>
    public static bool TooCloseToSeam(int x, int z, int blocks) =>
        Islands ? IsCopy(x, z) || DistanceToSeam(x, z) < blocks : x < West + blocks || x >= East - blocks || HasPoles && (z < North + blocks || z >= South - blocks);

    static bool InStrip(int x) => x < West || x >= East;

    public static bool IsCopy(int x, int z) => Islands ? !HomeOnIslands(x, z).IsNone : InStrip(x) || HasPoles && (z < North || z >= South);

    /// <summary>Whether all land within so many blocks of a chunk is a copy too, or nothing at all.</summary>
    public static bool OnlyCopied(int cx, int cz, int blocks)
    {
        int middleX = cx * 32 + 16, middleZ = cz * 32 + 16;
        // The real land and each lid are rectangles, so the four corners are enough
        foreach (int dx in new[] { -blocks, 0, blocks })
        {
            foreach (int dz in new[] { -blocks, 0, blocks })
            {
                int x = GameMath.Clamp(middleX + dx, 0, Width - 1), z = Math.Max(middleZ + dz, 0);
                if (!IsCopy(x, z)) return false;
            }
        }
        return true;
    }

    public static bool IsCopyChunk(int cx, int cz) => IsCopy(cx * 32, cz * 32);

    /// <summary>
    /// Whether a chunk is part of the planet itself. Next to the lids there is map that is no copy, but isn't real either: nobody can get there.
    /// </summary>
    public static bool IsRealChunk(int cx, int cz)
    {
        int x = cx * 32, z = cz * 32, lid = LidAt(z);
        if (!Islands) return !IsCopy(x, z);
        return lid == 0 ? !InStrip(x) && z >= North && z < South
            : x >= LidWest && x < LidWest + Lid && z >= LidNorth(lid > 0) && z < LidNorth(lid > 0) + Lid;
    }

    static bool OnMap(double x, double z) => x >= 0 && x < Width && z >= 0 && (!HasPoles || z < Length);

    /// <summary>Every way to another copy of the same land. Most of them end up off the map or, with islands, only count close to one side of a lid.</summary>
    public static Step[] Steps { get; private set; } = Array.Empty<Step>();

    /// <summary>From any place on the map to the real land it shows.</summary>
    public static Step HomeStep(double x, double z)
    {
        if (Islands) return HomeOnIslands(x, z);
        if (HasPoles && (z < North || z >= South)) return OverPole(x, z < North);
        return x < West ? Period : x >= East ? -Period : 0;
    }

    /// <summary>The ways from a place to all other places on the map that show the same land.</summary>
    public static IEnumerable<Step> CopiesOf(double x, double z)
    {
        if (!Islands)
        {
            foreach (var step in Steps)
            {
                if (OnMap(step.ToX(x, z), step.ToZ(x, z))) yield return step;
            }
            yield break;
        }
        var home = HomeOnIslands(x, z);
        var (homeX, homeZ) = home.To(x, z);
        if (!home.IsNone) yield return home;
        // Nothing far from the edges has copies
        if (DistanceToSeam(homeX, homeZ) > Strip) yield break;
        foreach (var away in Steps)
        {
            var (toX, toZ) = away.To(homeX, homeZ);
            if (toX < 0 || toX >= Width || toZ < 0 || toX == x && toZ == z || HomeOnIslands(toX, toZ) != away.Back) continue;
            yield return home.Then(away);
        }
    }

    /// <summary>The ways to all other copies of a block that are on the map.</summary>
    public static IEnumerable<Step> Copies(int x, int z) => CopiesOf(x + 0.5, z + 0.5);

    public static IEnumerable<Step> ChunkCopies(int cx, int cz) => CopiesOf(cx * 32 + 16, cz * 32 + 16);

    /// <summary>How many blocks past the seam, a pole or the edge of a lid a place is.</summary>
    public static double Beyond(double x, double z)
    {
        double around = Math.Max(West - x, x - East);
        return Islands ? Past(x, z) : HasPoles ? Math.Max(around, Math.Max(North - z, z - South)) : around;
    }

    /// <summary>How a moving thing should be moved. None when it should stay.</summary>
    public static Step JumpOffset(double x, double z = double.NaN)
    {
        if (!Enabled) return Step.None;
        if (Islands && !double.IsNaN(z)) return Past(x, z) > Margin ? HomeStep(x, z) : Step.None;
        if (HasPoles && z < North - Margin) return OverPole(x, true);
        if (HasPoles && z >= South + Margin) return OverPole(x, false);
        if (x >= East + Margin) return -Period;
        if (x < West - Margin) return Period;
        return Step.None;
    }

    /// <summary>
    /// The step that explains going from one place to the other, or None if it is an ordinary move.
    /// Both places must be close to the seam or a pole, so this can't be used to jump anywhere else.
    /// </summary>
    public static Step CrossingBetween(double fromX, double fromZ, double toX, double toZ)
    {
        if (!Enabled) return Step.None;
        // Someone flying fast can be far into a copy before the real land has loaded. Going home from there is always fine
        var back = HomeStep(fromX, fromZ);
        if (!back.IsNone && Math.Abs(back.ToX(fromX, fromZ) - toX) <= CrossingReach && Math.Abs(back.ToZ(fromX, fromZ) - toZ) <= CrossingReach) return back;
        if (DistanceToSeam(fromX, fromZ) > CrossingReach || DistanceToSeam(toX, toZ) > CrossingReach) return Step.None;
        double Off(double x, double z) => Math.Max(Math.Abs(toX - x), Math.Abs(toZ - z));
        double best = Off(fromX, fromZ);
        var result = Step.None;
        foreach (var step in Steps)
        {
            double off = Off(step.ToX(fromX, fromZ), step.ToZ(fromX, fromZ));
            if (off > CrossingReach || off >= best) continue;
            best = off;
            result = step;
        }
        return result;
    }

    /// <summary>The step that brings something closest to a place. None unless it really gets closer.</summary>
    public static Step StepTowards(double x, double z, double placeX, double placeZ, double hysteresis = 0)
    {
        if (!Enabled) return Step.None;
        double Distance(double px, double pz) => Math.Sqrt((px - placeX) * (px - placeX) + (pz - placeZ) * (pz - placeZ));
        double best = Distance(x, z) - hysteresis;
        var result = Step.None;
        foreach (var step in CopiesOf(x, z))
        {
            var (nx, nz) = step.To(x, z);
            double distance = Distance(nx, nz);
            if (distance >= best) continue;
            best = distance;
            result = step;
        }
        return result;
    }

    public static double DistanceToSeam(double x) => Math.Min(Math.Abs(x - West), Math.Abs(x - East));

    public static double DistanceToPole(double z) => HasPoles ? Math.Min(Math.Abs(z - North), Math.Abs(z - South)) : double.MaxValue;

    public static double DistanceToSeam(double x, double z) => LidAt(z) != 0 ? DistanceToLidEdge(x, z)
        : Islands ? Math.Min(DistanceToSeam(x), DistanceToLids(x, z)) : Math.Min(DistanceToSeam(x), DistanceToPole(z));
}
