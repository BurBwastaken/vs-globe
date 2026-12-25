using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VSGlobe;

/// <summary>
/// The real heights of the Earth, downloaded for the places where players are. They come in square tiles from the Terrain Tiles on AWS.
/// Only for the Earth that comes with the mod, on a big globe, and only when it was asked for.
/// Where a tile can't be downloaded in time, the map in the mod is used there, and that stays so in this world: the land next to it
/// was already made to fit. At the edge of such a tile the real heights go over into the map.
/// </summary>
public sealed class RealHeights : IDisposable
{
    /// <summary>In the settings of a world: whether to do this, and which real height is the shore, in metres.</summary>
    public const string ConfigKey = "vsglobeRealHeights", SeaKey = "vsglobeRealSea";
    const string DataKey = "vsglobeRealTiles";
    /// <summary>On a smaller globe the map in the mod is just as good.</summary>
    public const int SmallestAround = 40960;
    /// <summary>What black and white mean in planets/earth.png, in metres. See planets/make_earth.py, which prints them.</summary>
    public const double Lowest = -10416, Highest = 6429;

    /// <summary>From this size on there is room between the mountains to have them higher than the game's own list of heights goes.</summary>
    const int Huge = 10_000_000;
    /// <summary>How high a world with real heights is, unless a lower one than usual was asked for.</summary>
    public static int WorldHeight(int asked, int around) => asked < 256 ? asked : Math.Max(asked, around >= Huge ? 1024 : 512);
    /// <summary>In a world that is higher than 512 blocks the sea stays where it is in one of 512, and all that is added goes to the mountains.</summary>
    public static int SeaLevel(int height) => height <= 512 ? height - GuiScreenGlobe.RoomIn(height) : 512 - GuiScreenGlobe.RoomIn(512);
    /// <summary>Whether a new globe gets them.</summary>
    public static bool Suits(GlobeLook look, int around) => look.RealHeights && look.Picture == PlanetPicture.Earth && around >= SmallestAround;

    const int Side = 256, MostInMemory = 300;
    /// <summary>More zoom only has smoother pictures of the same measurements for most of the world.</summary>
    const int MostZoom = 12;
    /// <summary>Part of a tile over which it goes over into one that is missing.</summary>
    const double Band = 0.15;
    /// <summary>In milliseconds: how long land waits for its heights, and how long not to try again when that didn't work.</summary>
    const int Patience = 8000, Offline = 20000;
    /// <summary>How far the averages of <see cref="Land"/> look, in tiles: one and a half of the widest squares.</summary>
    const double Reach = 0.4;
    /// <summary>A tile keeps thirds of a metre.</summary>
    const double Parts = 3;

    /// <summary>For tests: where the tiles come from.</summary>
    public static string Source { get; set; } = "https://s3.amazonaws.com/elevation-tiles-prod/terrarium/";
    public static string Folder { get; set; } = Path.Combine(GamePaths.DataPath, "ModData", "vsglobe", "heights");

    sealed class Tile
    {
        public short[] Heights;
        /// <summary>The averages of squares with 8 and with 64 heights to a side.</summary>
        public float[] Wide, Widest;
        public long Used;
    }

    readonly int zoom, tiles;
    /// <summary>For land far away: one height where the usual ones have 8 x 8.</summary>
    readonly bool far;
    readonly double sea;
    readonly bool mend;
    readonly ILogger log;
    readonly ConcurrentDictionary<int, Tile> memory = new();
    readonly ConcurrentDictionary<int, Task<Tile>> coming = new();
    /// <summary>For each tile that land was made with: whether it had its real heights.</summary>
    readonly ConcurrentDictionary<int, Lazy<bool>> decided = new();
    /// <summary>Tiles that were there when land was made with them, but not any more.</summary>
    readonly ConcurrentDictionary<int, bool> lost = new();
    readonly HttpClient web = new() { Timeout = TimeSpan.FromSeconds(15) };
    readonly SemaphoreSlim few = new(8);
    readonly CancellationTokenSource end = new();
    long offlineUntil;
    bool told;

    /// <summary>For tests.</summary>
    public int Downloaded, FromDisk;
    public int Real => decided.Values.Count(one => one.IsValueCreated && one.Value);
    public int Missing => decided.Values.Count(one => one.IsValueCreated && !one.Value);
    public int Zoom => zoom;

