using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VSGlobe;

/// <summary>
/// Draws land past the view distance, in bigger and bigger blocks the further away it is: everything you have seen before,
/// and for the rest what the server says it will look like (FarSketch). Colours follow the climate and the season with the game's own rules, and snow comes and goes with the
/// temperature. All of it is kept as the real land of the globe, so it goes on across the border and past the poles.
/// This is the player's side of it.
/// </summary>
public class FarLand : ModSystem, IRenderer
{
    /// <summary>Still being built. Until then it isn't there at all.</summary>
    public static readonly bool Finished = true;
    /// <summary>How far to draw, in blocks. A setting of the player.</summary>
    public static int Wanted = 4096;
    public const int Most = 12000;
    /// <summary>How thick the haze is. 1 is normal, 0 is none.</summary>
    public static float Haze = 1;
    /// <summary>Also land where nobody has been yet. A setting of the player.</summary>
    public static bool Ahead = true;
    /// <summary>In blocks: how far there really is far land now, growing slowly. The curve gets gentler for it. 0 without.</summary>
    public static float Reach { get; private set; }

    /// <summary>From this part of the view distance on, far land is drawn. The game's water fades out from 0.75 on, its land from 0.8.</summary>
    const float Overlap = 0.76f;
    /// <summary>How far each level is used. With a long view the game's own land already ends further away, and the first level goes on from there.</summary>
    float RangeOf(int level) => level switch
    {
        0 => Math.Max(1024, nearEdge * 1.5f),
        1 => Math.Max(2200, nearEdge * 2.4f),
        _ => float.MaxValue,
    };

    /// <summary>In blocks: closer than this, far land has blocks as small as the game's own. Further away you can't see the difference.</summary>
    const int FineUntil = 448;

    sealed class Place
    {
        public long Key;
        public int Level, X, Z;
        public FarSection Section;
        public bool OnDisk, Loading, Unsaved, Changed, Meshing;
        public MeshRef Mesh, Ready;
        public int Highest;
        public long LastUsed;
        public bool Empty;
        /// <summary>So close that it needs blocks as small as the game's own.</summary>
        public bool Fine;
        /// <summary>The climate at its corners, and since which change that is known.</summary>
        public int NorthWest, NorthEast, SouthWest, SouthEast, Climates = -1;
        /// <summary>How many of its pieces are known, also when it isn't in memory, and how many in each quarter: north west, north east, south west, south east.</summary>
        public int Known;
        public readonly int[] Quarters = new int[4];
        /// <summary>Came from the disk. What was made ahead of time then can be from an older version.</summary>
        public bool Old;
        /// <summary>More than 0 while its pieces are still coming in.</summary>
        public int Filling;
        public long ChangedAt;

        public void Count()
        {
            Known = 0;
            Array.Clear(Quarters);
            int side = FarSection.Chunks(Level);
            for (int i = 0; i < side * side; i++)
            {
                if (Section.Pieces[i] == null) continue;
                Known++;
                Quarters[i / side * 2 / side * 2 + i % side * 2 / side]++;
            }
        }
        /// <summary>Seen again while the rest of it was still being read from the disk.</summary>
        public List<(int Index, FarPiece Piece)> Late;
    }

    ICoreClientAPI capi;
    IShaderProgram shader;
    FarStore store;
    readonly Dictionary<long, Place> places = new();
    /// <summary>Only the biggest squares. The others are found through them, because going through all of them in every frame takes long.</summary>
    readonly List<Place> biggestPlaces = new();
    readonly Dictionary<long, int> climate = new(), newClimate = new();
    /// <summary>Goes up with every change of the climate.</summary>
    int climates;
    FarKind[] kinds;
    FarLook[] looks;
    int colorTexture;
    FarLook sea;
    /// <summary>The ice on lakes and cold seas, and how much of the game's water isn't see-through.</summary>
    Shade ice = new(168, 184, 195, 0.58);
    double waterSolid = 0.67;

    /// <summary>Loaded chunk columns to look at, and when.</summary>
    readonly Dictionary<(int, int), long> toRead = new();
    readonly ConcurrentQueue<(int, int, bool)> dirty = new();
    readonly BlockingCollection<Action> work = new(), meshWork = new();
    readonly ConcurrentQueue<Action> done = new();
    readonly List<Thread> threads = new();
    int reading, meshing;
    /// <summary>How many threads turn far land into something to draw.</summary>
    static readonly int Meshers = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
    long lastSave, lastSlow, lastEdge;
    float nearEdge, recentWarmth;
    FarPicture picture;
    /// <summary>On big planets: everything from where far land ends up to the horizon.</summary>
    WideView wide;
    /// <summary>In blocks: up to where something is drawn.</summary>
    float Furthest => Math.Max(Math.Min(Wanted, Globe.Period / 2f), wide.Edge);
    /// <summary>Whether each dot looks at a few places, so that thin things far away don't flicker.</summary>
    public static bool Smooth = true;
    /// <summary>Where the game's own land really ends, and the same but moving smoothly. From there on far land gets what the game's land doesn't have.</summary>
    float ownEnd, airFrom;
    volatile bool ready, stopped;

