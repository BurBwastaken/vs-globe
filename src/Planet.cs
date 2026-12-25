using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// The shape of a planet that was made from a picture. It says where the land and the sea are and how high the ground is. The game adds
/// its own small hills. It is kept in the world itself, so the picture is only needed once.
/// </summary>
public class Planet
{
    /// <summary>In the settings of a world: which picture, and from 0 to 1 how high the mountains are.</summary>
    public const string NameKey = "vsglobePlanet", MountainsKey = "vsglobeMountains";
    /// <summary>What to ask for on a server to get the land the game makes.</summary>
    public const string GamesOwn = "Game";
    const string DataKey = "vsglobePlanet";
    /// <summary>2 has detail between the dots of the picture, 3 has hills that are nearly as high as real ones. 4 is the mod's own land,
    /// 5 has lakes and rivers above the sea in it, and 6 has steep and bare mountains. 7 is a picture again: real hills keep their real
    /// height for longer, and high land isn't colder and wetter than it really is. 8 is the Earth, with its real climates.</summary>
    /// <summary>Since 1.1 made land has round islands at the poles. For the rest it is the same as MadeVersion.</summary>
    const byte RoundMade = 9;
    const byte Version = 8, PictureVersion = 7, OldMade = 4, MadeVersion = 6;
    /// <summary>In blocks: the deepest sea floor, and how much of the sky stays free above the highest mountain.</summary>
    const int Deepest = 50, Sky = 22;
    /// <summary>The level that only rivers have.</summary>
    const short RiverBed = -900;
    const double LowLand = 55, Soft = 7;

    /// <summary>The one the world that is running was made from, or null.</summary>
    public static Planet Current { get; private set; }

    readonly int width, height;
    /// <summary>From -32767 for the deepest sea to 32767 for the highest mountain.</summary>
    readonly short[] level;
    readonly double mountains;
    /// <summary>Whether hills are higher than the same height would be on a mountain.</summary>
    bool realHills;
    /// <summary>Whether real hills keep their real height for as long as they can, and the climate knows how high the land really is.</summary>
    bool trueHeights;
    public bool HasTrueHeights => trueHeights && Real != null;
    /// <summary>Whether it has the climates of the real Earth.</summary>
    public bool IsEarth { get; internal set; }
    /// <summary>Whether a place is part of an ocean, not a lake.</summary>
    readonly bool[] ocean;
    /// <summary>Whether it comes from a world that was made before 0.16, see <see cref="Globe.OldClimate"/>.</summary>
    public bool OldClimate { get; private set; }
    /// <summary>What the mod's own land has on top of its heights. Null for a planet from a picture.</summary>
    PlanetShapes shapes;
    /// <summary>Lakes and rivers above the sea. Null without.</summary>
    PlanetWater high;
    /// <summary>How thick the ice of glaciers is, in tenths of a block. Null without.</summary>
    byte[] ice;
    /// <summary>Whether the mountains of the mod's own land have ridges, walls and bare rock.</summary>
    bool peaks;
    /// <summary>In blocks from the sea to the top of the world, for <see cref="BigCaves"/>. Older worlds always count with that of a usual world.</summary>
    internal int CaveRoom { get; private set; } = 146;
    /// <summary>From 0 at water and glaciers to 255 a bit away from them, where a mountain can be as wild as it likes.</summary>
    byte[] wild;
    /// <summary>What a picture is too small for, on a big globe. Null without.</summary>
    PlanetDetail detail;
    /// <summary>The real heights of the Earth, when they were asked for. Null without.</summary>
    public RealHeights Real { get; private set; }

    Planet(int width, int height, short[] level, double mountains)
    {
        this.width = width;
        this.height = height;
        this.level = level;
        this.mountains = mountains;
        ocean = FindOceans();
    }

    /// <summary>The mod's own land.</summary>
    public static Planet From(MadeLand land, int around, double mountains)
    {
        var level = new short[land.Level.Length];
        for (int i = 0; i < level.Length; i++)
        {
            // The other way around than in Rise
            if (land.River[i]) level[i] = RiverBed;
            else if (land.IsSea(i))
            {
                level[i] = (short)-Math.Clamp(Math.Pow(Math.Max(0, land.SeaDepth(i) - 1.5) / Deepest, 1 / 0.6) * 32767, 1, 32767);
                if (level[i] == RiverBed) level[i]--;
            }
            else level[i] = (short)Math.Clamp(Math.Pow(Math.Max(0, land.Level[i] - 1) / MadeLand.Room, 1 / 0.75) * 32767, 1, 32767);
        }
        var high = new short[level.Length];
        for (int i = 0; i < high.Length; i++) if (land.High[i] > 0) high[i] = (short)Math.Clamp(Math.Pow(Math.Max(0, land.High[i] - 0.95) / MadeLand.Room, 1 / 0.75) * 32767, 1, 32767);
        var result = new Planet(land.Width, land.Height, level, mountains) { shapes = new PlanetShapes(land, around), high = PlanetWater.From(land.Width, land.Height, high, level), ice = IceOf(land), peaks = true };
        result.FindWild();
        result.shapes.DigCaves(result);
        // The water of a river is fresh up to the sea
        result.KeepRiversFresh(land.River);
        return result;
    }