    /// <param name="mend">Whether to take out the steps between measurements. Worlds that were made with them have to keep them.</param>
    public RealHeights(int around, double sea, ISaveGame save, ILogger log, bool mend = false, bool far = false)
    {
        this.far = far;
        this.mend = mend;
        this.sea = sea;
        this.log = log;
        // About one height for every 5 to 10 blocks. Closer together, the steps between them would show
        zoom = GameMath.Clamp((int)Math.Round(Math.Log2(around / (double)Side / 6)), 4, MostZoom);
        if (far) zoom = Math.Max(3, zoom - 3);
        tiles = 1 << zoom;
        if (far) return;
        if (save.GetData(DataKey) is not { Length: > 0 } data) return;
        using var read = new BinaryReader(new MemoryStream(data));
        if (read.ReadByte() != zoom) return;
        for (int left = read.ReadInt32(); left > 0; left--)
        {
            int tile = read.ReadInt32();
            bool real = read.ReadBoolean();
            // Not Lazy<bool>(real), which means something else
            var answer = decided[tile] = new Lazy<bool>(() => real);
            _ = answer.Value;
        }
    }

    public void Save(ISaveGame save)
    {
        var known = decided.Where(one => one.Value.IsValueCreated).ToArray();
        using var to = new MemoryStream();
        using var write = new BinaryWriter(to);
        write.Write((byte)zoom);
        write.Write(known.Length);
        foreach (var (tile, real) in known)
        {
            write.Write(tile);
            write.Write(real.Value);
        }
        save.StoreData(DataKey, to.ToArray());
    }

    public void Dispose()
    {
        end.Cancel();
        web.Dispose();
    }

    // ---- What is where ----

    (double X, double Y) OnMap(double around, double latitude)
    {
        double up = GameMath.Clamp(latitude, -0.945, 0.945) * Math.PI / 2;
        return ((around - Math.Floor(around)) * tiles, (1 - Math.Asinh(Math.Tan(up)) / Math.PI) / 2 * tiles);
    }

    /// <summary>
    /// How much the real heights count at a place, before looking whether they can be downloaded. The tiles end near the poles, and
    /// have the rock below the ice of Greenland and Antarctica.
    /// </summary>
    static double Allowed(double around, double latitude)
    {
        double north = latitude * 90, east = around * 360 - 180;
        double part = Math.Min(83 - north, north + 59);
        // Greenland, but not Iceland
        if (north > 57) part = Math.Min(part, Math.Min(Outside(-75, -11, 67.5), Outside(-75, -27, 58.5)));
        return Smooth(part);

        double Outside(double west, double eastEnd, double south) => Math.Max(Math.Max(west - east, east - eastEnd), south - north);
    }

    static double Smooth(double part)
    {
        part = GameMath.Clamp(part, 0, 1);
        return part * part * (3 - 2 * part);
    }

    static double AwayFrom(double at, int tile) => Math.Max(0, Math.Max(tile - at, at - tile - 1));

    int Key(int x, int y) => y * tiles + GameMath.Mod(x, tiles);