    /// <summary>Just before the game's own land, which fades out at its end. So it fades into far land and not into the sky.</summary>
    public double RenderOrder => 0.36;
    public int RenderRange => 0;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client && Finished;

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        wide = new WideView(api);
        api.Event.ReloadShader += LoadShader;
        api.Event.LevelFinalize += Begin;
        api.Event.LeaveWorld += End;
        api.Event.ChunkDirty += OnChunkDirty;
        channel = api.Network.RegisterChannel(FarSketch.Channel).RegisterMessageType<SketchRequest>().RegisterMessageType<SketchReply>().SetMessageHandler<SketchReply>(OnSketch);
        api.ChatCommands.GetOrCreate("globe").BeginSubCommand("ahead")
            .WithDescription("Whether far land also shows where you haven't been yet.")
            .WithArgs(api.ChatCommands.Parsers.Bool("on"))
            .HandleWith(args =>
            {
                capi.ModLoader.GetModSystem<Curve>().SetAhead((bool)args[0]);
                return TextCommandResult.Success(Ahead ? "Far land also shows where you haven't been yet." : "From now on far land only shows new places after you have been there.");
            })
            .EndSubCommand();
        api.ChatCommands.GetOrCreate("globe").BeginSubCommand("far")
            .WithDescription("How many blocks away far land is drawn, up to " + Most + ". 0 turns it off.")
            .WithArgs(api.ChatCommands.Parsers.OptionalInt("blocks", -1))
            .HandleWith(OnCommand)
            .EndSubCommand();
    }

    TextCommandResult OnCommand(TextCommandCallingArgs args)
    {
        int blocks = (int)args[0];
        if (blocks >= 0) capi.ModLoader.GetModSystem<Curve>().SetFar(Math.Min(blocks, Most));
        return TextCommandResult.Success((Wanted == 0 ? "Far land is off." : $"Far land is drawn up to {Wanted} blocks away.")
            + (asking > 0 ? " New parts of it are still being made." : "") + " Change the distance with '.globe far 6000' for example.");
    }

    bool LoadShader()
    {
        shader = capi.Shader.NewShaderProgram();
        shader.AssetDomain = "vsglobe";
        capi.Shader.RegisterFileShaderProgram("farland", shader);
        if (shader.Compile()) return true;
        capi.Logger.Warning("[vsglobe] The shader for far land doesn't work here, so there will be none");
        shader = null;
        return true;
    }

    // ---- Start and end ----

    void Begin()
    {
        if (!Globe.Enabled || ready) return;
        try
        {
            var blocks = capi.World.Blocks;
            kinds = new FarKind[blocks.Count];
            looks = new FarLook[blocks.Count];
            for (int i = 0; i < kinds.Length; i++)
            {
                kinds[i] = FarCapture.KindOf(blocks[i]);
                if (kinds[i] != FarKind.None && colorTexture == 0 && (blocks[i].ClimateColorMapResolved ?? blocks[i].SeasonColorMapResolved) is { } colors)
                    colorTexture = capi.BlockTextureAtlas.Positions[colors.BlockAtlasTextureSubId].atlasTextureId;
            }
            looked = new bool[kinds.Length];
            sea = Look(capi.World.GetBlock(new AssetLocation("game:saltwater-still-7"))?.Id ?? 0);
            if (capi.World.GetBlock(new AssetLocation("game:lakeice")) is { } lake && ShadeOf(lake.Textures.Values.FirstOrDefault()) is { Solid: > 0 } shade) ice = shade;
            if (capi.World.GetBlock(new AssetLocation("game:saltwater-still-7")) is { } salt && ShadeOf(salt.Textures.Values.FirstOrDefault()) is { Solid: > 0 } wet) waterSolid = wet.Solid;

            string folder = Path.Combine(GamePaths.DataPath, "ModData", "vsglobe"), error = null;
            Directory.CreateDirectory(folder);
            var opened = new FarStore(capi.Logger);
            if (opened.OpenOrCreate(Path.Combine(folder, "farland-" + string.Concat(capi.World.SavegameIdentifier.Where(c => char.IsLetterOrDigit(c) || c == '-')) + ".db"), ref error, true, true, false))
            {
                store = opened;
                foreach (long key in store.Keys())
                {
                    // 0.5.0 also made empty sea next to the polar islands
                    var place = At(key);
                    if (AnyReal(place.Level, place.X, place.Z)) place.OnDisk = true;
                    else Remove(key);
                }
                foreach (var (key, value) in store.Climate()) climate[key] = value;
                climates++;
            }
            else capi.Logger.Warning("[vsglobe] Far land can't be kept: {0}", error);
        }
        catch (Exception e)
        {
            capi.Logger.Error("[vsglobe] Far land doesn't work here:");
            capi.Logger.Error(e);
            return;
        }
        for (int i = 0; i <= Meshers; i++)
        {
            var from = i == 0 ? work : meshWork;
            var thread = new Thread(() =>
            {
                foreach (var job in from.GetConsumingEnumerable())
                {
                    // The world is closing. Whatever was still waiting isn't needed any more, but what was seen has to be kept
                    if (stopped && !keeping.ContainsKey(job)) continue;
                    try { job(); }
                    catch (Exception e) { capi?.Logger.Warning("[vsglobe] Far land: {0}", e); }
                    keeping.TryRemove(job, out _);
                }
            }) { IsBackground = true, Name = "vsglobe-far" + i, Priority = ThreadPriority.BelowNormal };
            thread.Start();
            threads.Add(thread);
        }
        ready = true;
        wide.Start(name => Look(NumberOf(name)), job => meshWork.Add(job), done.Enqueue);
        SeaMirror.Start(this, capi.Logger);
        capi.Event.RegisterRenderer(this, EnumRenderStage.Opaque, "vsglobe-far");
        capi.Event.RegisterGameTickListener(OnTick, 50);
    }

    void End()
    {
        if (stopped) return;
        stopped = true;
        Reach = 0;
        if (!ready) return;
        ready = false;
        SeaMirror.Start(null, null);
        picture?.Free();
        picture = null;
        capi.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
        while (done.TryDequeue(out var finish)) finish();
        Save();
        work.CompleteAdding();
        meshWork.CompleteAdding();
        foreach (var thread in threads) thread.Join(15000);
        foreach (var place in places.Values) place.Mesh?.Dispose();
        places.Clear();
        biggestPlaces.Clear();
        store?.Dispose();
        store = null;
        wide.Stop();
    }

    public override void Dispose()
    {
        if (capi != null) End();
    }

    // ---- Keys ----

    static long KeyOf(int level, int x, int z) => (long)level << 56 | (long)(uint)z << 28 | (uint)x;

    Place At(long key)
    {
        if (places.TryGetValue(key, out var place)) return place;
        places[key] = place = new Place { Key = key, Level = (int)(key >> 56), Z = (int)(key >> 28) & 0xFFFFFFF, X = (int)key & 0xFFFFFFF };
        if (place.Level == FarSection.Levels - 1) biggestPlaces.Add(place);
        return place;
    }

    void Remove(long key)
    {
        if (places.Remove(key, out var place) && place.Level == FarSection.Levels - 1) biggestPlaces.Remove(place);
    }

    static long PointKey(int x, int z) => (long)z << 32 | (uint)x;

    // ---- Looking at loaded land ----

    void OnChunkDirty(Vec3i coord, IWorldChunk chunk, EnumChunkDirtyReason reason)
    {
        if (ready && Wanted > 0 && coord.Y < capi.World.BlockAccessor.MapSizeY / 32) dirty.Enqueue((coord.X, coord.Z, reason == EnumChunkDirtyReason.MarkedDirty));
    }

    /// <summary>Nobody should lose their game over some hills far away.</summary>
    void Careful(Action job)
    {
        if (broken) return;
        try { job(); }
        catch (Exception e)
        {
            broken = true;
            Reach = 0;
            capi.Logger.Error("[vsglobe] Far land stopped working, so it is off until the world is opened again:");
            capi.Logger.Error(e);
        }
    }
    bool broken;

    /// <summary>When the land up to the horizon has a problem, there is still far land as on smaller planets.</summary>
    void CarefulWide(Action job)
    {
        try { job(); }
        catch (Exception e)
        {
            wide.Stop();
            capi.Logger.Error("[vsglobe] Land up to the horizon stopped working, so from now on it ends where far land does:");
            capi.Logger.Error(e);
        }
    }

    void OnTick(float dt)
    {
        long start = Stopwatch.GetTimestamp();
        Careful(Tick);
        Smoothness.Add("far land looking", Stopwatch.GetTimestamp() - start);
    }

    void Tick()
    {
        if (!ready) return;
        long now = capi.ElapsedMilliseconds;
        while (dirty.TryDequeue(out var column))
        {
            // New land comes in one chunk at a time, and someone who is building isn't done yet
            long due = now + (column.Item3 ? 10000 : 1500);
            if (!toRead.TryGetValue((column.Item1, column.Item2), out long before) || !column.Item3 || before > due) toRead[(column.Item1, column.Item2)] = due;
        }
        if (reading < 24 && toRead.Count > 0)
        {
            var next = new List<(int, int)>();
            foreach (var (column, due) in toRead)
            {
                if (due <= now) next.Add(column);
                if (next.Count >= 12) break;
            }
            foreach (var column in next)
            {
                toRead.Remove(column);
                Look(column.Item1, column.Item2);
            }
        }
        if (now - lastSave > 15000)
        {
            lastSave = now;
            Save();
            Forget();
        }
        if (now - lastEdge > (ClientSettings.ViewDistance > 768 ? 250 : 100))
        {
            FindEdge(Math.Min(0.5f, (now - lastEdge) / 1000f));
            lastEdge = now;
        }
        if (now - lastSlow > 500)
        {
            lastSlow = now;
            LookAround();
        }
        AskAhead(now);
    }

    // ---- Land where nobody has been ----

    IClientNetworkChannel channel;
    /// <summary>Squares of the biggest level that can be in sight, the closest first. Made in the background.</summary>
    volatile List<(int X, int Z, double Distance)> closest;
    bool sorting;
    long lastSort, lastAsked;
    double sortedX, sortedZ;
    int sortedFor;
    /// <summary>The finest level each square was asked for, or has everything of already.</summary>
    readonly Dictionary<long, int> complete = new();
    int asking;
    /// <summary>The server makes them straight from the seed.</summary>
    bool quick;

    /// <summary>All squares of real land that can be in sight from a place, the closest first. Leaves out what the game itself shows.</summary>
    public static List<(int X, int Z, double Distance)> InSight(double cameraX, double cameraZ, double range, double tooClose, int mapLength)
    {
        int size = FarSection.Blocks(FarSection.Levels - 1);
        var found = new List<(double Distance, int X, int Z)>();
        foreach (var (x, z) in Candidates(cameraX, cameraZ, range + 2 * size, mapLength))
        {
            double middleX = (x + 0.5) * size, middleZ = (z + 0.5) * size, nearest = double.MaxValue, furthest = 0;
            foreach (var view in ViewsOf(middleX, middleZ, cameraX, cameraZ, range + size))
            {
                var (atX, atZ) = view.To(middleX, middleZ);
                if (view.Inside(atX, atZ) < -size * 0.75) continue;
                // Measured before it is turned, when its sides are still straight
                (atX, atZ) = view.Step.To(middleX, middleZ);
                var (fromX, fromZ) = view.Swing.From(cameraX, cameraZ);
                double dx = Math.Abs(atX - fromX), dz = Math.Abs(atZ - fromZ);
                double near = Math.Sqrt(Math.Pow(Math.Max(0, dx - size / 2.0), 2) + Math.Pow(Math.Max(0, dz - size / 2.0), 2));
                if (near >= nearest) continue;
                nearest = near;
                furthest = Math.Sqrt(Math.Pow(dx + size / 2.0, 2) + Math.Pow(dz + size / 2.0, 2));
            }
            if (nearest > range || furthest < tooClose) continue;
            if (AnyReal(FarSection.Levels - 1, x, z)) found.Add((nearest, x, z));
        }
        found.Sort();
        return found.ConvertAll(square => (square.X, square.Z, square.Distance));
    }

    /// <summary>
    /// The squares around the camera, and those that some way of looking over a border or a pole brings there. The 1:1 Earth has billions
    /// of squares, so nothing may ever go through all of them.
    /// </summary>
    static HashSet<(int X, int Z)> Candidates(double cameraX, double cameraZ, double range, int mapLength)
    {
        // Within a part of the map all land comes into sight by the same few steps. Which lap is the closest only changes once along the
        // way around, so with some places on the way and both ends there is one for each step
        var steps = new HashSet<(Step, Swing)> { default };
        void From(double x, double z)
        {
            foreach (var view in ViewsOf(x, z, cameraX, cameraZ, range)) steps.Add((view.Step, view.Swing));
        }
        const int places = 16;
        for (int i = 0; i <= places; i++)
        {
            double x = Globe.West + 0.5 + (Globe.Period - 1.0) * i / places;
            foreach (double z in new[] { Globe.North + 0.5, (Globe.North + Globe.South) / 2.0, Globe.South - 0.5 }) From(x, z);
        }
        // Also the copies of the strips next to the borders lie on the map
        foreach (double x in new[] { 0.5, Globe.Width - 0.5 }) From(x, (Globe.North + Globe.South) / 2.0);
        if (Globe.Islands) foreach (bool north in new[] { true, false }) From(Globe.LidWest + Globe.Lid / 2.0, Globe.LidNorth(north) + Globe.Lid / 2.0);
        int size = FarSection.Blocks(FarSection.Levels - 1), wide = (Globe.Width + size - 1) / size, tall = (mapLength + size - 1) / size;
        var squares = new HashSet<(int, int)>();
        foreach (var (step, swing) in steps)
        {
            var (besideX, besideZ) = swing.From(cameraX, cameraZ);
            var (x, z) = step.Back.To(besideX, besideZ);
            int west = (int)Math.Max(0, Math.Floor((x - range) / size)), east = (int)Math.Min(wide - 1, Math.Floor((x + range) / size));
            int north = (int)Math.Max(0, Math.Floor((z - range) / size)), south = (int)Math.Min(tall - 1, Math.Floor((z + range) / size));
            for (int sz = north; sz <= south; sz++) for (int sx = west; sx <= east; sx++) squares.Add((sx, sz));
        }
        return squares;
    }

    static bool AnyReal(int level, int x, int z)
    {
        int side = FarSection.Chunks(level);
        for (int i = 0; i < side * side; i++)
        {
            if (Globe.IsRealChunk(x * side + i % side, z * side + i / side)) return true;
        }
        return false;
    }

    void AskAhead(long now)
    {
        var player = capi.World.Player?.Entity;
        if (!Ahead || Wanted == 0 || player == null || !channel.Connected) return;
        // Before the first picture the camera isn't anywhere yet
        bool placed = Math.Abs(player.CameraPos.X - player.Pos.X) + Math.Abs(player.CameraPos.Z - player.Pos.Z) < 1000;
        double x = placed ? player.CameraPos.X : player.Pos.X, z = placed ? player.CameraPos.Z : player.Pos.Z;
        int range = Math.Min(Wanted, Globe.Period / 2), sight = ClientSettings.ViewDistance, length = capi.World.BlockAccessor.MapSizeZ;
        if (range <= sight * Overlap) return;
        if (!sorting && (closest == null || sortedFor != range || Math.Abs(x - sortedX) + Math.Abs(z - sortedZ) > 256 || now - lastSort > 30000))
        {
            sorting = true;
            (lastSort, sortedX, sortedZ, sortedFor) = (now, x, z, range);
            work.Add(() =>
            {
                long start = Stopwatch.GetTimestamp();
                try
                {
                    closest = InSight(x, z, range, sight * Overlap, length);
                    double took = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (took > 1000) capi.Logger.Warning("[vsglobe] It took {0:0} ms to find out which far land is in sight", took);
                }
                finally { sorting = false; }
            });
        }
        // An answer can get lost when the server is very busy
        if (asking > 0 && now - lastAsked > 60000) asking = 0;
        if (closest == null) return;
        // First everything roughly, so that there are no gaps, and then the details close by
        if (AskFor(now, _ => FarSection.Levels - 1) && quick) AskFor(now, distance => distance < RangeOf(0) + 256 ? 0 : distance < RangeOf(1) + 512 ? 1 : FarSection.Levels - 1);
    }

    /// <summary>False when there is more to ask, but not now.</summary>
    bool AskFor(long now, System.Func<double, int> levelAt)
    {
        int most = quick ? 32 : 2;
        foreach (var (squareX, squareZ, distance) in closest)
        {
            int level = levelAt(distance);
            long key = KeyOf(FarSection.Levels - 1, squareX, squareZ);
            if (complete.TryGetValue(key, out int before) && before <= level) continue;
            if (asking >= most) return false;
            const int side = FarSketch.Side;
            int parts = side / FarSection.Chunks(level), each = side / parts;
            var columns = new byte[side * side / 8];
            bool any = false, wait = false;
            for (int part = 0; part < parts * parts; part++)
            {
                int west = part % parts, north = part / parts;
                places.TryGetValue(KeyOf(level, squareX * parts + west, squareZ * parts + north), out var place);
                if (place != null && place.Section == null && (place.OnDisk || place.Loading))
                {
                    // First see what is there from an earlier time
                    if (loading < 16) Load(place);
                    wait = true;
                    continue;
                }
                for (int i = 0; i < each * each; i++)
                {
                    int x = west * each + i % each, z = north * each + i / each;
                    var known = place?.Section?.Pieces[i];
                    if (known != null && !(quick && known.Sketch && place.Old) || !Globe.IsRealChunk(squareX * side + x, squareZ * side + z)) continue;
                    columns[(z * side + x) / 8] |= (byte)(1 << (z * side + x) % 8);
                    any = true;
                }
            }
            if (wait)
            {
                if (loading >= 16) return false;
                continue;
            }
            complete[key] = level;
            if (!any) continue;
            channel.SendPacket(new SketchRequest { X = squareX, Z = squareZ, Columns = columns, Level = level });
            asking++;
            lastAsked = now;
        }
        return true;
    }

    void OnSketch(SketchReply reply)
    {
        asking = Math.Max(0, asking - 1);
        lastAsked = capi.ElapsedMilliseconds;
        if (!ready) return;
        for (int i = 0; i < reply.Climate?.Length; i++)
        {
            long key = PointKey(reply.X * 4 + i % 4, reply.Z * 4 + i / 4);
            if (!climate.ContainsKey(key))
            {
                climate[key] = newClimate[key] = reply.Climate[i];
                climates++;
            }
        }
        quick = reply.Quick;
        // Nothing of it is drawn before all of it is there, or it would be done over and over again
        var filling = new List<Place>();
        for (int level = reply.Level; level < FarSection.Levels; level++)
        {
            int parts = FarSketch.Side / FarSection.Chunks(level);
            for (int i = 0; i < parts * parts; i++)
            {
                var place = At(KeyOf(level, reply.X * parts + i % parts, reply.Z * parts + i / parts));
                place.Filling++;
                filling.Add(place);
            }
        }
        if (!quick) complete[KeyOf(FarSection.Levels - 1, reply.X, reply.Z)] = 0;
        meshWork.Add(() =>
        {
            const int part = FarSketch.Side / 2;
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    var section = FarSection.Read(1, reply.Part(i), NumberOf, reply.Level);
                    if (section == null) continue;
                    int west = reply.X * FarSketch.Side + i % 2 * part, north = reply.Z * FarSketch.Side + i / 2 * part;
                    // One row at a time, so that no frame has to wait for all of it
                    for (int z = 0; z < part; z++)
                    {
                        var row = new List<(int Level, int X, FarPiece Piece)>();
                        for (int x = 0; x < part; x++)
                        {
                            var piece = section.Pieces[z * part + x];
                            for (int level = reply.Level; piece != null && level < FarSection.Levels; level++)
                            {
                                row.Add((level, west + x, piece));
                                if (level < FarSection.Levels - 1) piece = piece.Coarser(kinds);
                            }
                        }
                        int cz = north + z;
                        done.Enqueue(() =>
                        {
                            foreach (var (level, cx, piece) in row) Put(level, cx, cz, piece);
                        });
                    }
                }
            }
            finally
            {
                done.Enqueue(() =>
                {
                    foreach (var place in filling)
                    {
                        place.Filling--;
                        if (place.Known == 0 && place.Section == null && !place.OnDisk && place.Filling == 0) Remove(place.Key);
                    }
                });
            }
        });
    }

    void Look(int cx, int cz)
    {
        var world = capi.World.BlockAccessor;
        var home = Globe.HomeStep(cx * 32 + 16, cz * 32 + 16);
        int homeX = home.ChunkX(cx, cz), homeZ = home.ChunkZ(cx, cz);
        // Close to the border both copies are there, and one is enough
        if (!home.IsNone && world.GetChunk(homeX, 0, homeZ) != null || homeX < 0 || homeZ < 0) return;
        var map = world.GetMapChunk(cx, cz);
        int height = world.MapSizeY / 32;
        var chunks = new IWorldChunk[height];
        for (int cy = 0; cy < height; cy++)
        {
            if ((chunks[cy] = world.GetChunk(cx, cy, cz)) == null) return;
        }
        if (map?.RainHeightMap == null) return;
        var heights = (ushort[])map.RainHeightMap.Clone();

        // The climate of one point for every 4 x 4 chunks
        if (homeX % 4 == 0 && homeZ % 4 == 0)
        {
            var back = home.Back;
            int x = back.BlockX(homeX * 32, homeZ * 32), z = back.BlockZ(homeX * 32, homeZ * 32);
            var here = world.GetClimateAt(new BlockPos(x, capi.World.SeaLevel, z, 0), EnumGetClimateMode.WorldGenValues);
            if (here != null)
            {
                int value = Math.Clamp((int)((here.WorldGenTemperature + 20) * 4.25f), 0, 255) << 8 | Math.Clamp((int)(here.WorldgenRainfall * 255), 0, 255);
                long key = PointKey(homeX / 4, homeZ / 4);
                if (!climate.TryGetValue(key, out int old) || old != value)
                {
                    climate[key] = newClimate[key] = value;
                    climates++;
                }
            }
        }

        reading++;
        int turns = home.Back.Turns;
        work.Add(() =>
        {
            FarPiece piece = null;
            try
            {
                piece = FarCapture.Read(chunks, heights, turns, kinds);
            }
            finally
            {
                var medium = piece?.Coarser(kinds);
                var coarse = medium?.Coarser(kinds);
                done.Enqueue(() =>
                {
                    reading--;
                    if (piece == null) return;
                    Put(0, homeX, homeZ, piece);
                    Put(1, homeX, homeZ, medium);
                    Put(2, homeX, homeZ, coarse);
                });
            }
        });
    }

    void Put(int level, int cx, int cz, FarPiece piece)
    {
        int side = FarSection.Chunks(level);
        var place = At(KeyOf(level, cx / side, cz / side));
        int index = cz % side * side + cx % side;
        if (place.Section == null && place.OnDisk && store != null)
        {
            (place.Late ??= new()).Add((index, piece));
            Load(place);
            return;
        }
        place.Section ??= new FarSection(level);
        Put(place, index, cx, cz, piece);
    }

    void Put(Place place, int index, int cx, int cz, FarPiece piece)
    {
        int level = place.Level, side = FarSection.Chunks(level);
        bool more = place.Section.Pieces[index] == null;
        if (!place.Section.Set(index, piece)) return;
        if (more)
        {
            place.Known++;
            place.Quarters[index / side * 2 / side * 2 + index % side * 2 / side]++;
        }
        place.Unsaved = place.Changed = true;
        place.ChangedAt = capi.ElapsedMilliseconds;
        place.Empty = false;
        place.LastUsed = capi.ElapsedMilliseconds;
        // The land next to it may have a wall to change
        if (cx % side == 0) Touch(level, cx - 1, cz);
        if (cz % side == 0) Touch(level, cx, cz - 1);
        if (cx % side == side - 1) Touch(level, cx + 1, cz);
        if (cz % side == side - 1) Touch(level, cx, cz + 1);
    }

    void Touch(int level, int cx, int cz)
    {
        int side = FarSection.Chunks(level);
        if (cx >= 0 && cz >= 0 && places.TryGetValue(KeyOf(level, cx / side, cz / side), out var place) && place.Section != null)
        {
            place.Changed = true;
            place.ChangedAt = capi.ElapsedMilliseconds;
        }
    }

    /// <summary>Reads a square from the disk in the background.</summary>
    void Load(Place place)
    {
        if (place.Loading) return;
        place.Loading = true;
        loading++;
        var from = store;
        meshWork.Add(() =>
        {
            FarSection section = null;
            try { section = FarSection.Read(place.Level, from.Load(place.Key), NumberOf); }
            finally
            {
                done.Enqueue(() =>
                {
                    loading--;
                    place.Loading = false;
                    place.Section ??= section ?? new FarSection(place.Level);
                    place.Old = true;
                    place.Count();
                    place.Changed = true;
                    place.LastUsed = capi.ElapsedMilliseconds;
                    if (place.Late == null) return;
                    // Land seen in the meantime is newer
                    int side = FarSection.Chunks(place.Level);
                    foreach (var (index, piece) in place.Late) Put(place, index, place.X * side + index % side, place.Z * side + index / side, piece);
                    place.Late = null;
                });
            }
        });
    }

    int NumberOf(string name) => name.Length == 0 ? 0 : capi.World.GetBlock(new AssetLocation(name))?.Id ?? 0;

    void Save()
    {
        if (store == null) return;
        var names = capi.World.Blocks;
        var sections = new List<(long, FarPiece[])>();
        foreach (var place in places.Values)
        {
            if (!place.Unsaved || place.Section == null) continue;
            place.Unsaved = false;
            // What comes straight from the seed is made again faster than it can be read
            if (quick && !place.OnDisk && Array.TrueForAll(place.Section.Pieces, piece => piece is null or { Sketch: true })) continue;
            place.OnDisk = true;
            sections.Add((place.Key, (FarPiece[])place.Section.Pieces.Clone()));
        }
        if (sections.Count == 0 && newClimate.Count == 0) return;
        var points = newClimate.ToArray();
        newClimate.Clear();
        var to = store;
        saving++;
        Action keep = () =>
        {
            try { to.Save(sections.Select(s => (s.Item1, FarSection.Write(s.Item2, id => names[id].Code?.ToString()))).ToList(), points); }
            finally { done.Enqueue(() => saving--); }
        };
        keeping[keep] = true;
        work.Add(keep);
    }
    int saving;
    /// <summary>What still has to be done when the world closes.</summary>
    readonly ConcurrentDictionary<Action, bool> keeping = new();

    /// <summary>Things that weren't needed for a while can be read from the disk again later.</summary>
    void Forget()
    {
        if (saving > 0) return;
        long old = capi.ElapsedMilliseconds - 60000;
        foreach (var place in places.Values.ToArray())
        {
            if (place.LastUsed > old || place.Unsaved || place.Meshing || place.Loading || place.Filling > 0) continue;
            place.Mesh?.Dispose();
            place.Mesh = null;
            if (place.OnDisk) place.Section = null;
            else if (quick)
            {
                // To be asked for again when somebody comes back
                Remove(place.Key);
                int up = FarSection.Levels - 1 - place.Level;
                long square = KeyOf(FarSection.Levels - 1, place.X >> up, place.Z >> up);
                if (complete.TryGetValue(square, out int level) && level <= place.Level)
                {
                    if (place.Level == FarSection.Levels - 1) complete.Remove(square);
                    else complete[square] = place.Level + 1;
                }
            }
        }
    }

    // ---- Colours ----

    /// <summary>Colour from 0 to 255, and how much of it isn't see-through, from 0 to 1.</summary>
    readonly record struct Shade(double R, double G, double B, double Solid)
    {
        /// <summary>This one lying over another.</summary>
        public Shade Over(Shade below) => new(R * Solid + below.R * (1 - Solid), G * Solid + below.G * (1 - Solid), B * Solid + below.B * (1 - Solid), Solid + below.Solid * (1 - Solid));
        public double Sum => R + G + B;
    }

    readonly Dictionary<(AssetLocation, int), Shade?> shades = new();

    /// <summary>
    /// The real average colour of a texture. The game only keeps the average of four of its dots, which can be far off.
    /// Half 0 is all of it, 1 the left half and 2 the right half. Null when the picture can't be read.
    /// </summary>
    Shade? ShadeOf(CompositeTexture texture, int half = 0)
    {
        if (texture == null) return null;
        var name = texture.Baked?.BakedVariants?.Length > 0 ? texture.Baked.BakedVariants[0].BakedName : texture.Baked?.BakedName;
        if (name == null) return null;
        if (shades.TryGetValue((name, half), out var known)) return known;
        Shade? found = null;
        try
        {
            var picture = TextureAtlasManager.LoadCompositeBitmap((ClientMain)capi.World, new AssetLocationAndSource(name));
            if (picture.TexturePixels?.Length > 0) found = Average(picture.TexturePixels, picture.Width, half);
        }
        catch (Exception e) { capi.Logger.VerboseDebug("[vsglobe] No colour for {0}: {1}", name, e.Message); }
        return shades[(name, half)] = found ?? FromAtlas(texture);
    }

    static Shade? Average(int[] pixels, int width, int half)
    {
        double r = 0, g = 0, b = 0, solid = 0;
        int count = 0;
        for (int i = 0; i < pixels.Length; i++)
        {
            if (half != 0 && i % width * 2 / width != half - 1) continue;
            int a = pixels[i] >> 24 & 255;
            r += (pixels[i] >> 16 & 255) * a;
            g += (pixels[i] >> 8 & 255) * a;
            b += (pixels[i] & 255) * a;
            solid += a;
            count++;
        }
        return solid == 0 ? new Shade(0, 0, 0, 0) : new Shade(r / solid, g / solid, b / solid, solid / 255 / count);
    }

    /// <summary>From the 30 dots of a texture that the game keeps for particles.</summary>
    Shade? FromAtlas(CompositeTexture texture)
    {
        var positions = capi.BlockTextureAtlas.Positions;
        int id = texture.Baked?.TextureSubId ?? -1;
        var dots = id >= 0 && id < positions.Length ? positions[id]?.RndColors : null;
        return dots == null ? null : Average(dots, dots.Length, 0);
    }

    /// <summary>How a block looks. Worked out the first time it is needed.</summary>
    FarLook Look(int id)
    {
        if (kinds[id] == FarKind.None || Volatile.Read(ref looked[id])) return looks[id];
        lock (looked) return looked[id] ? looks[id] : FirstLook(id);
    }
    bool[] looked;

    FarLook FirstLook(int id)
    {
        var block = capi.World.Blocks[id];
        bool frozen = FarCapture.IsLakeIce(block);
        var look = LookOf(frozen ? capi.World.GetBlock(new AssetLocation("game:water-still-7")) ?? block : block, kinds[id]);
        look.Ice = frozen;
        look.Salt = kinds[id] == FarKind.Water && block.Code.Path.StartsWith("saltwater");
        looks[id] = look;
        Volatile.Write(ref looked[id], true);
        return look;
    }

    FarLook LookOf(Block block, FarKind kind)
    {
        int wanted = block.TextureSubIdForBlockColor;
        var main = block.Textures.Values.FirstOrDefault(t => t?.Baked != null && t.Baked.TextureSubId == wanted);
        CompositeTexture At(params string[] names)
        {
            foreach (var name in names) if (block.Textures.TryGetValue(name, out var found) && found?.Baked != null) return found;
            return null;
        }
        Shade First(params CompositeTexture[] from)
        {
            foreach (var texture in from) if (ShadeOf(texture) is { Solid: > 0 } shade) return shade;
            foreach (var texture in block.Textures.Values) if (ShadeOf(texture) is { Solid: > 0 } shade) return shade;
            return new Shade(128, 128, 128, 1);
        }
        var top = First(At("up", "all"), main);
        var side = First(At("north", "horizontals", "side", "sides", "all"), main);
        double topTinted = 1, sideTinted = 1;
        if (block.RenderPass == EnumChunkRenderPass.TopSoil && At("specialSecondTexture") is { } grass)
        {
            // Grass lies over the soil, and only the grass changes colour. The left half of its picture hangs over the sides
            (Shade, double) With(Shade soil, int half, double most)
            {
                if (ShadeOf(grass, half) is not { } over) return (soil, 0);
                over = over with { Solid = Math.Min(over.Solid, most) };
                var both = over.Over(soil);
                return (both, both.Sum > 0 ? over.Sum * over.Solid / both.Sum : 0);
            }
            (top, topTinted) = With(top, 2, 1);
            (side, sideTinted) = With(side, 1, 1);
        }
        var season = block.SeasonColorMapResolved;
        var climateMap = block.ClimateColorMapResolved;
        bool any = climateMap != null || season != null;
        return new FarLook
        {
            R = (byte)top.R, G = (byte)top.G, B = (byte)top.B, Tinted = (byte)(any ? topTinted * 255 : 0),
            SideR = (byte)side.R, SideG = (byte)side.G, SideB = (byte)side.B, SideTinted = (byte)(any ? sideTinted * 255 : 0),
            Colors = new ColorMapData((season?.RectIndex ?? -1) + 1, (climateMap?.RectIndex ?? -1) + 1, 0, 0, block.Frostable && kind != FarKind.Water).Value & 0x1FFF,
            Kind = kind,
            Leaves = block.BlockMaterial == EnumBlockMaterial.Leaves,
        };
    }

    /// <summary>
    /// The climate at a corner, or of the closest corner that is known. The corners on the far edges of the band and the lids belong
    /// to the land on the other side of the edge.
    /// </summary>
    int ClimateAt(int pointX, int pointZ, int reach)
    {
        // The corner on the border is the first one on the other side
        if (pointX * 128 == Globe.East && Globe.LidAt(pointZ * 128) == 0) pointX = Globe.West / 128;
        if (climate.TryGetValue(PointKey(pointX, pointZ), out int value)) return value;
        int here = Closest(pointX, pointZ, reach);
        if (Globe.Islands)
        {
            for (int i = 0; i < 4; i++)
            {
                double x = pointX * 128, z = pointZ * 128;
                var step = Globe.HomeStep(x + ((i & 1) == 0 ? -16 : 16), z + (i < 2 ? -16 : 16));
                if (step.IsNone) continue;
                var (overX, overZ) = step.To(x, z);
                int over = Closest((int)overX / 128, (int)overZ / 128, 1);
                if (over < 0) continue;
                // Halfway between the last corner on this side and the first one on the other
                if (here < 0 || climate.ContainsKey(PointKey((int)overX / 128, (int)overZ / 128))) return over;
                return ((here >> 8) + (over >> 8)) / 2 << 8 | ((here & 255) + (over & 255)) / 2;
            }
        }
        return here < 0 ? 128 << 8 | 128 : here;
    }

    int Closest(int pointX, int pointZ, int reach)
    {
        for (int away = 0; away <= reach; away++)
        {
            for (int dz = -away; dz <= away; dz++)
            {
                for (int dx = -away; dx <= away; dx += Math.Abs(dz) == away || away == 0 ? 1 : 2 * away)
                {
                    int x = pointX + dx, z = pointZ + dz;
                    if (x >= 0 && z >= 0 && climate.TryGetValue(PointKey(x, z), out int value)) return value;
                }
            }
        }
        return -1;
    }

    // ---- What to draw ----

    /// <summary>
    /// A line where a part of the land ends, because another side of a polar area goes on there. Only what is on the side of
    /// (OutX, OutZ) is drawn, and the last Shore blocks before the line go down to the sea.
    /// </summary>
    public readonly record struct Cut(double X, double Z, double OutX, double OutZ, double Shore)
    {
        public bool Used => OutX != 0 || OutZ != 0;
        /// <summary>In blocks: how far on the right side of the line a place is.</summary>
        public double Inside(double x, double z) => Used ? (x - X) * OutX + (z - Z) * OutZ : double.MaxValue;

        public Cut Moved(Step step)
        {
            if (!Used) return this;
            var (x, z) = step.To(X, Z);
            var (outX, outZ) = step.Direction(OutX, OutZ);
            return new Cut(x, z, outX, outZ, Shore);
        }

        public Cut Moved(Swing swing)
        {
            if (!Used || !swing.Used) return this;
            var (x, z) = swing.To(X, Z);
            return new Cut(x, z, OutX * swing.Cos - OutZ * swing.Sin, OutX * swing.Sin + OutZ * swing.Cos, Shore);
        }
    }

    /// <summary>Turns by any angle and then moves. Not used at all if it was never filled in.</summary>
    public readonly record struct Swing(double Cos, double Sin, double X, double Z)
    {
        public bool Used => Cos != 0 || Sin != 0;
        public (double X, double Z) To(double x, double z) => Used ? (x * Cos - z * Sin + X, x * Sin + z * Cos + Z) : (x, z);
        public (double X, double Z) From(double x, double z) => Used ? ((x - X) * Cos + (z - Z) * Sin, (z - Z) * Cos - (x - X) * Sin) : (x, z);
    }

    /// <summary>
    /// The same land can be seen in two ways, for example straight on and over the corner of a polar area. It is only drawn where it
    /// is nearest, and is open sea in the other place. So where both lines say so: past Nearer the other one is nearer, and past
    /// Shown the other one can be seen at all.
    /// </summary>
    public readonly record struct Twin(Cut Nearer, Cut Shown)
    {
        public double Inside(double x, double z) => Math.Max(Nearer.Inside(x, z), Shown.Used ? Shown.Inside(x, z) : double.MinValue);
    }

    /// <summary>
    /// One way to see the real land from the camera, and for land around a polar area where it ends: on both sides, and at the band.
    /// </summary>
    public readonly record struct View(Step Step, Cut Left = default, Cut Right = default)
    {
        /// <summary>What comes after the step, for a polar area that is turned towards you.</summary>
        public Swing Swing { get; init; }
        public Cut Band { get; init; }
        /// <summary>The other ways to see the same land.</summary>
        public Twin[] Twins { get; init; }
        /// <summary>It belongs to a polar area, so it turns when you walk.</summary>
        public bool Polar { get; init; }
        public (double X, double Z) To(double x, double z)
        {
            var (atX, atZ) = Step.To(x, z);
            return Swing.To(atX, atZ);
        }
        /// <summary>For the graphics card: (x, z) goes to (x * Cos - z * Sin, x * Sin + z * Cos).</summary>
        public (float Cos, float Sin) Turn
        {
            get
            {
                int cos = Step.Turns switch { 0 => 1, 2 => -1, _ => 0 }, sin = Step.Turns switch { 1 => 1, 3 => -1, _ => 0 };
                return Swing.Used ? ((float)(cos * Swing.Cos - sin * Swing.Sin), (float)(cos * Swing.Sin + sin * Swing.Cos)) : (cos, sin);
            }
        }
        public double Inside(double x, double z) => Math.Min(Math.Min(Left.Inside(x, z), Right.Inside(x, z)), Band.Inside(x, z));
    }

    const double Shore = 96;

    /// <summary>How far the game draws its own land. As soon as that can reach a lid, far land has to fit onto it.</summary>
    public static double GameSight { get; set; } = 512;

    /// <summary>
    /// A lid joins the quarter of the band where you are, but it can't join the next quarter at the same time. If it stayed like that,
    /// the island would jump from one side to the other at the corner. So it turns towards you: at the corner of the quarter by half a
    /// right angle, with the pole straight ahead, which is just what it looks like from the next quarter. From far away it turns all
    /// the time while you go around the planet, as on a real globe. On the edge of the lid it has to fit onto the land there,
    /// also a few blocks before it, because that is where you come out when you cross it.
    /// </summary>
    static Swing TowardsYou(bool north, double middle, double cameraX, double toLid)
    {
        double half = Globe.Lid / 2.0, away = cameraX - middle, side = Math.Abs(away), down = Math.Max(toLid - 2 * Globe.Margin, 0);
        // How far around the corner you are, from the edge of the lid to the line where the next quarter begins. That is as even as it can be
        double part = (Math.Atan2(down, Math.Max(half - side, 1e-6)) - Math.Atan2(down, half + side)) / Math.Max(Math.PI / 2 - Math.Atan2(down, 2 * half), 1e-6);
        // Where the game itself draws land of the island, far land has to fit onto that. So there it only turns close to the corner
        double pole = Math.Sqrt(away * away + (down + half) * (down + half)), land = Math.Max(pole - 0.9 * half, down + PolarSea.OpenWater(Globe.Lid));
        double free = GameMath.Clamp((land - GameSight) / 160, 0, 1);
        double close = Math.Min(GameMath.Clamp(Globe.Lid / 32.0, 48, 512), Math.Max(down / 2, 0.01)), late = Math.Max(0, 1 - (half - side) / close);
        part = GameMath.Lerp(late, part, free * free * (3 - 2 * free));
        if (part <= 1e-4) return default;
        part = Math.Min(part, 1) * Math.Sign(away);
        double angle = part * Math.PI / 4 * (north ? 1 : -1), cos = Math.Cos(angle), sin = Math.Sin(angle);
        // Where the pole is, and where it goes. A turned square needs more room, or its corner would lie on the band
        double poleZ = north ? Globe.North - half : Globe.South + half, toX = middle + away * Math.Abs(part);
        double toZ = poleZ - (north ? 1 : -1) * half * (cos + Math.Abs(sin) - 1);
        return new Swing(cos, sin, toX - middle * cos + poleZ * sin, toZ - middle * sin - poleZ * cos);
    }

    /// <summary>What to do with a line on the map to have it where the land is seen that way, and back.</summary>
    static (double X, double Z) Back(View view, double x, double z)
    {
        var (cos, sin) = Turned(view);
        var (zeroX, zeroZ) = view.To(0, 0);
        return ((x - zeroX) * cos + (z - zeroZ) * sin, (z - zeroZ) * cos - (x - zeroX) * sin);
    }

    static (double Cos, double Sin) Turned(View view)
    {
        var (zeroX, zeroZ) = view.To(0, 0);
        var (x, z) = view.To(1024, 0);
        return ((x - zeroX) / 1024, (z - zeroZ) / 1024);
    }

    static Twin TwinOf(View view, View other, double cameraX, double cameraZ)
    {
        // Where you would have to be to see it this way as you do the other way. The line in the middle is as far from both
        var (homeX, homeZ) = Back(other, cameraX, cameraZ);
        var (x, z) = view.To(homeX, homeZ);
        double dx = cameraX - x, dz = cameraZ - z, apart = Math.Sqrt(dx * dx + dz * dz);
        if (apart < 0.01) return default;
        var nearer = new Cut((cameraX + x) / 2, (cameraZ + z) / 2, dx / apart, dz / apart, Shore);
        if (!other.Band.Used) return new Twin(nearer, default);
        var (bandX, bandZ) = Back(other, other.Band.X, other.Band.Z);
        (bandX, bandZ) = view.To(bandX, bandZ);
        var (a, b) = (Turned(view), Turned(other));
        double cos = a.Cos * b.Cos + a.Sin * b.Sin, sin = a.Sin * b.Cos - a.Cos * b.Sin;
        return new Twin(nearer, new Cut(bandX, bandZ, -(other.Band.OutX * cos - other.Band.OutZ * sin), -(other.Band.OutX * sin + other.Band.OutZ * cos), Shore));
    }

    /// <summary>All ways in which land around a place can be in sight, with where each of them is open sea because another one is nearer.</summary>
    public static List<View> ViewsOf(double x, double z, double cameraX, double cameraZ, double far = double.MaxValue)
    {
        var views = new List<View>(AllViewsOf(x, z, cameraX, cameraZ, far));
        if (views.Count < 2 || !Globe.Islands) return views;
        var all = views.ToArray();
        for (int i = 0; i < all.Length; i++)
        {
            var twins = new Twin[all.Length - 1];
            for (int j = 0, k = 0; j < all.Length; j++) if (j != i) twins[k++] = TwinOf(all[i], all[j], cameraX, cameraZ);
            views[i] = all[i] with { Twins = twins };
        }
        return views;
    }

    /// <summary>
    /// All ways in which land around a place on the real globe can be in sight from the camera, both in blocks on the map.
    /// Walking onto a lid or off it changes nothing: from the band everything past its edge is what you would see from the lid.
    /// </summary>
    static IEnumerable<View> AllViewsOf(double x, double z, double cameraX, double cameraZ, double far = double.MaxValue)
    {
        Step Closest(Step step)
        {
            double there = step.ToX(x, z);
            return step.Then((int)Math.Round((cameraX - there) / Globe.Period) * Globe.Period);
        }
        int cameraLid = Globe.LidAt(cameraZ), lid = Globe.LidAt(z);
        if (!Globe.Islands)
        {
            yield return new View(Closest(0));
            if (!Globe.HasPoles) yield break;
            foreach (bool north in new[] { true, false }) yield return new View(Closest(Globe.HomeStep(Globe.West, north ? Globe.North - 1 : Globe.South).Back));
            yield break;
        }
        if (cameraLid != 0)
        {
            if (lid == cameraLid) yield return new View(0);
            if (lid != 0) yield break;
            for (int side = 0; side < 4; side++) yield return AroundLid(cameraLid > 0, side, -1, x, cameraX, cameraZ);
            yield break;
        }
        if (lid == 0) yield return new View(Closest(0));
        for (int pole = 1; pole >= -1; pole -= 2)
        {
            double toLid = pole > 0 ? cameraZ - Globe.North : Globe.South - cameraZ;
            if (lid == -pole || toLid > far) continue;
            int quarter = (int)Math.Floor((cameraX - (Globe.Width - Globe.Lid) / 2.0) / Globe.Lid), from = quarter & 3;
            double middle = Globe.Width / 2.0 + quarter * (double)Globe.Lid;
            Step off = Globe.SideOfLid(pole > 0, from).Back.Then((quarter - from) / 4 * Globe.Period);
            var swing = TowardsYou(pole > 0, middle, cameraX, toLid);
            // Once it is turned, the land on its other sides would lie on top of the band
            var band = swing.Used ? new Cut(middle, pole > 0 ? Globe.North : Globe.South, 0, -pole, Shore * Math.Min(1, 4 * Math.Abs(swing.Sin))) : default;
            if (lid != 0)
            {
                yield return new View(off) { Swing = swing, Band = band, Polar = true };
                continue;
            }
            var (besideX, besideZ) = swing.From(cameraX, cameraZ);
            var (lidX, lidZ) = off.Back.To(besideX, besideZ);
            for (int side = 0; side < 4; side++)
            {
                // The side where the camera is goes straight on, which is there already. Only a turned lid has some of it in sight behind the band
                if (side == from && !swing.Used) continue;
                var view = AroundLid(pole > 0, side, swing.Used ? -1 : from, x, lidX, lidZ);
                yield return new View(view.Step.Then(off), view.Left.Moved(off).Moved(swing), view.Right.Moved(off).Moved(swing)) { Swing = swing, Band = band, Polar = true };
            }
        }
    }

    /// <summary>
    /// The land that joins a lid on one of its sides, seen from a place on the lid, or next to it on the side called from.
    /// Around a corner of the lid there is less land than there is room for, so two sides end at a line there. On an edge
    /// the land behind it goes straight on, and further on the lid the line turns towards the other side.
    /// </summary>
    static View AroundLid(bool north, int side, int from, double x, double cameraX, double cameraZ)
    {
        double half = Globe.Lid / 2.0, middleX = Globe.LidWest + half, middleZ = Globe.LidNorth(north) + half;
        (double X, double Z) Out(int of) => Globe.SideOfLid(north, of & 3).Direction(0, north ? 1 : -1);
        double ToEdge(int of)
        {
            // You are moved a few blocks past the edge, and until then nothing turns
            var (ox, oz) = Out(of);
            return (of & 3) == from ? 0 : Math.Max(half - 2 * Globe.Margin - (cameraX - middleX) * ox - (cameraZ - middleZ) * oz, 0.001);
        }
        Cut Until(int other)
        {
            var (ox, oz) = Out(side);
            var (nx, nz) = Out(other);
            double own = ToEdge(side), angle = Math.PI / 2 * own / (own + ToEdge(other)), cos = Math.Cos(angle), sin = Math.Sin(angle);
            return new Cut(middleX + half * (ox + nx), middleZ + half * (oz + nz), ox * cos - nx * sin, oz * cos - nz * sin, Shore * Math.Min(1, 4 * sin));
        }
        var onto = Globe.SideOfLid(north, side);
        double lateral = onto.Back.ToX(cameraX, cameraZ);
        Step step = (int)Math.Round((lateral - x) / Globe.Period) * Globe.Period;
        return new View(step.Then(onto), Until(side + 3), Until(side + 1));
    }

    readonly record struct Drawn(Place Place, View View, double X, double Z);
    readonly List<Drawn> drawing = new();

    static readonly AccessTools.FieldRef<ClientChunk, int> TimesDrawn = AccessTools.FieldRefAccess<ClientChunk, int>("quantityDrawn");
    static readonly AccessTools.FieldRef<ClientChunk, int> TimesReplaced = AccessTools.FieldRefAccess<ClientChunk, int>("quantityOverloads");
    static readonly AccessTools.FieldRef<ClientChunk, bool> Waiting = AccessTools.FieldRefAccess<ClientChunk, bool>("queuedForUpload");

    /// <summary>
    /// Far land starts where the game's own land ends. Land that has come in isn't drawn yet: after flying fast or coming down from
    /// space that takes a while, and until then there would be a dark gap.
    /// </summary>
    void FindEdge(float seconds)
    {
        var player = capi.World.Player?.Entity;
        if (player == null) return;
        int sight = ClientSettings.ViewDistance;
        // Further away than this it makes no difference
        float enough = Math.Min(sight, sight * Overlap + 40);
        ownEnd = GameLandEnds(player.CameraPos.X, player.CameraPos.Z, enough, IsDrawn);
        if (ownEnd >= enough) ownEnd = sight;
        // The camera goes on until the next look
        // Flying fast there may be nothing of the game's land below you, and then a hole would be left there. Close to the ground
        // far land would be in the way
        float least = ownEnd <= 0 && player.CameraPos.Y > capi.World.SeaLevel + 150 ? 0 : 16;
        float edge = Math.Min(Math.Max(least, ownEnd - 8), sight * Overlap);
        nearEdge = edge < nearEdge ? edge : Math.Min(edge, nearEdge + 128 * seconds);
    }

    /// <summary>How far away the closest column is that the game doesn't draw, or the sight if it draws all of them.</summary>
    public static float GameLandEnds(double x, double z, float sight, System.Func<int, int, bool> drawn)
    {
        int middleX = (int)Math.Floor(x / 32), middleZ = (int)Math.Floor(z / 32);
        double end = sight;
        // Square after square around the camera. The next one is at least this far away
        for (int ring = 0; (ring - 1) * 32 < end; ring++)
        {
            for (int dz = -ring; dz <= ring; dz++)
            {
                int step = Math.Abs(dz) == ring ? 1 : 2 * ring;
                for (int dx = -ring; dx <= ring; dx += step)
                {
                    int cx = middleX + dx, cz = middleZ + dz;
                    double nearX = Math.Max(0, Math.Max(cx * 32 - x, x - cx * 32 - 32)), nearZ = Math.Max(0, Math.Max(cz * 32 - z, z - cz * 32 - 32));
                    double away = Math.Sqrt(nearX * nearX + nearZ * nearZ);
                    if (away < end && !drawn(cx, cz)) end = away;
                }
            }
        }
        return (float)end;
    }

    bool IsDrawn(int cx, int cz)
    {
        var world = capi.World.BlockAccessor;
        // Past the end of the map there is nothing to wait for
        if (cx < 0 || cz < 0 || cx >= world.MapSizeX / 32 || cz >= world.MapSizeZ / 32) return true;
        int sea = (capi.World.SeaLevel - 1) / 32;
        var chunk = world.GetChunk(cx, sea, cz);
        if (!IsDrawn(chunk)) return false;
        // Mountains are higher than the sea
        var heights = chunk.MapChunk?.RainHeightMap;
        int top = heights?.Length == 1024 && heights[16 * 32 + 16] is > 0 and var height ? Math.Min(height, world.MapSizeY - 1) / 32 : sea;
        return top == sea || IsDrawn(world.GetChunk(cx, top, cz));
    }

    // When the server sends a chunk again, it is only gone for a moment
    static bool IsDrawn(IWorldChunk chunk) => chunk is ClientChunk own ? own.Empty || TimesReplaced(own) > 0 || TimesDrawn(own) > 0 && !(TimesDrawn(own) == 1 && Waiting(own)) : chunk != null;

    /// <summary>Every now and then: how close the game's own land ends, where far land takes over, and how warm it has been.</summary>
    void LookAround()
    {
        var player = capi.World.Player?.Entity;
        if (player == null) return;
        double x = player.CameraPos.X, z = player.CameraPos.Z;
        var world = capi.World.BlockAccessor;

        float far = 0;
        foreach (var drawn in drawing) far = Math.Max(far, (float)Math.Sqrt((drawn.X - x) * (drawn.X - x) + (drawn.Z - z) * (drawn.Z - z)));
        far = Math.Min(far, Wanted);
        if (far > 0.5f * Wanted) far = Math.Max(far, wide.Edge);
        Reach += (Math.Max(0, far) - Reach) * 0.1f;
        try
        {
            var pos = player.Pos.AsBlockPos;
            var normal = world.GetClimateAt(pos, EnumGetClimateMode.WorldGenValues);
            double now = capi.World.Calendar.TotalDays, sum = 0;
            for (int i = 0; i < 6; i++) sum += world.GetClimateAt(pos, EnumGetClimateMode.ForSuppliedDate_TemperatureOnly, Math.Max(0, now - i * 0.75)).Temperature - normal.WorldGenTemperature;
            recentWarmth = (float)(sum / 6 * 4.25 / 255);
        }
        catch (Exception) when (!ready) { }
    }

    /// <summary>
    /// Picks what to draw of a square: itself if it is far enough away, or else its four parts. A square that isn't
    /// ready stays with the bigger one until all four are.
    /// </summary>
    bool Pick(Place place, View view, double cameraX, double cameraZ, float far)
    {
        int size = FarSection.Blocks(place.Level);
        var (x, z) = view.To((place.X + 0.5) * size, (place.Z + 0.5) * size);
        // Measured before it is turned, when its sides are still straight
        var (fromX, fromZ) = view.Swing.From(cameraX, cameraZ);
        var (atX, atZ) = view.Step.To((place.X + 0.5) * size, (place.Z + 0.5) * size);
        double awayX = Math.Abs(atX - fromX), awayZ = Math.Abs(atZ - fromZ);
        double dx = Math.Max(0, awayX - size / 2.0), dz = Math.Max(0, awayZ - size / 2.0);
        double nearest = Math.Sqrt(dx * dx + dz * dz);
        if (nearest > far || view.Inside(x, z) < -size * 0.75) return true;
        double furthest = Math.Sqrt(Math.Pow(awayX + size / 2.0, 2) + Math.Pow(awayZ + size / 2.0, 2));
        // Also when nothing of it is drawn, or only its parts. Without it, the bigger one it belongs to would be drawn instead
        place.LastUsed = capi.ElapsedMilliseconds;
        if (furthest < nearEdge - Slack) return true;
        if (place.Level == 0 && nearest < (place.Fine ? FineUntil + 128 : FineUntil) != place.Fine)
        {
            place.Fine = !place.Fine;
            place.Changed = true;
        }

        if (place.Level > 0 && nearest < RangeOf(place.Level - 1))
        {
            int before = drawing.Count;
            bool all = true;
            for (int i = 0; i < 4; i++)
            {
                if (!places.TryGetValue(KeyOf(place.Level - 1, place.X * 2 + (i & 1), place.Z * 2 + (i >> 1)), out var part))
                {
                    all &= place.Quarters[i] == 0;
                    continue;
                }
                // It may not know everything yet that is known roughly
                if (part.Known < place.Quarters[i])
                {
                    if (part.Section == null) IsReady(part);
                    all = false;
                }
                else all &= Pick(part, view, cameraX, cameraZ, far);
            }
            if (all) return true;
            // Better a part of it than nothing, unless the bigger one it belongs to has all
            if (!IsReady(place)) return false;
            drawing.RemoveRange(before, drawing.Count - before);
            drawing.Add(new Drawn(place, view, x, z));
            return true;
        }
        if (!IsReady(place)) return false;
        drawing.Add(new Drawn(place, view, x, z));
        return true;
    }

    /// <summary>Whether there is something to draw. If not, or if it is old, this gets it made.</summary>
    bool IsReady(Place place)
    {
        place.LastUsed = capi.ElapsedMilliseconds;
        if (place.Section == null)
        {
            if (place.OnDisk && store != null && loading < 8) Load(place);
            return place.Mesh != null;
        }
        // When only something changed, there may be more soon
        if (place.Changed && !place.Meshing && place.Filling == 0 && meshing < Meshers * 4 + 2 && (place.Mesh == null && !place.Empty || place.LastUsed - place.ChangedAt > 1500)) MakeMesh(place);
        return place.Mesh != null || place.Empty;
    }
    int loading;

    void MakeMesh(Place place)
    {
        place.Changed = false;
        place.Meshing = true;
        meshing++;
        bool fine = place.Fine;
        int seaLevel = capi.World.SeaLevel;
        var self = (FarPiece[])place.Section.Pieces.Clone();
        var around = new FarPiece[4][];
        for (int i = 0; i < 4; i++) around[i] = Next(place, i == 1 ? 1 : i == 3 ? -1 : 0, i == 2 ? 1 : i == 0 ? -1 : 0);
        meshWork.Add(() =>
        {
            FarMesh mesh = null;
            bool corner = false;
            try
            {
                foreach (var piece in self)
                {
                    if (piece == null) continue;
                    foreach (ulong run in piece.Runs) Look(FarPiece.Block(run));
                }
                mesh = FarMesher.Make(place.Level, self, around, looks, fine);
                corner = LandInCorner(mesh, place.X * (double)FarSection.Blocks(place.Level), place.Z * (double)FarSection.Blocks(place.Level), seaLevel);
            }
            finally
            {
                done.Enqueue(() =>
                {
                    meshing--;
                    place.Meshing = false;
                    if (mesh == null || stopped) return;
                    place.Mesh?.Dispose();
                    place.Mesh = null;
                    place.Highest = mesh.Highest;
                    if (corner) cornerLand[Globe.LidAt((place.Z + 0.5) * FarSection.Blocks(place.Level)) > 0 ? 0 : 1] = true;
                    place.Empty = mesh.Indices.Length == 0;
                    if (!place.Empty) place.Mesh = capi.Render.UploadMesh(ToGame(mesh));
                });
            }
        });
    }

    /// <summary>The land next to a square, also across the border.</summary>
    FarPiece[] Next(Place place, int dx, int dz)
    {
        int size = FarSection.Blocks(place.Level), x = (place.X + dx) * size, z = (place.Z + dz) * size;
        if (Globe.West % size == 0 && Globe.Period % size == 0 && Globe.LidAt(z) == 0)
        {
            if (x < Globe.West) x += Globe.Period;
            else if (x >= Globe.East) x -= Globe.Period;
        }
        if (x < 0 || z < 0 || !places.TryGetValue(KeyOf(place.Level, x / size, z / size), out var next)) return null;
        return (FarPiece[])next.Section?.Pieces.Clone();
    }

    internal static MeshData ToGame(FarMesh mesh)
    {
        int points = mesh.Flags.Length;
        return new MeshData(false)
        {
            xyz = mesh.Xyz, Rgba = mesh.Rgba, Flags = mesh.Flags, Indices = mesh.Indices,
            VerticesCount = points, VerticesMax = points, IndicesCount = mesh.Indices.Length, IndicesMax = mesh.Indices.Length,
            mode = EnumDrawMode.Triangles,
        };
    }

    // ---- Drawing ----

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        long start = Stopwatch.GetTimestamp();
        Careful(Finish);
        long finished = Stopwatch.GetTimestamp();
        Careful(Draw);
        Smoothness.Add("far land ready", finished - start);
        Smoothness.Add("far land drawing", Stopwatch.GetTimestamp() - finished);
        if (broken && ShaderProgramBase.CurrentShaderProgram == shader) shader?.Stop();
    }

    /// <summary>What the other threads made. A little in every frame, so that none of them takes longer.</summary>
    void Finish()
    {
        long start = Stopwatch.GetTimestamp();
        // Just after the start there is a lot, and then everybody is waiting for it
        double most = 0.7 + Math.Min(2.3, done.Count * 0.02);
        while (ready && Stopwatch.GetElapsedTime(start).TotalMilliseconds < most && done.TryDequeue(out var finish))
        {
            finish();
            cameIn = true;
        }
    }

    void Draw()
    {
        seaReady = false;
        var player = capi.World.Player?.Entity;
        if (ready && player != null && Space.CoversLand && player.Pos.Dimension == 0) CarefulWide(() => wide.LookFromSpace(player.CameraPos.X, player.CameraPos.Z, player.CameraPos.Y - capi.World.SeaLevel));
        if (!ready || player == null || shader == null || Space.CoversLand) return;
        // More would show the same land twice
        float far = Math.Min(Wanted, Globe.Period / 2f);
        if (far <= ClientSettings.ViewDistance * Overlap)
        {
            drawing.Clear();
            pickedAt = 0;
            return;
        }
        double cameraX = player.CameraPos.X, cameraY = player.CameraPos.Y, cameraZ = player.CameraPos.Z;
        var mark = Smoothness.Mark.Now;
        GameSight = ClientSettings.ViewDistance;
        PickAll(cameraX, cameraZ, far);
        mark = mark.Part("far land choosing");
        CarefulWide(() => wide.Look(cameraX, cameraZ, cameraY - capi.World.SeaLevel, player.Pos.Dimension == 0 ? far : 0));
        mark = mark.Part("horizon land");
        if (drawing.Count == 0 && wide.Edge == 0) return;
        float under = wide.Edge > 0 ? far : 0;
        far = Furthest;

        var render = capi.Render;
        var calendar = capi.World.Calendar;
        shader.Use();
        shader.UniformMatrix("projectionMatrix", render.CurrentProjectionMatrix);
        shader.UniformMatrix("modelViewMatrix", render.CameraMatrixOriginf);
        shader.Uniform("rgbaFogIn", capi.Ambient.BlendedFogColor);
        shader.Uniform("rgbaAmbientIn", capi.Ambient.BlendedAmbientColor);
        shader.Uniform("fogDensityIn", capi.Ambient.BlendedFogDensity);
        shader.Uniform("fogMinIn", capi.Ambient.BlendedFogMin);
        shader.Uniform("horizonFog", capi.Ambient.BlendedCloudDensity);
        shader.Uniform("sunPosition", calendar.SunPositionNormalized);
        shader.Uniform("dayLight", calendar.DayLightStrength);
        shader.Uniform("nearEdge", nearEdge);
        // Everything closer than the edge is left out, so it can start to measure a bit before that
        float ownNear = (picture ??= new FarPicture(capi.Logger)).Begin(Smooth, PictureKey()) ? GameMath.Clamp(nearEdge * 0.03f, 0.5f, 8f) : 0;
        shader.Uniform("ownNear", ownNear);
        shader.Uniform("dotSize", 2 / render.CurrentProjectionMatrix[5] / Math.Max(1, render.FrameBuffers[(int)EnumFrameBuffer.Primary].Height));
        // Open land isn't lit fully in this game
        var levels = capi.World.SunLightLevels;
        shader.Uniform("sunlight", levels?.Length > capi.World.SunBrightness ? levels[capi.World.SunBrightness] : 1f);
        shader.Uniform("farEdge", far);
        shader.Uniform("under", under);
        shader.Uniform("wideCell", 0f);
        shader.Uniform("bent", Curve.Bend);
        shader.Uniform("recentWarmth", recentWarmth);
        shader.Uniform("seaColor", new Vec4f(sea.R / 255f, sea.G / 255f, sea.B / 255f, sea.Tinted / 255f));
        shader.Uniform("iceColor", new Vec4f((float)ice.R / 255, (float)ice.G / 255, (float)ice.B / 255, (float)ice.Solid));
        shader.Uniform("waterSolid", (float)waterSolid);
        OtherShaders.Update();
        shader.Uniform("mirror", SeaMirror.Works ? 0f : OtherShaders.Mirror);
        shader.Uniform("otherMirror", SeaMirror.Works ? OtherShaders.Mirror : 0f);
        shader.Uniform("onlySea", 0f);
        shader.Uniform("seaFlags", sea.Colors | FarMesher.WaterFlag | FarMesher.SunkFlag);
        airFrom += (ownEnd - airFrom) * 0.03f;
        shader.Uniform("airFrom", airFrom);
        // At the horizon more than half of the land has become air, also when that is close by
        shader.Uniform("hazeReach", Math.Max(2200, Math.Min(far, Curve.Horizon) - airFrom) / 1.2f / Math.Max(Haze, 0.001f));
        bool clouds = Clouds.ForFarLand(out int cloudMap, out int cloudColours, out var cloudMiddle, out int cloudSquares, out float cover);
        shader.Uniform("cloudSquares", clouds ? (float)cloudSquares : 0f);
        if (clouds)
        {
            shader.Uniform("cloudMiddle", cloudMiddle);
            // None at night, and hardly any when the sky is full of clouds
            shader.Uniform("cloudShade", !Clouds.Shadows ? 0f : 0.45f * (1 - cover * cover) * GameMath.SmoothStep(GameMath.Clamp((calendar.SunPositionNormalized.Y - 0.02f) / 0.2f, 0, 1)));
            var units = ((ShaderProgramBase)shader).textureLocations;
            shader.BindTexture2D("cloudMap", cloudMap, units.TryGetValue("cloudMap", out int unit) ? unit : 1);
            shader.Uniform("cloudsInWater", cloudColours != 0 && units.TryGetValue("cloudColours", out unit) ? 1f : 0f);
            if (cloudColours != 0 && units.ContainsKey("cloudColours")) shader.BindTexture2D("cloudColours", cloudColours, unit);
        }
        shader.BindTexture2D("terrainTexLinear", colorTexture, 0);
        render.GlToggleBlend(false);
        render.GLEnableDepthTest();
        render.GLDepthMask(true);
        render.GlEnableCullFace();
        try
        {
            if (under > 0)
            {
                // Far land always covers it, also where that has a valley and this doesn't know about it
                if (ownNear > 0) picture.Behind(true);
                else render.GLDepthMask(false);
                CarefulWide(() => wide.Draw(shader, cameraX, cameraY, cameraZ, (x, z, size, top) => CanSee(x, z, size, top - cameraY, cameraY)));
                if (ownNear > 0) picture.Behind(false);
                else render.GLDepthMask(true);
            }
            DrawAll(cameraX, cameraY, cameraZ);
        }
        finally
        {
            shader.Stop();
            if (ownNear > 0)
            {
                bool deep = BehindWater(cameraY, far);
                mark = mark.Part("far land squares");
                picture.End(ownNear, render.CurrentProjectionMatrix, deep ? behind : null, seaShape, toWorld);
                mark.Part("far land putting in");
            }
        }
        seaReady = true;
        (lastX, lastY, lastZ) = (cameraX, cameraY, cameraZ);
    }

    long pickedAt;
    double pickedX, pickedZ;
    int pickedLid;
    float pickedFar;

    /// <summary>
    /// Chooses what to draw. That hardly changes from one frame to the next, so it isn't done again in each of them, but next to
    /// a pole land turns, comes up or goes down with every step.
    /// </summary>
    void PickAll(double cameraX, double cameraZ, float far)
    {
        long now = capi.ElapsedMilliseconds;
        int lid = Globe.LidAt(cameraZ);
        if (pickedAt != 0 && now - pickedAt < (cameIn ? 8 : 50) && !turning && lid == pickedLid && far == pickedFar && Math.Abs(cameraX - pickedX) < Slack && Math.Abs(cameraZ - pickedZ) < Slack) return;
        (pickedAt, pickedX, pickedZ, pickedLid, pickedFar) = (now, cameraX, cameraZ, lid, far);
        drawing.Clear();
        turning = cameIn = false;
        int biggest = FarSection.Blocks(FarSection.Levels - 1);
        for (int i = 0; i < biggestPlaces.Count; i++)
        {
            var place = biggestPlaces[i];
            foreach (var view in ViewsOf((place.X + 0.5) * biggest, (place.Z + 0.5) * biggest, cameraX, cameraZ, far))
            {
                int before = drawing.Count;
                Pick(place, view, cameraX, cameraZ, far);
                turning |= drawing.Count > before && (view.Polar || view.Left.Used || view.Right.Used);
            }
        }
    }
    bool turning;
    /// <summary>While land is coming in there is more to ask for right away.</summary>
    bool cameIn;
    /// <summary>In blocks: how far you can go before it chooses again.</summary>
    const int Slack = 8;

    /// <summary>Changes when the game draws into something else, for example with another size of the window.</summary>
    long PictureKey() => capi.Render.FrameBuffers[(int)EnumFrameBuffer.Primary] is { } main ? HashCode.Combine(main.FboId, main.Width, main.Height) | 1L << 40 : 0;

    readonly Vec4f behind = new(), seaShape = new();
    readonly float[] toWorld = new float[16];

    /// <summary>What you see through the game's water where its floor isn't drawn: the same dark as over deep ground. False for nothing.</summary>
    bool BehindWater(double cameraY, float far)
    {
        var render = capi.Render;
        var uniforms = render.ShaderUniforms;
        float bend = Curve.Bend, above = (float)(cameraY - capi.World.SeaLevel);
        if (bend <= 0 || above < 1 || uniforms.CameraUnderwater > 0.7f || Space.CoversLand) return false;
        Mat4f.Mul(toWorld, render.CurrentProjectionMatrix, render.CameraMatrixOriginf);
        if (Mat4f.Invert(toWorld, toWorld) == null) return false;
        // As in SeaMirror.cs
        float horizon = MathF.Sqrt(256 * bend * bend + 4 * bend * above) - 16 * bend, end = 0.97f * far;
        if (8 + horizon / (2 * bend) > end) horizon = (above + bend * (end - 8) * (end - 8)) / end;
        seaShape.Set(bend, above, horizon + 0.002f, 1.3f * nearEdge);
        var murk = uniforms.WaterMurkColor;
        var fog = capi.Ambient.BlendedFogColor;
        // In thick fog the game shows less of that dark, too
        float thick = GameMath.Clamp(14 * capi.Ambient.BlendedFogDensity, 0, 1), dark = 0.4f * (1 - thick);
        behind.Set(murk.R * dark + fog.R * thick, murk.G * dark + fog.G * thick, murk.B * dark + fog.B * thick, 1);
        return true;
    }

    /// <summary>What the last frame looked like, to draw only its sea once more.</summary>
    bool seaReady;
    double lastX, lastY, lastZ;

    /// <summary>The shape of the sea in this frame: the bend, how high the camera is above it and where it ends. False if there is none.</summary>
    internal bool SeaNow(Vec4f sea, Vec2f depths)
    {
        float far = Furthest;
        if (broken || !ready || Curve.Bend <= 0 || Space.CoversLand || far <= ClientSettings.ViewDistance * Overlap) return false;
        (sea.X, sea.Y, sea.Z, sea.W) = (Curve.Bend, (float)(lastY - capi.World.SeaLevel), far, 0);
        var projection = capi.Render.CurrentProjectionMatrix;
        (depths.X, depths.Y) = (projection[10], projection[14]);
        return true;
    }

    /// <summary>Only the sea of far land, as it was just drawn, into whatever is being drawn to now. False if there is none.</summary>
    internal bool DrawSea(int dotsHigh)
    {
        if (!seaReady || broken || !ready || shader == null) return false;
        // Once for each picture
        seaReady = false;
        shader.Use();
        try
        {
            shader.Uniform("onlySea", 1f);
            shader.Uniform("ownNear", 0f);
            shader.Uniform("dotSize", 2 / capi.Render.CurrentProjectionMatrix[5] / Math.Max(1, dotsHigh));
            DrawAll(lastX, lastY, lastZ);
            if (wide.Edge > 0) CarefulWide(() => wide.Draw(shader, lastX, lastY, lastZ, (x, z, size, top) => CanSee(x, z, size, top - lastY, lastY)));
        }
        finally { shader.Stop(); }
        return true;
    }

    void MakeRound()
    {
        long now = capi.ElapsedMilliseconds;
        float step = Math.Min(now - roundedSince, 100) / 1500f;
        roundedSince = now;
        for (int i = 0; i < 2; i++) slowly[i] = Math.Min(1, slowly[i] + (cornerLand[i] ? step : 0));
    }

    void DrawAll(double cameraX, double cameraY, double cameraZ)
    {
        int squares = 0;
        // Telling the graphics card something costs time, and most of it is the same for one square after another
        var where = ((ShaderProgramBase)shader).uniformLocations;
        int middleAt = where["middle"], turnAt = where["turn"], sizeAt = where["size"], temperaturesAt = where["temperatures"], rainsAt = where["rains"], leftAt = where["leftEnd"], rightAt = where["rightEnd"], bandAt = where["bandEnd"], roundedAt = where["rounded"];
        MakeRound();
        // The wide view is never made round, and it was drawn before this
        GL.Uniform4(roundedAt, 0f, 0f, 0f, 0f);
        bool lastRound = false;
        for (int i = 0; i < MostTwins; i++) (nearerAt[i], shownAt[i]) = (where["nearer" + i], where["shown" + i]);
        int lastSize = -1, lastTwins = MostTwins;
        (float, float) lastTurn = default;
        bool lastLeft = true, lastRight = true, lastBand = true, first = true;
        foreach (var drawn in drawing)
        {
            var place = drawn.Place;
            if (place.Mesh == null) continue;
            int size = FarSection.Blocks(place.Level);
            float x = (float)(drawn.X - cameraX), z = (float)(drawn.Z - cameraZ);
            int lid = Globe.Islands ? Globe.LidAt((place.Z + 0.5) * size) : 0;
            float round = lid == 0 ? 0 : slowly[lid > 0 ? 0 : 1];
            var turn = drawn.View.Turn;
            if (round > 0) round *= (float)Roundness(cameraX, cameraZ, lid > 0, Math.Min(Wanted, Globe.Period / 2f));
            float wide = (drawn.View.Swing.Used ? 1.42f * size : size) + (round > 0 ? 0.6f * Globe.Lid : 0);
            if (!CanSee(x, z, wide, place.Highest - cameraY, cameraY)) continue;
            GL.Uniform3(middleAt, x, (float)-cameraY, z);
            if (turn != lastTurn) GL.Uniform2(turnAt, turn.Cos, turn.Sin);
            lastTurn = turn;
            if (size != lastSize) GL.Uniform1(sizeAt, (float)size);
            lastSize = size;
            if (place.Climates != climates)
            {
                int step = 1 << place.Level, px = place.X * step, pz = place.Z * step;
                (place.NorthWest, place.NorthEast) = (ClimateAt(px, pz, step), ClimateAt(px + step, pz, step));
                (place.SouthWest, place.SouthEast) = (ClimateAt(px, pz + step, step), ClimateAt(px + step, pz + step, step));
                place.Climates = climates;
            }
            int nw = place.NorthWest, ne = place.NorthEast, sw = place.SouthWest, se = place.SouthEast;
            GL.Uniform4(temperaturesAt, (nw >> 8) / 255f, (ne >> 8) / 255f, (sw >> 8) / 255f, (se >> 8) / 255f);
            GL.Uniform4(rainsAt, (nw & 255) / 255f, (ne & 255) / 255f, (sw & 255) / 255f, (se & 255) / 255f);
            var view = drawn.View;
            if (view.Left.Used || lastLeft || first) SendCut(leftAt, view.Left, cameraX, cameraZ);
            if (view.Right.Used || lastRight || first) SendCut(rightAt, view.Right, cameraX, cameraZ);
            if (view.Band.Used || lastBand || first) SendCut(bandAt, view.Band, cameraX, cameraZ);
            (lastLeft, lastRight, lastBand, first) = (view.Left.Used, view.Right.Used, view.Band.Used, false);
            int twins = FindTwins(view, drawn.X, drawn.Z, size);
            for (int i = 0; i < Math.Max(twins, lastTwins); i++)
            {
                SendTwin(nearerAt[i], i < twins ? closeTwins[i].Nearer : default, cameraX, cameraZ);
                SendTwin(shownAt[i], i < twins ? closeTwins[i].Shown : default, cameraX, cameraZ);
            }
            lastTwins = twins;
            if (round > 0)
            {
                // First only its sea, all over the square and also where its land is, and then the land made round on top of that
                GL.Uniform4(roundedAt, 0f, 0f, 0f, -1f);
                lastRound = true;
                FastMesh.Draw(place.Mesh, ref place.Ready);
                squares++;
                if (place.Highest <= capi.World.SeaLevel) continue;
                var (poleX, poleZ) = view.To(Globe.LidWest + Globe.Lid / 2.0, Globe.LidNorth(lid > 0) + Globe.Lid / 2.0);
                GL.Uniform4(roundedAt, (float)(poleX - cameraX), (float)(poleZ - cameraZ), (float)RoundFrom(view.Swing), round);
            }
            else if (lastRound)
            {
                GL.Uniform4(roundedAt, 0f, 0f, 0f, 0f);
                lastRound = false;
            }
            FastMesh.Draw(place.Mesh, ref place.Ready);
            squares++;
        }
        FastMesh.Done();
        if (lastRound) GL.Uniform4(roundedAt, 0f, 0f, 0f, 0f);
        // The wide view uses the same shader
        for (int i = 0; i < lastTwins; i++) SendTwin(nearerAt[i], default, cameraX, cameraZ);
        Smoothness.Count("far squares drawn", squares);
    }

    /// <summary>As many as the shader has room for.</summary>
    const int MostTwins = 3;
    readonly int[] nearerAt = new int[MostTwins], shownAt = new int[MostTwins];
    readonly Twin[] closeTwins = new Twin[MostTwins];

    /// <summary>The lines that go through a square, or have it on their far side. Usually there are none.</summary>
    int FindTwins(View view, double x, double z, int size)
    {
        if (view.Twins == null) return 0;
        int found = 0;
        foreach (var twin in view.Twins)
        {
            if (!twin.Nearer.Used) continue;
            double inside = twin.Inside(x, z);
            if (inside > 0.71 * size + Shore) continue;
            int at = found;
            while (at > 0 && closeTwins[at - 1].Inside(x, z) > inside) at--;
            if (at == MostTwins) continue;
            if (found < MostTwins) found++;
            for (int i = found - 1; i > at; i--) closeTwins[i] = closeTwins[i - 1];
            closeTwins[at] = twin;
        }
        return found;
    }

    static void SendTwin(int at, Cut cut, double cameraX, double cameraZ)
    {
        if (cut.Used) GL.Uniform4(at, (float)cut.OutX, (float)cut.OutZ, (float)cut.Inside(cameraX, cameraZ), (float)Shore);
        else GL.Uniform4(at, 0f, 0f, 0f, 0f);
    }

    static void SendCut(int at, Cut cut, double cameraX, double cameraZ)
    {
        if (cut.Used) GL.Uniform4(at, (float)cut.OutX, (float)cut.OutZ, (float)cut.Inside(cameraX, cameraZ), (float)cut.Shore);
        else GL.Uniform4(at, 0f, 0f, 1f, 0f);
    }

    /// <summary>Whether any part of a square can be on the screen, also after bending down.</summary>
    /// <summary>Whether the north and the south pole have an island that goes into the corners of their square.</summary>
    readonly bool[] cornerLand = new bool[2];
    /// <summary>From 0 to 1 for each of them, so that it doesn't change all at once while the island is still coming in.</summary>
    readonly float[] slowly = new float[2];
    long roundedSince;

    /// <summary>Whether there is land in the corners of a polar area, outside the circle. The corner of the square is given, in blocks on the map.</summary>
    public static bool LandInCorner(FarMesh mesh, double x, double z, int seaLevel)
    {
        if (!Globe.Islands || mesh == null || Globe.LidAt(z + 1) == 0) return false;
        double least = Globe.Lid / 2.0 * 1.03;
        for (int i = 0; i < mesh.Xyz.Length; i += 3)
        {
            if (mesh.Xyz[i + 1] < seaLevel + 1) continue;
            var (dx, dz) = Globe.PoleOffset(x + mesh.Xyz[i], z + mesh.Xyz[i + 2]);
            if (Math.Abs(dx) <= Globe.Lid / 2.0 && Math.Abs(dz) <= Globe.Lid / 2.0 && dx * dx + dz * dz > least * least) return true;
        }
        return false;
    }

    /// <summary>
    /// How much a polar area is made round. It is a square, and a big island in it has corners that would swing around while you
    /// go past. On a real globe it would be round. It has to be what it really is once you get there.
    /// </summary>
    public static double Roundness(double cameraX, double cameraZ, bool north, double far)
    {
        if (!Globe.Islands || Globe.LidAt(cameraZ) != 0) return 0;
        double half = Globe.Lid / 2.0, past = (north ? cameraZ - Globe.North : Globe.South - cameraZ) - 2 * Globe.Margin, room = Math.Min(240, half / 2);
        return Smoothly((past - 0.25 * room) / (0.75 * room)) * Smoothly((far - past - 2.42 * half) / half);
    }

    /// <summary>
    /// Up to how far away land stays where it is, because the game may draw it itself. Once the square is turned towards you
    /// that wouldn't fit anyway, and near a corner it would only leave a long thin point.
    /// </summary>
    public static double RoundFrom(Swing swing) => GameSight * (1 - Smoothly(Math.Abs(swing.Sin) * 1.4143));

    static double Smoothly(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);

    /// <summary>
    /// Where land of a polar area is drawn, as in farland.vsh: the square around the pole becomes a circle. What the game itself may
    /// draw stays where it is. All seen from the camera, with the turn of the view.
    /// </summary>
    public static (double X, double Z) Rounded(double x, double z, double poleX, double poleZ, double cos, double sin, double from, double amount)
    {
        double dx = x - poleX, dz = z - poleZ, r = Math.Sqrt(dx * dx + dz * dz);
        double most = Math.Max(Math.Abs(dx * cos + dz * sin), Math.Abs(dz * cos - dx * sin));
        double part = 1 - amount * Smoothly((Math.Sqrt(x * x + z * z) - from) / 96) * (1 - most / Math.Max(r, 1));
        return (poleX + dx * part, poleZ + dz * part);
    }

    bool CanSee(float x, float z, float size, double top, double cameraY)
    {
        double away = Math.Sqrt(x * x + z * z) + size;
        double low = -cameraY - Curve.Drop(away, Curve.Bend) - 5, half = size / 2 + 8;
        var view = capi.Render.CameraMatrixOriginf;
        var projection = capi.Render.CurrentProjectionMatrix;
        int left = 0, right = 0, above = 0, below = 0, behind = 0;
        for (int i = 0; i < 8; i++)
        {
            double px = x + ((i & 1) == 0 ? -half : half), py = (i & 2) == 0 ? low : top, pz = z + ((i & 4) == 0 ? -half : half);
            double vx = view[0] * px + view[4] * py + view[8] * pz, vy = view[1] * px + view[5] * py + view[9] * pz, vz = view[2] * px + view[6] * py + view[10] * pz;
            double cx = projection[0] * vx + projection[8] * vz, cy = projection[5] * vy + projection[9] * vz, w = -vz;
            if (cx < -w) left++;
            if (cx > w) right++;
            if (cy < -w) below++;
            if (cy > w) above++;
            if (w < 0) behind++;
        }
        return left < 8 && right < 8 && above < 8 && below < 8 && behind < 8;
    }
}