    void KeepRiversFresh(bool[] river)
    {
        for (int i = 0; i < river.Length; i++) if (river[i]) ocean[i] = false;
    }

    public static Planet From(PlanetPicture picture, int around, double water, double mountains)
    {
        picture = picture.For(around);
        int sea = picture.SeaLevel(water), w = picture.Width, h = picture.Height;
        var level = new short[w * h];
        long wet = 0, flat = 0;
        for (int i = 0; i < level.Length; i++)
        {
            int bright = picture.Bright[i];
            if (bright <= sea)
            {
                wet++;
                if (bright > sea - 200) flat++;
                level[i] = (short)-Math.Max(1, (int)((sea - bright) / (double)Math.Max(1, sea) * 32767));
            }
            else level[i] = (short)Math.Max(1, (int)((bright - sea) / (65535.0 - sea) * 32767));
        }
        // Without a sea floor in the picture it gets deeper away from the coast
        if (flat * 2 > wet && wet > 0) MakeSeaFloor(level, w, h);
        return new Planet(w, h, level, mountains);
    }

    static void MakeSeaFloor(short[] level, int w, int h)
    {
        // How far from land, by going over the map twice, there and back. Twice more because it goes around.
        var away = new float[level.Length];
        for (int i = 0; i < away.Length; i++) away[i] = level[i] > 0 ? 0 : 1e6f;
        void Closer(int at, int x, int y, float far)
        {
            if (y >= 0 && y < h) away[at] = Math.Min(away[at], away[y * w + GameMath.Mod(x, w)] + far);
        }
        for (int round = 0; round < 2; round++)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int at = y * w + x;
                    Closer(at, x - 1, y, 1);
                    Closer(at, x, y - 1, 1);
                    Closer(at, x - 1, y - 1, 1.4f);
                    Closer(at, x + 1, y - 1, 1.4f);
                }
            }
            for (int y = h - 1; y >= 0; y--)
            {
                for (int x = w - 1; x >= 0; x--)
                {
                    int at = y * w + x;
                    Closer(at, x + 1, y, 1);
                    Closer(at, x, y + 1, 1);
                    Closer(at, x + 1, y + 1, 1.4f);
                    Closer(at, x - 1, y + 1, 1.4f);
                }
            }
        }
        for (int i = 0; i < level.Length; i++)
        {
            if (level[i] <= 0) level[i] = (short)-Math.Clamp(away[i] * 30 / w * 16000, 1, 16000);
        }
    }

    /// <summary>A sea that is cut off and small is a lake with fresh water.</summary>
    bool[] FindOceans()
    {
        var result = new bool[level.Length];
        var seen = new bool[level.Length];
        var part = new List<int>();
        for (int first = 0; first < level.Length; first++)
        {
            if (seen[first] || level[first] > 0) continue;
            part.Clear();
            part.Add(first);
            seen[first] = true;
            double size = 0;
            for (int i = 0; i < part.Count; i++)
            {
                int x = part[i] % width, y = part[i] / width;
                size += Math.Sin((y + 0.5) / height * Math.PI);
                void Look(int nx, int ny)
                {
                    if (ny < 0 || ny >= height) return;
                    int next = ny * width + GameMath.Mod(nx, width);
                    if (seen[next] || level[next] > 0) return;
                    seen[next] = true;
                    part.Add(next);
                }
                Look(x - 1, y);
                Look(x + 1, y);
                Look(x, y - 1);
                Look(x, y + 1);
            }
            // The Black Sea is 0.08% of the Earth, and the Caspian Sea a bit less
            if (size * Math.PI / 2 / level.Length < 0.0015) continue;
            foreach (int at in part) result[at] = true;
        }
        return result;
    }

    // ---- With the world ----

    /// <summary>For a new world: keeps the planet in it.</summary>
    public void Store(ISaveGame save, string name)
    {
        save.WorldConfiguration.SetString(NameKey, PlanetPicture.TitleOf(name));
        save.WorldConfiguration.SetDouble(MountainsKey, mountains);
        if (shapes != null) save.WorldConfiguration.SetBool(Globe.RoundKey, true);
        using var to = new MemoryStream();
        using (var zip = new DeflateStream(to, CompressionLevel.Optimal, true))
        using (var write = new BinaryWriter(zip))
        {
            write.Write(shapes != null ? RoundMade : name == PlanetPicture.Earth ? Version : PictureVersion);
            write.Write(width);
            write.Write(height);
            Pack(write, level);
            if (shapes != null)
            {
                shapes.Write(write);
                Pack(write, high?.Levels ?? new short[level.Length]);
                write.Write(ice ?? new byte[level.Length]);
            }
        }
        save.StoreData(DataKey, to.ToArray());
    }

    /// <summary>Only the changes from left to right, and big and small parts apart, which makes the zip a lot smaller.</summary>
    void Pack(BinaryWriter to, short[] map)
    {
        var high = new byte[map.Length];
        var low = new byte[map.Length];
        for (int i = 0; i < map.Length; i++)
        {
            short step = (short)(map[i] - (i % width == 0 ? 0 : map[i - 1]));
            (high[i], low[i]) = ((byte)(step >> 8), (byte)step);
        }
        to.Write(high);
        to.Write(low);
    }

    static byte[] IceOf(MadeLand land) => Array.Exists(land.Ice, one => one > 0) ? Array.ConvertAll(land.Ice, one => (byte)Math.Clamp(one * 10, 0, 255)) : null;

    static short[] Unpack(BinaryReader from, int width, int height)
    {
        var map = new short[width * height];
        byte[] high = new byte[map.Length], low = new byte[map.Length];
        from.BaseStream.ReadExactly(high);
        from.BaseStream.ReadExactly(low);
        for (int i = 0; i < map.Length; i++) map[i] = (short)((short)(high[i] << 8 | low[i]) + (i % width == 0 ? 0 : map[i - 1]));
        return map;
    }

    /// <summary>Looks whether the world that is starting was made from a picture.</summary>
    /// <param name="mapHeight">How high the world is.</param>
    public static void Open(ISaveGame save, int mapHeight)
    {
        Current = null;
        byte[] data = save.WorldConfiguration.HasAttribute(NameKey) ? save.GetData(DataKey) : null;
        if (data == null) return;
        using var read = new BinaryReader(new DeflateStream(new MemoryStream(data), CompressionMode.Decompress));
        byte version = read.ReadByte();
        if (version > RoundMade) throw new InvalidDataException("This planet was made with a newer version of VS Globe.");
        if (version == RoundMade) version = MadeVersion;
        int width = read.ReadInt32(), height = read.ReadInt32();
        var level = Unpack(read, width, height);
        Current = new Planet(width, height, level, save.WorldConfiguration.GetDouble(MountainsKey, GlobeLook.PlanetMountains));
        Current.realHills = version >= 3;
        Current.trueHeights = version >= PictureVersion;
        Current.IsEarth = version == Version;
        Current.OldClimate = Globe.OldClimate;
        Current.ClimateRoom = version >= PictureVersion && mapHeight > 512 && save.WorldConfiguration.GetBool(RealHeights.ConfigKey) ? mapHeight - RealHeights.SeaLevel(mapHeight) : GuiScreenGlobe.RoomIn(mapHeight);
        if (version is >= OldMade and <= MadeVersion)
        {
            Current.shapes = new PlanetShapes(read, Globe.Period) { OldClimate = Globe.OldClimate };
            if (version >= 5)
            {
                Current.high = PlanetWater.From(width, height, Unpack(read, width, height), level);
                Current.ice = new byte[level.Length];
                read.BaseStream.ReadExactly(Current.ice);
                if (!Array.Exists(Current.ice, one => one > 0)) Current.ice = null;
                Current.peaks = version >= 6;
                if (Current.peaks) Current.CaveRoom = GuiScreenGlobe.RoomIn(mapHeight);
                if (Current.peaks) Current.FindWild();
                Current.shapes.DigCaves(Current);
            }
            Current.KeepRiversFresh(Array.ConvertAll(level, one => one == RiverBed));
        }
        if (version >= 2) Current.detail = PlanetDetail.For(Globe.Period, width);
    }

    /// <summary>Starts to use the real heights in this world, if it was made for that.</summary>
    public void UseRealHeights(ISaveGame save, ILogger log)
    {
        if (!save.WorldConfiguration.GetBool(RealHeights.ConfigKey)) return;
        double sea = save.WorldConfiguration.GetDouble(RealHeights.SeaKey);
        Real = new RealHeights(Globe.Period, sea, save, log, realHills);
        if (realHills) realFar = new RealHeights(Globe.Period, sea, save, log, false, true);
    }

    public static void Close()
    {
        Current?.Real?.Dispose();
        Current?.realFar?.Dispose();
        Current = null;
        StoryGround.Clear();
    }

    // ---- What is where ----

    /// <summary>
    /// How high or deep it is, from -1 to 1 with the shore at 0. Around goes from 0 at the left side of the picture to 1, latitude from
    /// 1 at the top to -1.
    /// </summary>
    public double At(double around, double latitude)
    {
        // A soft curve through the pixels around it, so that slopes don't get edges on a big globe
        double x = around * width, y = (1 - latitude) / 2 * height;
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        double fx = x - column, fy = y - row;
        Span<double> across = stackalloc double[] { (1 - fx) * (1 - fx) / 2, 0.5 + fx * (1 - fx), fx * fx / 2 };
        Span<double> down = stackalloc double[] { (1 - fy) * (1 - fy) / 2, 0.5 + fy * (1 - fy), fy * fy / 2 };
        double sum = 0;
        for (int dy = 0; dy < 3; dy++)
        {
            int start = GameMath.Clamp(row + dy - 1, 0, height - 1) * width;
            for (int dx = 0; dx < 3; dx++) sum += level[start + GameMath.Mod(column + dx - 1, width)] * across[dx] * down[dy];
        }
        return sum / 32767;
    }

    /// <summary>Whether there is ocean in the world itself, with the detail that the picture doesn't have.</summary>
    public bool OceanAt(double x, double z)
    {
        if (StoryGround.Part(x, z) > 0.5) return false;
        // How high the world is doesn't matter for where the shore is
        double around = Globe.Around(x, z), latitude = Globe.Latitude(x, z);
        return Shape(ref around, ref latitude, 150) < 0 && IsOcean(around, latitude);
    }

    public bool IsOcean(double around, double latitude)
    {
        int column = (int)Math.Floor(around * width), row = GameMath.Clamp((int)((1 - latitude) / 2 * height), 0, height - 1);
        // Right at the shore the pixel itself can be land
        for (int i = 0; i < 9; i++)
        {
            int y = GameMath.Clamp(row + i / 3 - 1, 0, height - 1);
            if (ocean[y * width + GameMath.Mod(column + i % 3 - 1, width)]) return true;
        }
        return false;
    }

    /// <summary>How many blocks the ground is above the water, or below it. Never 0: at 1 it is just dry.</summary>
    /// <param name="room">Blocks from the sea to the top of the world.</param>
    public double Rise(double at, int room)
    {
        if (at <= 0) return -1.5 - Deepest * Math.Pow(-at, 0.6);
        // Most of a real planet is very low compared to its highest mountain. On the small scale of a globe that would be flat.
        double high = 0.1 + 0.9 * mountains;
        if (shapes != null) high /= 0.1 + 0.9 * GlobeLook.PlanetMountains;
        // The ridges on top need some room too
        if (peaks) high *= 0.9;
        return 1 + Math.Max(10, room - Sky) * high * Math.Pow(at, 0.75);
    }

    /// <summary>Close to the top of the world everything gets lower.</summary>
    double BelowTheSky(double rise, int room)
    {
        double knee = (room - Sky) * (peaks ? 0.88 : 0.75);
        return rise > knee ? knee + (room - 12 - knee) * Math.Tanh((rise - knee) / (room - 12 - knee)) : rise;
    }

    /// <summary>
    /// Mount Everest has to fit below the sky, but when everything is made that much lower, a hill of 100 metres is a bump of 3 blocks.
    /// So wide shapes, like mountain ranges and high plains, get as low as they have to be, and what stands out from the land around it
    /// stays as high as it really is for as long as that fits. In blocks above the water.
    /// </summary>
    double WithRealHills(RealHeights.Land land, double around, double latitude, int room)
    {
        if (land.Here <= 0) return Rise(Real.LevelOf(land.Here), room);
        double region = Math.Max(0, Real.AboveShore(At(around, latitude))), least = Rise(Real.LevelOf(land.Here), room);
        // On a smaller globe hills are narrower, so they have to be lower too, but not as much
        double scale = Math.Min(1, Math.Pow(Globe.Period / GlobeSize.Earth, 0.75)) * (0.1 + 0.9 * mountains) / (0.1 + 0.9 * GlobeLook.PlanetMountains);
        double fits = (room - Sky) / 124.0;
        if (trueHeights) return Math.Min(TrueRise(land, region, least, scale, room), Math.Max(least, 1 + land.Here * scale));
        double Stands(double metres, double most) => most * fits * Math.Tanh(metres * scale / (most * fits));
        // Low land has room for all of its real height, so that a valley can lie as deep below it as it should
        double rise = 0.35 * Rise(Real.LevelOf(region), room) + LowLand * fits * (1 - Math.Exp(-region * scale / (LowLand * fits))) + Stands(land.Wide - region, 22) + Stands(land.Near - land.Wide, 32) + Stands(land.Here - land.Near, 24);
        // Never higher above the sea than it really is, so that the coast is where it should be
        double most = Math.Max(least, 1 + land.Here * scale);
        // Softly, or the bottom of a deep valley would be as flat as a table
        double bottom = 1 + (least - 1) * 0.5, above = (rise - bottom) / Soft;
        rise = bottom + (above > 30 ? above : Math.Log(1 + Math.Exp(above))) * Soft;
        return Math.Min(rise, most);
    }

    /// <summary>
    /// The same for newer worlds, which are higher: everything keeps its real height up to half of the room it has, and only what is
    /// higher than that gets squeezed.
    /// </summary>
    double TrueRise(RealHeights.Land land, double region, double least, double scale, int room)
    {
        double fits = (room - Sky) / 270.0;
        double Stands(double metres, double most)
        {
            double size = Math.Abs(metres) * scale, half = most * fits / 2;
            return Math.Sign(metres) * (size <= half ? size : half + half * Math.Tanh((size - half) / half));
        }
        double rise = 0.35 * Rise(Real.LevelOf(region), room) + Stands(region, room > TallWorld.Usual ? 70 : 45) + Stands(land.Wide - region, 60) + Stands(land.Near - land.Wide, 80) + Stands(land.Here - land.Near, 60);
        double bottom = 1 + (least - 1) * 0.5, above = (rise - bottom) / Soft;
        return bottom + (above > 30 ? above : Math.Log(1 + Math.Exp(above))) * Soft;
    }

    /// <summary>
    /// The game makes it 16 degrees colder and a lot wetter for every 100 blocks up. That suits its own mountains, but here a hill of 100
    /// blocks is a real hill of 100 metres, and Wales would be a glacier. This gives the climate map what it takes to have the real
    /// climate on the ground. Mountains that were squeezed still get the cold of their real height.
    /// </summary>
    public void ClimateOnTheGround(double x, double z, ref int temperature, ref double wet)
    {
        if (!trueHeights || this.Real == null) return;
        double around = Globe.Around(x, z), latitude = Globe.Latitude(x, z), placeAround = around, placeLatitude = latitude;
        double rise = Shape(ref around, ref latitude, ClimateRoom);
        if (rise <= 1) return;
        var land = (Roughly ? realFar : this.Real).Around(placeAround, placeLatitude, out double part);
        double metres = GameMath.Lerp(Math.Max(0, this.Real.AboveShore(At(placeAround, placeLatitude))), Math.Max(0, land.Here), part);
        // The numbers of the game: 4.25 for each degree, and what it takes off for each block
        temperature = GameMath.Clamp((int)Math.Round(temperature + rise * TallWorld.Cooling / 1.5 - metres * (IsEarth ? EarthClimate.Lapse : 0.0065) * 4.25), 0, 255);
        // Mountains do get more rain, but not that much more
        wet = Math.Max(0, wet - (rise * TallWorld.Cooling / 2 - Math.Min(25, metres / 30)) / 255);
    }

    void FindWild()
    {
        shapes.OnlyLowSteps = true;
        const float Far = 70;
        double cell = Globe.Period / (double)width;
        var away = new float[level.Length];
        for (int i = 0; i < away.Length; i++) away[i] = level[i] <= 0 || high?.IsWater(i) == true || ice != null && ice[i] > 0 ? 0 : Far;
        void Closer(int at, int x, int y, double more)
        {
            if (y >= 0 && y < height) away[at] = Math.Min(away[at], away[y * width + GameMath.Mod(x, width)] + (float)(more * cell));
        }
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Closer(y * width + x, x - 1, y, 1);
                Closer(y * width + x, x, y - 1, 1);
                Closer(y * width + x, x - 1, y - 1, 1.4);
                Closer(y * width + x, x + 1, y - 1, 1.4);
            }
        }
        for (int y = height - 1; y >= 0; y--)
        {
            for (int x = width - 1; x >= 0; x--)
            {
                Closer(y * width + x, x + 1, y, 1);
                Closer(y * width + x, x, y + 1, 1);
                Closer(y * width + x, x + 1, y + 1, 1.4);
                Closer(y * width + x, x - 1, y + 1, 1.4);
            }
        }
        wild = Array.ConvertAll(away, one => (byte)(255 * GameMath.Clamp((one - 10) / (Far - 10), 0, 1)));
    }

    double WildAt(double around, double latitude)
    {
        double x = around * width - 0.5, y = GameMath.Clamp((1 - latitude) / 2 * height - 0.5, 0, height - 1);
        int left = (int)Math.Floor(x), top = (int)y, below = Math.Min(top + 1, height - 1) * width, right = GameMath.Mod(left + 1, width);
        double fx = x - left, fy = y - top;
        left = GameMath.Mod(left, width);
        top *= width;
        return ((wild[top + left] * (1 - fx) + wild[top + right] * fx) * (1 - fy) + (wild[below + left] * (1 - fx) + wild[below + right] * fx) * fy) / 255;
    }

    /// <summary>How steep the ground is there, in blocks for each block.</summary>
    double SteepAt(double around, double latitude, int room)
    {
        const double Apart = 1.5;
        double High(double east, double north)
        {
            double a = around + east / (Globe.Period * Math.Max(0.1, Math.Cos(latitude * Math.PI / 2))), l = latitude + north / (Globe.Period / 4.0);
            a -= Math.Floor(a);
            return Shape(ref a, ref l, room);
        }
        double dx = High(Apart, 0) - High(-Apart, 0), dz = High(0, Apart) - High(0, -Apart);
        return Math.Sqrt(dx * dx + dz * dz) / (2 * Apart);
    }

    /// <summary>
    /// Set on a thread that only wants to know roughly what is far away. It gets real heights with fewer details, and never decides that a
    /// place has none.
    /// </summary>
    [ThreadStatic] internal static bool Roughly;
    /// <summary>The real heights with fewer details, for land that is far away. A few of its tiles reach to the horizon.</summary>
    RealHeights realFar;
    /// <summary>In blocks from the sea to the top of the world that is running.</summary>
    internal int ClimateRoom { get; private set; } = 146;

    /// <summary>The ground without the game's own hills. The place becomes the one in the picture that it was taken from.</summary>
    double Shape(ref double around, ref double latitude, int room)
    {
        double part = 0, real = 0;
        var Real = Roughly ? realFar : this.Real;
        if (Real != null && realHills)
        {
            var land = Real.Around(around, latitude, out part);
            if (part > 0) real = BelowTheSky(WithRealHills(land, around, latitude, room), room);
        }
        else if (Real != null)
        {
            real = Real.At(around, latitude, out part);
            if (part > 0) real = BelowTheSky(Rise(real, room), room);
        }
        if (part >= 1) return real;
        double rough = detail?.Rough(around, latitude) ?? 0, placeAround = around, placeLatitude = latitude;
        detail?.Shift(ref around, ref latitude);
        if (detail == null) shapes?.Bend(ref around, ref latitude);
        double rise = Rise(At(around, latitude), room);
        // Mountains get real slopes, and low land stays low
        if (rise > 0 && rough != 0) rise = BelowTheSky(1 + (rise - 1) * (1 + rough) + (realHills ? rough * 12 * Math.Clamp((rise - 1) / 8, 0, 1) : 0), room);
        else if (shapes != null) rise = BelowTheSky(rise, room);
        if (shapes != null)
        {
            if (peaks && rise > 0) rise = shapes.Peaks(placeAround, placeLatitude, rise, room, WildAt(around, latitude));
            // The steps of a canyon make high land a bit higher still
            double done = shapes.Finish(this, placeAround, placeLatitude, rise, room), most = room - 30;
            return done > most ? most + 16 * Math.Tanh((done - most) / 16) : done;
        }
        if (part <= 0) return rise;
        rise = GameMath.Lerp(rise, real, part);
        return rise < 0 ? Math.Min(rise, -1.5) : Math.Max(rise, 1);
    }

    /// <summary>The ground there, with some of the game's own hills on it.</summary>
    /// <param name="usual">How far the game's own land would be above the sea.</param>
    /// <param name="calm">0 where the game's own hills have to stay away, 1 where they are welcome.</param>
    public double Ground(double x, double z, double usual, double calm, int room, out bool salt)
    {
        if (TallWorld.MakesLand) usual = 9 + (calm > 0 ? 40 * TallWorld.Hills(Globe.Around(x, z), Globe.Latitude(x, z)) : 0);
        double own = OwnGround(x, z, usual, calm, room, out salt), story = StoryGround.Part(x, z);
        if (story <= 0) return own;
        // The game made its land for a building there
        double ground = GameMath.Lerp(own, TallWorld.MakesLand ? 7 + (usual - 9) / 10 : Math.Max(1, usual + 1), story);
        if (ground < 0) return Math.Min(ground, -1.5);
        salt = false;
        return Math.Max(1, ground);
    }

    double OwnGround(double x, double z, double usual, double calm, int room, out bool salt)
    {
        double around = Globe.Around(x, z), latitude = Globe.Latitude(x, z), rise = Shape(ref around, ref latitude, room);
        salt = rise < 0 && IsOcean(around, latitude);
        if (rise < 0) return rise;
        // The coast stays where the picture has it
        double hills = Math.Tanh((usual - 9) / 40) * (5 + 9 * Math.Min(1, rise / 40)) * (0.4 + 0.8 * mountains) * GameMath.Clamp((rise - 1) / 12, 0, 1);
        if (shapes != null) hills *= shapes.Rough(Globe.Around(x, z), Globe.Latitude(x, z));
        return Math.Max(1, rise + hills * calm);
    }

    // ---- Ice and caves ----

    /// <summary>In blocks: how thick the ice of a glacier is there. 0 without.</summary>
    public double IceAt(double x, double z) => ice == null || StoryGround.Part(x, z) > 0 ? 0 : IceAtPlace(Globe.Around(x, z), Globe.Latitude(x, z));

    public double IceAtPlace(double around, double latitude)
    {
        if (ice == null) return 0;
        shapes.Bend(ref around, ref latitude);
        double x = around * width - 0.5, y = GameMath.Clamp((1 - latitude) / 2 * height - 0.5, 0, height - 1);
        int left = (int)Math.Floor(x), top = (int)y, below = Math.Min(top + 1, height - 1) * width, right = GameMath.Mod(left + 1, width);
        double fx = x - left, fy = y - top;
        left = GameMath.Mod(left, width);
        top *= width;
        double thick = ((ice[top + left] * (1 - fx) + ice[top + right] * fx) * (1 - fy) + (ice[below + left] * (1 - fx) + ice[below + right] * fx) * fy) / 10;
        return thick < 0.7 ? 0 : thick;
    }

    /// <summary>The big caves, or null.</summary>
    public BigCaves Caves => shapes?.Caves;

    // ---- Water above the sea ----

    public bool HasHighWater => high != null;

    /// <summary>In blocks above the water, for a number from the map.</summary>
    public double OfLevelTest(short one, int room) => OfLevel(one, room);
    internal double OfLevel(short one, int room) => BelowTheSky(Rise(one / 32767.0, room), room);

    /// <summary>What a place has to do with lakes and rivers above the sea.</summary>
    public PlanetWater.Spot WaterAt(double x, double z, int room) => high == null || StoryGround.Part(x, z) > 0 ? default : WaterAtPlace(Globe.Around(x, z), Globe.Latitude(x, z), room);

    public PlanetWater.Spot WaterAtPlace(double around, double latitude, int room)
    {
        if (high == null) return default;
        if (shapes.CraterLake(this, around, latitude, room, out var lake)) return lake;
        shapes.Bend(ref around, ref latitude);
        return high.At(this, around, latitude, room);
    }

    /// <summary>From 0 to 1, for a picture of the planet.</summary>
    public double HighWaterPart(double around, double latitude) => high?.Part(around, latitude) ?? 0;

    /// <summary>Whether there can be any within about 40 blocks.</summary>
    public bool HighWaterNear(double x, double z) => high.Near(Globe.Around(x, z), Globe.Latitude(x, z), 40.0 / Globe.Period) || shapes.VolcanoNear(Globe.Around(x, z), Globe.Latitude(x, z), 40);

    /// <summary>
    /// From dry to wet, 0 to 1. A real planet has rain forests at the equator and deserts a bit further away, so on one from a picture
    /// chance only decides a part of it.
    /// </summary>
    /// <param name="chance">What it would be otherwise.</param>
    /// <param name="damp">On the mod's own land: from 0 behind mountains to 1 where the wind comes from the sea. Below 0 when it isn't known.</param>
    public static double Rain(double latitude, double chance, double damp = -1, bool old = false)
    {
        // Pictures know nothing about the wind, so they need the clear belts
        var RainAt = old || damp < 0 ? ClearBelts : SoftBelts;
        double degrees = Math.Abs(latitude) * 90;
        int i = 1;
        while (degrees > RainAt[i].Degrees && i < RainAt.Length - 1) i++;
        var (low, high) = (RainAt[i - 1], RainAt[i]);
        double usual = GameMath.Lerp(low.Rain, high.Rain, GameMath.Clamp((degrees - low.Degrees) / (high.Degrees - low.Degrees), 0, 1));
        return GameMath.Clamp(usual + (chance - 0.5) * (damp < 0 ? 0.5 : old ? 0.25 : 0.3) + (damp < 0 ? 0 : (damp - 0.3) * 0.75), 0, 1);
    }

    /// <summary>The same for a place on this planet.</summary>
    public double RainAtPlace(double around, double latitude, double chance) => IsEarth ? EarthClimate.Rain(around, latitude, chance) : Rain(latitude, chance, shapes?.Damp(around, latitude) ?? -1, OldClimate);

    /// <summary>What is special about the ground there, or None.</summary>
    public PlanetShapes.Rock RockAt(double x, double z, double rise, int room, out double lava)
    {
        lava = 0;
        return StoryGround.Part(x, z) > 0 ? PlanetShapes.Rock.Usual : RockAtPlace(Globe.Around(x, z), Globe.Latitude(x, z), rise, room, out lava);
    }

    public PlanetShapes.Rock RockAtPlace(double around, double latitude, double rise, int room, out double lava)
    {
        lava = 0;
        return shapes == null ? PlanetShapes.Rock.Usual : IceAtPlace(around, latitude) > 0 ? shapes.OnIce(around, latitude) : shapes.RockAt(this, around, latitude, rise, room, out lava) is var rock && rock == PlanetShapes.Rock.Usual && peaks && shapes.IsHigh(rise, room) ? shapes.OnPeak(around, latitude, rise, SteepAt(around, latitude, room)) : rock;
    }

    /// <summary>Whether it is in the crater of a volcano, or on its edge.</summary>
    public bool InCrater(double x, double z) => StoryGround.Part(x, z) <= 0 && (shapes?.InCrater(Globe.Around(x, z), Globe.Latitude(x, z)) ?? false);

    /// <summary>Whether it is on a volcano with lava in it.</summary>
    public bool TooHot(double x, double z, double more) => shapes?.TooHot(Globe.Around(x, z), Globe.Latitude(x, z), more) ?? false;

    /// <summary>Whether this is the mod's own land.</summary>
    public bool IsMade => shapes != null;

    /// <summary>From 0 to 1, for hot springs.</summary>
    public double HeatAt(double x, double z) => shapes?.HeatAt(Globe.Around(x, z), Globe.Latitude(x, z)) ?? 0;

    /// <summary>The ground before volcanoes and such, for <see cref="PlanetShapes"/>.</summary>
    internal double Smooth(double around, double latitude, int room)
    {
        detail?.Shift(ref around, ref latitude);
        return BelowTheSky(Rise(At(around, latitude), room), room);
    }

    static readonly (double Degrees, double Rain)[] ClearBelts = { (0, 0.85), (10, 0.7), (18, 0.25), (24, 0.12), (30, 0.2), (40, 0.5), (52, 0.62), (70, 0.42), (90, 0.25) };
    static readonly (double Degrees, double Rain)[] SoftBelts = { (0, 0.64), (8, 0.58), (17, 0.45), (25, 0.36), (32, 0.4), (41, 0.5), (52, 0.54), (70, 0.44), (90, 0.3) };

    /// <summary>The closest dry place to where someone would like to start.</summary>
    public (double Around, double Latitude) LandNear(double around, double latitude)
    {
        double best = double.MaxValue;
        var result = (around, latitude);
        for (int row = 0; row < height; row += 2)
        {
            double there = 1 - 2 * (row + 0.5) / height, narrow = Math.Cos(there * Math.PI / 2);
            if (Math.Abs(there) > Globe.LidLatitude - 0.08) continue;
            for (int column = 0; column < width; column += 2)
            {
                double x = (column + 0.5) / width, dx = Math.Abs(x - around), dy = (there - latitude) / 4;
                dx = Math.Min(dx, 1 - dx) * narrow;
                double far = dx * dx + dy * dy;
                // Not on a tiny island, and not on a mountain
                if (far >= best || level[row * width + column] <= 0 || !Roomy(column, row)) continue;
                best = far;
                result = (x, there);
            }
        }
        return result;

        bool Roomy(int column, int row)
        {
            for (int dy = -2; dy <= 2; dy += 2)
            {
                for (int dx = -2; dx <= 2; dx += 2)
                {
                    if (level[GameMath.Clamp(row + dy, 0, height - 1) * width + GameMath.Mod(column + dx, width)] is var here && (here <= 0 || here > (trueHeights ? 2000 : 16000))) return false;
                }
            }
            return true;
        }
    }
}

/// <summary>Tells the game where the oceans are, for everything that lives or grows there.</summary>
public class PlanetOceans : MapLayerBase
{
    readonly Planet planet;

    public PlanetOceans(Planet planet) : base(0) => this.planet = planet;

    public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        var result = new int[sizeX * sizeZ];
        int scale = TerraGenConfig.oceanMapScale;
        for (int i = 0; i < result.Length; i++)
        {
            double x = (xCoord + i % sizeX) * scale, z = (zCoord + i / sizeX) * scale;
            if (planet.OceanAt(x, z)) result[i] = 255;
        }
        return result;
    }
}