    /// <summary>
    /// The real height there, on the scale of <see cref="Planet.At"/>. Waits for it when it has to be downloaded first. The part says
    /// how much it counts, 0 where it isn't known.
    /// </summary>
    public double At(double around, double latitude, out double part)
    {
        part = Allowed(around, latitude);
        if (part <= 0) return 0;
        var (x, y) = OnMap(around, latitude);
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                double far = Math.Max(AwayFrom(x, column + dx), AwayFrom(y, row + dy));
                if (far >= Band || row + dy < 0 || row + dy >= tiles || IsReal(Key(column + dx, row + dy))) continue;
                part *= Smooth(far / Band);
                if (part <= 0) return 0;
            }
        }
        double metres = Metres(x * Side, y * Side, column, row, ref part);
        return Level(metres);
    }

    /// <summary>What the land is like at a place, in metres above the shore: the ground itself, and the average around it.</summary>
    public readonly record struct Land(double Here, double Near, double Wide);

    /// <summary>The same as <see cref="At"/> with what is around it, which says whether this is a hill or a valley.</summary>
    public Land Around(double around, double latitude, out double part)
    {
        // The ground and the climate of a place are asked for one after the other
        if (last.Of == this && last.Around == around && last.Latitude == latitude)
        {
            part = last.Part;
            return last.Land;
        }
        var land = Find(around, latitude, out part);
        last = (this, around, latitude, land, part);
        return land;
    }

    [ThreadStatic] static (RealHeights Of, double Around, double Latitude, Land Land, double Part) last;

    Land Find(double around, double latitude, out double part)
    {
        part = Allowed(around, latitude);
        if (part <= 0) return default;
        var (x, y) = OnMap(around, latitude);
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                double off = Math.Max(AwayFrom(x, column + dx), AwayFrom(y, row + dy));
                // All that the averages need has to be known by now, or land that is made later wouldn't fit
                if (off >= Reach || row + dy < 0 || row + dy >= tiles || IsReal(Key(column + dx, row + dy)) || off >= Band) continue;
                part *= Smooth(off / Band);
            }
        }
        if (part <= 0) return default;
        double here = Metres(x * Side, y * Side, column, row, ref part);
        // Its own dots are as big as the small squares of the usual ones
        if (far && part > 0) return new Land(here - sea, here - sea, Average(x, y, 32, tile => tile.Wide) - sea);
        return part <= 0 ? default : new Land(here - sea, Average(x, y, 32, tile => tile.Wide) - sea, Average(x, y, 4, tile => tile.Widest) - sea);
    }

    /// <summary>In metres above the shore, for a height on the scale of <see cref="Planet.At"/>.</summary>
    public double AboveShore(double level) => level * (level > 0 ? Highest - sea : sea - Lowest);
    public double LevelOf(double aboveShore) => Level(aboveShore + sea);

    double Average(double x, double y, int side, System.Func<Tile, float[]> squares)
    {
        x *= side;
        y *= side;
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        double fx = x - column, fy = y - row, sum = 0, count = 0;
        Span<double> across = stackalloc double[] { (1 - fx) * (1 - fx) / 2, 0.5 + fx * (1 - fx), fx * fx / 2 };
        Span<double> down = stackalloc double[] { (1 - fy) * (1 - fy) / 2, 0.5 + fy * (1 - fy), fy * fy / 2 };
        int lastTile = -1;
        float[] known = null;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int px = column + dx, py = row + dy;
                if (py < 0 || py >= side * tiles) continue;
                int tile = Key((int)Math.Floor(px / (double)side), py / side);
                if (tile != lastTile) (lastTile, known) = (tile, TileOf(tile) is { } found ? squares(found) : null);
                if (known == null) continue;
                double weight = across[dx + 1] * down[dy + 1];
                sum += known[py % side * side + GameMath.Mod(px, side)] * weight;
                count += weight;
            }
        }
        return sum / count;
    }

    /// <summary>
    /// The tiles are put together from many measurements. Where two of them meet there is often a step of some metres, in a straight
    /// line from north to south or from west to east. That would be a wall in the landscape, so it becomes a gentle slope.
    /// </summary>
    /// <param name="next">From one line to the next, and along a line.</param>
    static void Mend(short[] heights, int next, int along)
    {
        const int slope = 4, about = 12;
        int At(int line, int i) => line * next + i * along;
        // How much more it goes up or down there than two lines before and after it. Real cliffs are not that straight
        var steps = new double[Side];
        for (int line = 2; line < Side - 3; line++)
        {
            for (int i = 0; i < Side; i++)
            {
                int Up(int from) => heights[At(from + 1, i)] - heights[At(from, i)];
                steps[line] += Math.Abs(Up(line) - (Up(line - 2) + Up(line + 2)) / 2.0) / (Side * Parts);
            }
        }
        var near = new List<double>();
        var found = new List<int>();
        for (int line = 4; line < Side - 5; line++)
        {
            if (steps[line] < 0.7) continue;
            near.Clear();
            bool most = true;
            for (int other = Math.Max(2, line - about); other <= Math.Min(Side - 4, line + about); other++)
            {
                if (Math.Abs(other - line) > 2) near.Add(steps[other]);
                if (Math.Abs(other - line) <= slope && steps[other] > steps[line]) most = false;
            }
            near.Sort();
            if (most && steps[line] > 2.2 * Math.Max(0.25, near[near.Count / 2])) found.Add(line);
        }
        foreach (int line in found)
        {
            // A smooth curve from a bit before it to a bit after it
            int from = line - slope, to = Math.Min(Side - 1, line + 1 + slope), wide = to - from;
            for (int i = 0; i < Side; i++)
            {
                double low = heights[At(from, i)], high = heights[At(to, i)];
                double before = from > 0 ? (low - heights[At(from - 1, i)]) * wide : 0, after = to < Side - 1 ? (heights[At(to + 1, i)] - high) * wide : 0;
                for (int at = 1; at < wide; at++)
                {
                    double t = at / (double)wide, t2 = t * t, t3 = t2 * t;
                    heights[At(from + at, i)] = (short)Math.Round(low * (2 * t3 - 3 * t2 + 1) + before * (t3 - 2 * t2 + t) + high * (3 * t2 - 2 * t3) + after * (t3 - t2));
                }
            }
        }
    }

    static float[] Squares(short[] heights, int side)
    {
        var result = new float[side * side];
        int each = Side / side;
        for (int i = 0; i < heights.Length; i++) result[i / Side / each * side + i % Side / each] += heights[i];
        for (int i = 0; i < result.Length; i++) result[i] /= (float)(each * each * Parts);
        return result;
    }

    double Level(double metres) => metres > sea ? (metres - sea) / (Highest - sea) : (metres - sea) / (sea - Lowest);

    /// <summary>A soft curve through the heights around a place.</summary>
    double Metres(double x, double y, int ownColumn, int ownRow, ref double part)
    {
        int column = (int)Math.Floor(x), row = (int)Math.Floor(y);
        double fx = x - column, fy = y - row;
        Span<double> across = stackalloc double[] { (1 - fx) * (1 - fx) / 2, 0.5 + fx * (1 - fx), fx * fx / 2 };
        Span<double> down = stackalloc double[] { (1 - fy) * (1 - fy) / 2, 0.5 + fy * (1 - fy), fy * fy / 2 };
        double sum = 0, count = 0;
        var own = HeightsOf(Key(ownColumn, ownRow));
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int px = column + dx, py = row + dy, tx = px >> 8, ty = py >> 8;
                var heights = tx == ownColumn && ty == ownRow ? own : ty < 0 || ty >= tiles ? null : HeightsOf(Key(tx, ty));
                if (heights == null) continue;
                double weight = across[dx + 1] * down[dy + 1];
                sum += heights[(py & 255) * Side + (px & 255)] * weight;
                count += weight;
            }
        }
        if (count > 0) return sum / count / Parts;
        part = 0;
        return 0;
    }

    // ---- Which tiles there are ----

    /// <summary>Whether land has, or gets, its real heights there. What was once said about a tile stays so.</summary>
    bool IsReal(int tile)
    {
        var answer = decided.GetOrAdd(tile, wanted => new Lazy<bool>(() => Wait(wanted) != null));
        return answer.Value && HeightsOf(tile) != null;
    }

    short[] HeightsOf(int tile) => TileOf(tile)?.Heights;

    Tile TileOf(int tile)
    {
        if (memory.TryGetValue(tile, out var known))
        {
            known.Used = Environment.TickCount64;
            return known;
        }
        if (lost.ContainsKey(tile) || !decided.TryGetValue(tile, out var answer) || !answer.IsValueCreated || !answer.Value) return null;
        var heights = Wait(tile);
        if (heights == null && lost.TryAdd(tile, true))
            log.Warning("[vsglobe] The real heights of a place where you have been before can't be downloaded again now, so there can be a step in new land there.");
        return heights;
    }

    Tile Wait(int tile)
    {
        var task = Start(tile);
        try
        {
            if (task.Wait(Patience)) return task.Result;
            GiveUp("it took too long");
        }
        catch (AggregateException) { }
        return null;
    }

    void GiveUp(string why)
    {
        Volatile.Write(ref offlineUntil, Environment.TickCount64 + Offline);
        if (told || end.IsCancellationRequested) return;
        told = true;
        log.Warning("[vsglobe] Can't download the real heights ({0}). New land follows the map that comes with the mod until it works again.", why);
    }

    /// <summary>Begins to get a tile, unless it is there or on its way.</summary>
    Task<Tile> Start(int tile)
    {
        if (memory.TryGetValue(tile, out var known)) return Task.FromResult(known);
        return coming.GetOrAdd(tile, wanted => Task.Run(async () =>
        {
            try
            {
                var heights = await Get(wanted);
                if (heights == null) return null;
                if (mend)
                {
                    Mend(heights, Side, 1);
                    Mend(heights, 1, Side);
                }
                var tile = new Tile { Heights = heights, Wide = Squares(heights, 32), Widest = Squares(heights, 4), Used = Environment.TickCount64 };
                memory[wanted] = tile;
                Forget();
                return tile;
            }
            finally { coming.TryRemove(wanted, out _); }
        }));
    }

    void Forget()
    {
        if (memory.Count <= MostInMemory) return;
        foreach (var (tile, _) in memory.OrderBy(one => one.Value.Used).Take(MostInMemory / 4).ToArray()) memory.TryRemove(tile, out _);
    }

    async Task<short[]> Get(int tile)
    {
        string name = $"{zoom}/{tile % tiles}/{tile / tiles}.png", file = Path.Combine(Folder, zoom.ToString(), (tile % tiles).ToString(), tile / tiles + ".png");
        try
        {
            if (File.Exists(file) && Read(await File.ReadAllBytesAsync(file, end.Token)) is { } kept)
            {
                Interlocked.Increment(ref FromDisk);
                return kept;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (Environment.TickCount64 < Volatile.Read(ref offlineUntil)) return null;
        await few.WaitAsync(end.Token);
        try
        {
            byte[] data = await web.GetByteArrayAsync(Source + name, end.Token);
            var heights = Read(data);
            if (heights == null)
            {
                GiveUp("what came back is not a map");
                return null;
            }
            Interlocked.Increment(ref Downloaded);
            told = false;
            Keep(file, data);
            return heights;
        }
        // Only this one isn't there
        catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden) { return null; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            GiveUp(e.Message);
            return null;
        }
        finally { few.Release(); }
    }

    void Keep(string file, byte[] data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            // Never half a file under the right name
            string part = file + "." + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllBytes(part, data);
            File.Move(part, file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>In these pictures red counts for 256 metres, green for 1 and blue for a small part of one.</summary>
    static short[] Read(byte[] data)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        if (codec == null || codec.Info.Width != Side || codec.Info.Height != Side) return null;
        using var picture = new SKBitmap(new SKImageInfo(Side, Side, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        if (codec.GetPixels(picture.Info, picture.GetPixels()) != SKCodecResult.Success) return null;
        var pixels = picture.GetPixelSpan();
        var heights = new short[Side * Side];
        for (int i = 0; i < heights.Length; i++)
        {
            double metres = pixels[i * 4] * 256 + pixels[i * 4 + 1] + pixels[i * 4 + 2] / 256.0 - 32768;
            heights[i] = (short)GameMath.Clamp(Math.Round(metres * Parts), short.MinValue, short.MaxValue);
        }
        return heights;
    }

    // ---- In time ----

    /// <summary>Begins to get everything around a place, so that land doesn't have to wait. True when nothing is missing any more.</summary>
    public bool Prepare(double x, double z, double reach)
    {
        bool ready = true;
        double step = Math.Max(16, Globe.Period / (double)tiles / 4);
        int steps = (int)Math.Ceiling(reach / step);
        var seen = new HashSet<int>();
        for (int i = -steps; i <= steps; i++)
        {
            for (int j = -steps; j <= steps; j++)
            {
                double px = x + i * reach / steps, pz = z + j * reach / steps;
                if (px < 0 || pz < 0 || px >= Globe.Width || pz >= Globe.MapLength(Globe.Width, Globe.Length, Globe.Strip)) continue;
                double around = Globe.Around(px, pz), latitude = Globe.Latitude(px, pz);
                if (Allowed(around, latitude) <= 0) continue;
                var (mx, my) = OnMap(around, latitude);
                int column = (int)Math.Floor(mx), row = (int)Math.Floor(my);
                for (int side = 0; side < 9; side++)
                {
                    int tx = column + side % 3 - 1, ty = row + side / 3 - 1;
                    if (ty < 0 || ty >= tiles || Math.Max(AwayFrom(mx, tx), AwayFrom(my, ty)) >= Reach || !seen.Add(Key(tx, ty))) continue;
                    int tile = Key(tx, ty);
                    if (memory.ContainsKey(tile) || lost.ContainsKey(tile) || decided.TryGetValue(tile, out var answer) && answer.IsValueCreated && !answer.Value) continue;
                    // When it can't be downloaded now, waiting doesn't help
                    if (!Start(tile).IsCompleted) ready = false;
                }
            }
        }
        return ready;
    }
}
