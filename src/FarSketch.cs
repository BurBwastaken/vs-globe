using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>A player asks for far land nobody has been to. X and Z count squares of 16 x 16 chunk columns.</summary>
[ProtoContract]
public class SketchRequest
{
    [ProtoMember(1)] public int X;
    [ProtoMember(2)] public int Z;
    /// <summary>One bit for each column that is wanted.</summary>
    [ProtoMember(3)] public byte[] Columns;
    /// <summary>How fine it has to be: 0, 1 or 2 for cells of 2, 4 or 8 blocks. Land from another mod is always made as 0.</summary>
    [ProtoMember(4)] public int Level;
}

[ProtoContract]
public class SketchReply
{
    [ProtoMember(1)] public int X;
    [ProtoMember(2)] public int Z;
    /// <summary>Four squares of 8 x 8 columns, the way FarSection writes them.</summary>
    [ProtoMember(3)] public byte[] NorthWest;
    [ProtoMember(4)] public byte[] NorthEast;
    [ProtoMember(5)] public byte[] SouthWest;
    [ProtoMember(6)] public byte[] SouthEast;
    /// <summary>For every 4 x 4 columns, as FarLand keeps it.</summary>
    [ProtoMember(7)] public int[] Climate;
    [ProtoMember(8)] public int Level;
    /// <summary>Straight from the seed. Then a lot can be asked for at once.</summary>
    [ProtoMember(9)] public bool Quick;

    public byte[] Part(int i) => i switch { 0 => NorthWest, 1 => NorthEast, 2 => SouthWest, _ => SouthEast };
}

/// <summary>
/// Makes far land before anybody has been there. Most of the time QuickLand knows how, for many squares at once. When a mod shapes
/// the land, the game's own world generation (with that mod) makes the ground here, but only its first step, and nothing of it is kept in the world. Trees are only drawn roughly, in the
/// places where they will grow. This all happens when there is no real land to make.
/// </summary>
public class FarSketch : ModSystem
{
    public const string Channel = "vsglobe-far";
    /// <summary>Chunk columns along one side of a square, which is also how big the game's map regions are.</summary>
    public const int Side = 16;
    /// <summary>Cells of 2 blocks, for one column of chunks and for a whole square.</summary>
    const int Part = 16, Cells = Side * Part;
    /// <summary>In milliseconds. The other threads that make land have to wait for this long.</summary>
    const int Slice = 60, SliceWhenBusy = 15, BusyPause = 400, LongestWait = 100;
    const int MostWaiting = 4, MostWaitingQuick = 64;

    static readonly Type Supply = typeof(ServerMain).Assembly.GetType("Vintagestory.Server.ServerSystemSupplyChunks", true);

    // ---- The gate ----
    // The game has its own way to make the other land making threads wait, but it is only meant for once in a while. They look
    // every 15 milliseconds or more if they may go on. When they have to stop again before that, they don't notice it was a new
    // stop, are not counted, and everybody waits for each other for seconds. Here a thread that still waits just counts.
    static readonly object Gate = new();
    static bool closed;
    static int waiting;

    /// <summary>On the other threads that make land, between two pieces of it.</summary>
    static void WaitAtGate(bool onChunkthread)
    {
        if (onChunkthread || !Volatile.Read(ref closed)) return;
        lock (Gate)
        {
            if (!closed) return;
            waiting++;
            Monitor.PulseAll(Gate);
            // Never for good, whatever happens to the one that closed it
            while (closed && Monitor.Wait(Gate, 5000)) { }
            waiting--;
            Monitor.PulseAll(Gate);
        }
    }

    /// <summary>False when they are busy with something big. Then it is better to try again later.</summary>
    static bool CloseGate(int threads)
    {
        lock (Gate)
        {
            long until = Environment.TickCount64 + LongestWait;
            bool Until(System.Func<bool> ready)
            {
                while (!ready())
                {
                    long left = until - Environment.TickCount64;
                    if (left <= 0) return false;
                    Monitor.Wait(Gate, (int)left);
                }
                return true;
            }
            // First everybody goes on for a bit, so that real land is never held up for long
            if (!Until(() => waiting == 0)) return false;
            closed = true;
            if (Until(() => waiting >= threads)) return true;
            closed = false;
            Monitor.PulseAll(Gate);
            return false;
        }
    }

    static void OpenGate()
    {
        lock (Gate)
        {
            closed = false;
            Monitor.PulseAll(Gate);
        }
    }

    sealed class Job
    {
        public IServerPlayer For;
        public int X, Z, Next, Level;
        public byte[] Wanted;
        /// <summary>It didn't work the quick way.</summary>
        public bool Slowly;
        public ServerMapRegion Region;
        public readonly FarPiece[] Pieces = new FarPiece[Side * Side];
        /// <summary>For each cell of 4 x 4 blocks: top, bottom and block of the trees.</summary>
        public readonly (int Top, int Bottom, int Block)[] Trees = new (int, int, int)[Cells * Cells];
        /// <summary>Cells close to a tree. The game puts another kind of soil there.</summary>
        public readonly bool[] Floor = new bool[Cells * Cells];
        public Action<SketchReply, FarPiece[]> Done;
    }

    static FarSketch instance;
    /// <summary>For tests: how long each step took, in milliseconds.</summary>
    public readonly Dictionary<string, double> Times = new();
    public int Made;
    /// <summary>For tests: how often the other threads were too busy.</summary>
    public int Missed { get; private set; }
    /// <summary>For tests: every tree.</summary>
    public List<(int X, int Y, int Z, string Kind, float Size)> Planted;

    ICoreServerAPI api;
    ServerMain server;
    IServerNetworkChannel channel;
    readonly ConcurrentQueue<Job> jobs = new();
    Job job;
    long lastSlice;
    bool broken;

    object supply, chunkThread;
    System.Func<int, int, long, ITreeAttribute, bool, ServerMapRegion> regionOf;
    System.Func<int, int, ServerMapRegion, ServerMapChunk> mapChunkOf;
    Action<ServerMapChunk, ChunkColumnLoadRequest> newColumn;
    AccessTools.FieldRef<object, bool> peeking;
    AccessTools.FieldRef<object, Dictionary<long, ServerMapRegion>> peekingRegions;
    object peekingColumns;
    MethodInfo addColumn, removeColumn;
    List<ChunkColumnGenerationDelegate> steps;
    FarKind[] kinds;
    WgenTreeSupplier trees;
    TreeGenProperties treeSettings;
    Gardener gardener;
    float forestMod;
    GenTerra terra;
    int forestFloor;
    static readonly AccessTools.FieldRef<GenTerra, int> TerraThreads = AccessTools.FieldRefAccess<GenTerra, int>("maxThreads");

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(Patches.Need(Supply, "OnSeparateThreadTick"), postfix: new HarmonyMethod(typeof(FarSketch), nameof(AfterTick)));
        harmony.Patch(RoundTerrain.ColumnMethod(), prefix: new HarmonyMethod(typeof(FarSketch), RoundTerrain.ColumnMethod().ReturnType == typeof(void) ? nameof(OnlyWhatIsSeen) : nameof(OnlyWhatIsSeenHandedOn)));
        harmony.Patch(Patches.Need(Supply, "PauseWorldgenThreadIfRequired"), prefix: new HarmonyMethod(typeof(FarSketch), nameof(WaitAtGate)));
        // A changed version of the game can have more than one of these
        foreach (var make in Supply.GetMethods(AccessTools.allDeclared))
            if (make.Name == "PopulateChunk" && !make.ContainsGenericParameters) harmony.Patch(make, postfix: new HarmonyMethod(typeof(FarSketch), nameof(MadeRealLand)));
    }

    /// <summary>Which columns of blocks are looked at while a sketch is made. Null while the game makes real land.</summary>
    static volatile bool[] seen;
    static readonly bool[] EverySecond = Enumerable.Range(0, 1024).Select(i => (i & 33) == 0).ToArray();

    /// <summary>
    /// Shaping the ground takes most of the time, for every one of the 32 x 32 columns of blocks. Far land only looks at every second
    /// one in both directions. What is in the others then is left over from before, and nobody looks at it.
    /// </summary>
    static bool OnlyWhatIsSeen(int __0) => IsSeen(__0);
    /// <summary>Since 1.23 each column hands on what it found out about the layers to the next.</summary>
    static bool OnlyWhatIsSeenHandedOn(int __0, object __2, ref object __result)
    {
        if (IsSeen(__0)) return true;
        __result = __2;
        return false;
    }
    public static bool IsSeen(int column) => seen is not { } some || some[column];

    /// <summary>When the last real land was made. Land at the edge keeps waiting for its neighbours, so the number that waits says nothing.</summary>
    static long lastReal;
    static void MadeRealLand() => Volatile.Write(ref lastReal, Environment.TickCount64);

    public override void StartServerSide(ICoreServerAPI sapi)
    {
        api = sapi;
        server = (ServerMain)sapi.World;
        instance = this;
        channel = sapi.Network.RegisterChannel(Channel).RegisterMessageType<SketchRequest>().RegisterMessageType<SketchReply>().SetMessageHandler<SketchRequest>(OnRequest);
    }

    public override void Dispose()
    {
        if (instance == this) instance = null;
        quickJobs.CompleteAdding();
    }

    void OnRequest(IServerPlayer player, SketchRequest asked)
    {
        if (!Globe.Enabled || broken || asked.Columns?.Length != Side * Side / 8 || asked.X < 0 || asked.Z < 0
            || asked.X * Side * 32 >= server.WorldMap.MapSizeX || asked.Z * Side * 32 >= server.WorldMap.MapSizeZ
            || jobs.Count(waiting => waiting.For == player) + quickJobs.Count(waiting => waiting.For == player) >= (quick == null ? MostWaiting : MostWaitingQuick)) return;
        Make(asked.X, asked.Z, asked.Columns, player, (reply, _) =>
        {
            if (player.ConnectionState == EnumClientState.Playing) channel.SendPacket(reply, player);
        }, asked.Level);
    }

    public void Make(int x, int z, byte[] columns, IServerPlayer player, Action<SketchReply, FarPiece[]> done, int level = 0, bool slowly = false) =>
        jobs.Enqueue(new Job { X = x, Z = z, Wanted = columns, For = player, Done = done, Level = Math.Clamp(level, 0, FarSection.Levels - 1), Slowly = slowly });

    // ---- Straight from the seed, on threads of its own ----

    /// <summary>Null when a mod shapes the land here, or before the first square is asked for.</summary>
    QuickLand quick;
    internal QuickLand Quick => quick;
    internal Gardener NewGardener() => trees == null ? null : new Gardener(trees, Versions.Seed(api));
    readonly BlockingCollection<Job> quickJobs = new();
    /// <summary>Set to turn this off, for tests that compare.</summary>
    public static bool AlwaysAskTheGame { get; set; }
    /// <summary>For tests: how many squares are done.</summary>
    public int Squares;

    /// <summary>Whether players are waiting for far land.</summary>
    public bool Busy => quickJobs.Count > 0 || !jobs.IsEmpty;

    void StartQuick(IWorldGenHandler handler)
    {
        if (AlwaysAskTheGame) return;
        try { quick = QuickLand.For(api, handler); }
        catch (Exception e) { api.Logger.Warning("[vsglobe] Far land can't be made straight from the seed here, so it comes slower: {0}", e.Message); }
        if (quick == null) return;
        // The game itself needs a few cores as well
        int threads = Math.Clamp(Environment.ProcessorCount - 4, 1, 12);
        for (int i = 0; i < threads; i++) new Thread(QuickLoop) { IsBackground = true, Name = "vsglobe-quick" + i, Priority = ThreadPriority.BelowNormal }.Start();
    }

    void QuickLoop()
    {
        var worker = new QuickLand.Worker(quick);
        var surfaces = new QuickLand.Surface[Part * Part];
        var plants = trees == null ? null : new Gardener(trees, Versions.Seed(api));
        foreach (var job in quickJobs.GetConsumingEnumerable())
        {
            if (job.For != null && job.For.ConnectionState != EnumClientState.Playing) continue;
            try
            {
                if (HeightsMissing(job))
                {
                    // First something else
                    Thread.Sleep(20);
                    quickJobs.TryAdd(job);
                    continue;
                }
                Square(job, worker, surfaces, plants);
            }
            catch (InvalidOperationException) when (quickJobs.IsAddingCompleted) { return; }
            catch (Exception e)
            {
                api.Logger.Warning("[vsglobe] Far land at {0}, {1} has to come from the game itself: {2}", job.X, job.Z, e);
                job.Slowly = true;
                jobs.Enqueue(job);
            }
        }
    }

    void Square(Job job, QuickLand.Worker worker, QuickLand.Surface[] surfaces, Gardener plants)
    {
        long start = Stopwatch.GetTimestamp();
        var area = quick.At(job.X, job.Z);
        job.Region = area.Region;
        Timed("region", start);
        int apart = FarSection.CellBlocks(job.Level), side = 32 / apart, scale = Part / side;
        var heights = new ushort[1024];
        double shaping = 0, planting = 0;
        for (int index = 0; index < Side * Side; index++)
        {
            int cx = job.X * Side + index % Side, cz = job.Z * Side + index / Side;
            if ((job.Wanted[index / 8] >> index % 8 & 1) == 0 || cx >= server.WorldMap.ChunkMapSizeX || cz >= server.WorldMap.ChunkMapSizeZ || !Globe.IsRealChunk(cx, cz)) continue;
            start = Stopwatch.GetTimestamp();
            worker.Look(area, cx, cz, apart, surfaces);
            job.Pieces[index] = PieceOf(surfaces, side);
            shaping += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            if (plants != null)
            {
                int CellAt(int column) => column / 64 / scale * side + column % 32 / 2 / scale;
                for (int cell = 0; cell < Part * Part; cell++)
                {
                    int column = cell / Part * 64 + cell % Part * 2;
                    heights[column] = (ushort)Math.Max(surfaces[CellAt(column)].Top, Math.Max(surfaces[CellAt(column)].WaterTop, server.SeaLevel - 1));
                }
                PlantTrees(job, index, cx, cz, plants, (y, column, layer) =>
                {
                    ref var here = ref surfaces[CellAt(column)];
                    if (layer == BlockLayersAccess.Fluid) return api.World.Blocks[y > here.Top && y < Math.Max(server.SeaLevel, here.WaterTop + 1) ? here.Water : 0];
                    return api.World.Blocks[y > here.Top ? 0 : y == here.Top ? here.First : y == here.Top - 1 ? here.Second : here.Rock];
                }, heights);
            }
            planting += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Interlocked.Increment(ref Made);
        }
        lock (Times)
        {
            Times["shaping"] = Times.GetValueOrDefault("shaping") + shaping;
            Times["trees"] = Times.GetValueOrDefault("trees") + planting;
        }
        start = Stopwatch.GetTimestamp();
        var reply = Finish(job);
        reply.Quick = true;
        Timed("packing", start);
        Interlocked.Increment(ref Squares);
        server.EnqueueMainThreadTask(() => job.Done(reply, job.Pieces));
    }

    /// <summary>The same as FarCapture would make of the real land.</summary>
    FarPiece PieceOf(QuickLand.Surface[] surfaces, int side)
    {
        var runs = new List<ulong>(Part * Part * 3);
        var start = new ushort[Part * Part + 1];
        int scale = Part / side;
        Span<int> layers = stackalloc int[4];
        for (int cell = 0; cell < Part * Part; cell++)
        {
            ref var here = ref surfaces[cell / Part / scale * side + cell % Part / scale];
            if (here.Water != 0) runs.Add(FarPiece.Pack(here.Water, Math.Max(server.SeaLevel, here.WaterTop + 1), 1));
            else
            {
                layers[0] = here.First;
                layers[1] = here.Second;
                layers[2] = here.Third;
                layers[3] = here.Rock;
                int block = 0, top = here.Top + 1;
                for (int i = 0; i < 4; i++)
                {
                    if (kinds[layers[i]] != FarKind.Ground || layers[i] == block) continue;
                    int y = here.Top + 1 - i;
                    if (block != 0 && top > y && y > 1)
                    {
                        runs.Add(FarPiece.Pack(block, top, y));
                        top = y;
                    }
                    block = layers[i];
                }
                if (block != 0 && top > 1) runs.Add(FarPiece.Pack(block, top, 1));
            }
            start[cell + 1] = (ushort)runs.Count;
        }
        return new FarPiece(runs.ToArray(), start) { Sketch = true };
    }

    static bool HeightsMissing(Job job) => Planet.Current?.Real?.Prepare((job.X + 0.5) * Side * 32, (job.Z + 0.5) * Side * 32, Side * 16 + 128) == false;

    /// <summary>Picks trees like the game does. Each thread has its own, because the game's remembers things while it picks.</summary>
    internal sealed class Gardener
    {
        public readonly WgenTreeSupplier Trees;
        public readonly LCGRandom Random;

        public Gardener(WgenTreeSupplier from, long seed)
        {
            Trees = (WgenTreeSupplier)AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(from, null);
            AccessTools.Field(typeof(WgenTreeSupplier), "distances").SetValue(Trees, new Dictionary<TreeVariant, float>());
            Random = new LCGRandom(seed - 87698);
        }
    }

    // ---- On the thread that makes land ----

    static void AfterTick(object __instance)
    {
        var self = instance;
        if (self == null || self.broken || self.job == null && self.jobs.IsEmpty || self.api.Server.CurrentRunPhase != EnumServerRunPhase.RunGame || self.server.Suspended) return;
        try { self.Work(__instance); }
        catch (Exception e)
        {
            self.broken = true;
            self.api.Logger.Error("[vsglobe] Can't make far land ahead of time here, so it shows up when you have been there:");
            self.api.Logger.Error(e);
        }
    }

    void Work(object from)
    {
        if (supply != from) SetUp(from);
        if (quick != null)
        {
            int count = jobs.Count;
            while (count-- > 0 && jobs.TryDequeue(out var next))
            {
                if (next.Slowly) jobs.Enqueue(next);
                else if (!quickJobs.IsAddingCompleted) quickJobs.Add(next);
            }
            if (job == null && jobs.IsEmpty) return;
        }
        long now = Environment.TickCount64;
        bool busy = now - Volatile.Read(ref lastReal) < BusyPause;
        if (busy && now - lastSlice < BusyPause) return;

        int others = (int)AccessTools.Field(chunkThread.GetType(), "additionalWorldGenThreadsCount").GetValue(chunkThread);
        if (others > 0 && !CloseGate(others))
        {
            Missed++;
            lastSlice = Environment.TickCount64;
            Volatile.Write(ref lastReal, lastSlice);
            return;
        }
        try
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < (busy ? SliceWhenBusy : Slice) && Step()) { }
        }
        finally
        {
            OpenGate();
            lastSlice = Environment.TickCount64;
        }
    }

    internal void SetUp(object from)
    {
        chunkThread = AccessTools.Field(Supply, "chunkthread").GetValue(from);
        var type = chunkThread.GetType();
        T Private<T>(string name) where T : Delegate => Patches.Need(Supply, name).CreateDelegate<T>(from);
        regionOf = Versions.RegionMaker(from);
        mapChunkOf = Private<System.Func<int, int, ServerMapRegion, ServerMapChunk>>("CreateMapChunk");
        newColumn = Private<Action<ServerMapChunk, ChunkColumnLoadRequest>>("GenerateNewChunkColumn");
        peeking = AccessTools.FieldRefAccess<bool>(type, "peekMode");
        peekingRegions = AccessTools.FieldRefAccess<Dictionary<long, ServerMapRegion>>(type, "peekingMapRegions");
        peekingColumns = AccessTools.Field(type, "peekingChunkColumns").GetValue(chunkThread);
        addColumn = Patches.Need(peekingColumns.GetType(), "Enqueue");
        removeColumn = Patches.Need(peekingColumns.GetType(), "Remove");
        var handler = (IWorldGenHandler)AccessTools.Field(Supply, "worldgenHandler").GetValue(from);
        // Nobody sees caves from far away
        steps = handler.OnChunkColumnGen[(int)EnumWorldGenPass.Terrain].Where(step => step.Target is not GenCaves).ToList();
        kinds = api.World.Blocks.Select(FarCapture.KindOf).ToArray();

        var plants = api.ModLoader.GetModSystem<GenVegetationAndPatches>();
        trees = plants == null ? null : (WgenTreeSupplier)AccessTools.Field(typeof(GenVegetationAndPatches), "treeSupplier").GetValue(plants);
        treeSettings = trees == null ? null : (TreeGenProperties)AccessTools.Field(typeof(WgenTreeSupplier), "treeGenProps").GetValue(trees);
        gardener = trees == null ? null : new Gardener(trees, Versions.Seed(api));
        forestMod = api.WorldManager.SaveGame.WorldConfiguration.GetString("globalForestation").ToFloat();
        forestFloor = api.World.GetBlock(new AssetLocation("forestfloor-1"))?.Id ?? 0;
        terra = api.ModLoader.GetModSystem<GenTerra>();
        supply = from;
        StartQuick(handler);
    }

    double Timed(string name, long from)
    {
        double ms = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        lock (Times) Times[name] = Times.GetValueOrDefault(name) + ms;
        return ms;
    }

    /// <summary>Makes one column, or finishes a square. False when there is nothing to do.</summary>
    bool Step()
    {
        if (job == null)
        {
            if (!jobs.TryDequeue(out job)) return false;
            if (job.For != null && job.For.ConnectionState != EnumClientState.Playing)
            {
                job = null;
                return true;
            }
            // This way the game makes all of it anyway
            job.Level = 0;
        }
        if (job.Region == null && HeightsMissing(job))
        {
            // Its heights are still being downloaded, so first something else
            jobs.Enqueue(job);
            job = null;
            return false;
        }
        long start = Stopwatch.GetTimestamp();
        if (job.Region == null)
        {
            job.Region = regionOf(job.X, job.Z, server.WorldMap.MapRegionIndex2D(job.X, job.Z), null, false);
            Timed("region", start);
            return true;
        }
        while (job.Next < Side * Side && (job.Wanted[job.Next / 8] >> job.Next % 8 & 1) == 0) job.Next++;
        if (job.Next < Side * Side)
        {
            Column(job, job.Next++);
            return true;
        }
        var reply = Finish(job);
        var (done, pieces) = (job.Done, job.Pieces);
        job = null;
        Timed("packing", start);
        server.EnqueueMainThreadTask(() => done(reply, pieces));
        return true;
    }

    void Column(Job job, int index)
    {
        int cx = job.X * Side + index % Side, cz = job.Z * Side + index / Side;
        if (cx >= server.WorldMap.ChunkMapSizeX || cz >= server.WorldMap.ChunkMapSizeZ || !Globe.IsRealChunk(cx, cz)) return;
        // The player's game needs the computer too
        if (!Shape(cx, cz, job.Region, EverySecond, Math.Max(2, Environment.ProcessorCount / 4), out var chunks, out var map)) return;

        long start = Stopwatch.GetTimestamp();
        job.Pieces[index] = FarCapture.Read(chunks, map.RainHeightMap, 0, kinds);
        Timed("reading", start);
        start = Stopwatch.GetTimestamp();
        if (trees != null) PlantTrees(job, index, cx, cz, gardener, (y, column, layer) => api.World.Blocks[chunks[y / 32].Data.GetBlockId(y % 32 * 1024 + column, layer)], map.RainHeightMap);
        Timed("trees", start);
        foreach (var chunk in chunks) chunk.Dispose();
        Made++;
    }

    internal ServerMapRegion RegionAt(int x, int z)
    {
        long start = Stopwatch.GetTimestamp();
        var region = regionOf(x, z, server.WorldMap.MapRegionIndex2D(x, z), null, false);
        Timed("region", start);
        return region;
    }

    /// <summary>Lets the game and other mods shape the ground of one column of chunks, without putting it in the world. False when that went wrong.</summary>
    internal bool Shape(int cx, int cz, ServerMapRegion region, bool[] look, int mostThreads, out IServerChunk[] chunks, out ServerMapChunk map)
    {
        long start = Stopwatch.GetTimestamp();
        map = mapChunkOf(cx, cz, region);
        long place = server.WorldMap.MapChunkIndex2D(cx, cz);
        var request = new ChunkColumnLoadRequest(place, cx, cz, 0, (int)EnumWorldGenPass.Terrain, server);
        newColumn(map, request);
        chunks = ((IChunkColumnGenerateRequest)request).Chunks;
        foreach (var chunk in chunks) chunk.Unpack();
        Timed("new column", start);

        var before = peekingRegions(chunkThread);
        lock (peekingColumns) addColumn.Invoke(peekingColumns, new object[] { request });
        peekingRegions(chunkThread) = new Dictionary<long, ServerMapRegion> { [server.WorldMap.MapRegionIndex2D(cx / Side, cz / Side)] = region };
        peeking(chunkThread) = true;
        int threads = TerraThreads(terra);
        TerraThreads(terra) = Math.Min(threads, mostThreads);
        seen = look;
        try
        {
            foreach (var step in steps)
            {
                long from = Stopwatch.GetTimestamp();
                step(request);
                Timed(step.Target?.GetType().Name ?? "other", from);
            }
            return true;
        }
        catch (Exception e)
        {
            // Just this piece stays empty until somebody goes there
            api.Logger.VerboseDebug("[vsglobe] Far land at {0}, {1}: {2}", cx, cz, e);
            return false;
        }
        finally
        {
            seen = null;
            TerraThreads(terra) = threads;
            peeking(chunkThread) = false;
            peekingRegions(chunkThread) = before;
            lock (peekingColumns) removeColumn.Invoke(peekingColumns, new object[] { place });
        }
    }

    SketchReply Finish(Job job)
    {
        var reply = new SketchReply { X = job.X, Z = job.Z, Level = job.Level, Climate = new int[16] };
        var parts = new[] { new FarPiece[64], new FarPiece[64], new FarPiece[64], new FarPiece[64] };
        for (int i = 0; i < Side * Side; i++)
        {
            int x = i % Side, z = i / Side;
            var piece = job.Pieces[i];
            if (piece == null) continue;
            piece = piece.WithTrees(
                cell => job.Trees[(z * Part + cell / Part) * Cells + x * Part + cell % Part],
                (cell, block) => job.Floor[(z * Part + cell / Part) * Cells + x * Part + cell % Part] && api.World.Blocks[block].Fertility > 0 && forestFloor > 0 ? forestFloor : block);
            for (int level = 0; level < job.Level; level++) piece = piece.Coarser(kinds);
            parts[z / 8 * 2 + x / 8][z % 8 * 8 + x % 8] = job.Pieces[i] = piece;
        }
        string NameOf(int id) => api.World.Blocks[id].Code?.ToString();
        reply.NorthWest = FarSection.Write(parts[0], NameOf);
        reply.NorthEast = FarSection.Write(parts[1], NameOf);
        reply.SouthWest = FarSection.Write(parts[2], NameOf);
        reply.SouthEast = FarSection.Write(parts[3], NameOf);

        var climate = job.Region.ClimateMap;
        for (int i = 0; i < 16; i++)
        {
            float x = i % 4 / 4f * climate.InnerSize, z = i / 4 / 4f * climate.InnerSize;
            int value = climate.GetUnpaddedColorLerped(x, z);
            reply.Climate[i] = value >> 8 & 0xFF00 | Climate.GetRainFall(value >> 8 & 255, server.SeaLevel);
        }
        return reply;
    }

    // ---- Trees ----

    /// <summary>What a kind of tree looks like from far away: parts of 2 x 2 blocks around the trunk.</summary>
    readonly ConcurrentDictionary<(ITreeGenerator, int, int), (int X, int Z, int Top, int Bottom, int Block)[]> shapes = new();
    readonly object growing = new();

    /// <summary>This goes through the same steps, with the same random numbers, as the game does in GenVegetationAndPatches.</summary>
    void PlantTrees(Job job, int index, int cx, int cz, Gardener with, System.Func<int, int, int, Block> at, ushort[] heights)
    {
        var forest = job.Region.ForestMap;
        var climate = job.Region.ClimateMap;
        if (forest == null || climate == null || forestMod <= -1) return;
        int[] Corners(IntDataMap2D of)
        {
            float size = (float)of.InnerSize / Side;
            int x1 = (int)(index % Side * size), x2 = (int)(index % Side * size + size), z1 = (int)(index / Side * size), z2 = (int)(index / Side * size + size);
            return new[] { of.GetUnpaddedInt(x1, z1), of.GetUnpaddedInt(x2, z1), of.GetUnpaddedInt(x1, z2), of.GetUnpaddedInt(x2, z2) };
        }
        int[] f = Corners(forest), c = Corners(climate);
        var rnd = with.Random;

        rnd.InitPositionSeed(cx, cz);
        if (((IMapRegion)job.Region).ShrubMap is { } shrubs) Plant(job, index, cx, cz, with, at, heights, (int)treeSettings.shrubsPerChunk.nextFloat(1, rnd), Corners(shrubs), c, false);
        rnd.InitPositionSeed(cx, cz);
        int middle = GameMath.BiLerpRgbColor(0.5f, 0.5f, c[0], c[1], c[2], c[3]);
        float rain = Climate.GetRainFall(middle >> 8 & 255, heights[528]) / 255f, warm = (middle >> 16 & 255) / 255f;
        float dry = 1 - GameMath.Clamp(2 * (1 - rain - 0.5f + 1.5f * Math.Max(warm - 0.6f, 0)), 0, 0.8f), wet = 1 + 3 * Math.Max(0, rain - 0.75f);
        Plant(job, index, cx, cz, with, at, heights, (int)(treeSettings.treesPerChunk.nextFloat(1, rnd) * dry * wet), f, c, true);
    }

    /// <summary>f is how much of the land is forest or shrubs, and c the climate, both in the four corners.</summary>
    void Plant(Job job, int index, int cx, int cz, Gardener with, System.Func<int, int, int, Block> at, ushort[] heights, int tries, int[] f, int[] c, bool big)
    {
        var random = new LCGRandom();
        for (; tries > 0; tries--)
        {
            random.SetWorldSeed(Versions.Seed(api) - 87698 + tries);
            random.InitPositionSeed(cx, cz);
            int x = random.NextInt(32), z = random.NextInt(32), column = (z & 30) * 32 + (x & 30), y = heights[column];
            if (y <= 0 || y >= server.WorldMap.MapSizeY - 15) continue;
            // Nothing grows below another tree
            int atX = (index % Side * 32 + x) / 2, atZ = (index / Side * 32 + z) / 2;
            if (job.Trees[atZ * Cells + atX].Top > 0) continue;
            Block At(int height, int layer) => at(height, column, layer);
            bool water = At(y, BlockLayersAccess.Fluid).IsLiquid();
            if (water && big)
            {
                y--;
                if (At(y, BlockLayersAccess.Fluid).IsLiquid()) y--;
            }
            if (y < 1 || At(y, BlockLayersAccess.Solid).Fertility == 0) continue;
            float part = GameMath.Clamp(GameMath.BiLerp(f[0], f[1], f[2], f[3], x / 32f, z / 32f) + forestMod * 255, 0, 255);
            if (random.NextFloat() > Math.Max(big ? 0.0025f : 0, part / 255 * (part / 255))) continue;
            int climate = GameMath.BiLerpRgbColor(x / 32f, z / 32f, c[0], c[1], c[2], c[3]);
            var tree = big ? with.Trees.GetRandomTreeGenForClimate(random, climate, (int)part, heights[column], water) : with.Trees.GetRandomShrubGenForClimate(random, climate, (int)part, heights[column]);
            if (tree == null) continue;
            // The game puts forest floor below most kinds, when there are enough trees and the soil is good
            float dense = part / 255, fertile = Climate.GetFertilityFromUnscaledTemp(climate >> 8 & 255, climate >> 16 & 255, (heights[column] - server.SeaLevel) / (float)(server.WorldMap.MapSizeY - server.SeaLevel)) / 255f;
            bool shaded = big && tree.treeGen is TreeGen && fertile > 0.25f && dense * dense * 4 * (fertile + 0.25f) > 0.4f;
            for (int dz = -5; dz <= 5 && shaded; dz++)
            {
                for (int dx = -5; dx <= 5; dx++)
                {
                    int px = atX + dx, pz = atZ + dz;
                    if (dx * dx + dz * dz < 27 && px >= 0 && pz >= 0 && px < Cells && pz < Cells) job.Floor[pz * Cells + px] = true;
                }
            }
            if (Planted != null) lock (Planted) Planted.Add((cx * 32 + x, y, cz * 32 + z, api.World.TreeGenerators.FirstOrDefault(g => g.Value == tree.treeGen).Key?.Path, tree.size));
            foreach (var (dx, dz, top, bottom, block) in ShapeOf(tree, random.NextInt(3), x % 2 + z % 2 * 2))
            {
                int px = atX + dx, pz = atZ + dz;
                if (px < 0 || pz < 0 || px >= Cells || pz >= Cells) continue;
                ref var there = ref job.Trees[pz * Cells + px];
                if (there.Top < y + top) there = (y + top, there.Top == 0 ? y + bottom : Math.Min(there.Bottom, y + bottom), block);
            }
        }
    }

    readonly ConcurrentDictionary<(ITreeGenerator, int), (int Leaves, int Area, int High)> crowns = new();

    /// <summary>What a kind of tree looks like from straight above: its leaves, over how many blocks, and how high it is.</summary>
    internal (int Leaves, int Area, int High) CrownOf(TreeGenInstance tree) => crowns.GetOrAdd((tree.treeGen, (int)Math.Round(tree.size * 4)), _ =>
    {
        var shape = ShapeOf(tree, 0, 0);
        return shape.Length == 0 ? default : (shape.GroupBy(part => part.Item5).MaxBy(group => group.Count()).Key, shape.Length * 4, shape.Max(part => part.Item3));
    });

    (int, int, int, int, int)[] ShapeOf(TreeGenInstance tree, int variant, int place)
    {
        int size = (int)Math.Round(tree.size * 4);
        if (shapes.TryGetValue((tree.treeGen, size, variant * 4 + place), out var shape)) return shape;
        // The game's trees only grow one at a time
        lock (growing) return shapes.TryGetValue((tree.treeGen, size, variant * 4 + place), out shape) ? shape : Grow(tree, size, variant, place);
    }

    (int, int, int, int, int)[] Grow(TreeGenInstance tree, int size, int variant, int place)
    {
        var into = DispatchProxy.Create<IBlockAccessor, TreeCatcher>();
        var catcher = (TreeCatcher)(object)into;
        catcher.Blocks = api.World.Blocks;
        catcher.Height = server.WorldMap.MapSizeY;
        catcher.Named = name => api.World.GetBlock(name);
        const int middle = 4096, ground = 64;
        catcher.Ground = ground;
        catcher.Soil = api.World.GetBlock(new AssetLocation("game:soil-medium-none"))?.Id ?? 0;
        var random = new LCGRandom(variant * 7919 + size);
        random.InitPositionSeed(variant, size);
        try { tree.treeGen.GrowTree(into, new BlockPos(middle, ground, middle, 0), new TreeGenParams { size = size / 4f, skipForestFloor = true, otherBlockChance = 0 }, random); }
        catch (Exception e) { api.Logger.VerboseDebug("[vsglobe] No shape for far trees of {0}: {1}", tree.treeGen, e); }

        // Far land looks at every second column of blocks, so what it sees of a tree depends on where exactly that stands
        for (int odd = 0; odd < 4; odd++)
        {
            var parts = new List<(int, int, int, int, int)>();
            foreach (var column in catcher.Placed.Where(p => kinds[p.Value] == FarKind.Thing).Where(p => p.Key.Y > ground).GroupBy(p => (X: p.Key.X - middle + odd % 2, Z: p.Key.Z - middle + odd / 2)))
            {
                if ((column.Key.X & 1) != 0 || (column.Key.Z & 1) != 0) continue;
                var highest = column.MaxBy(p => p.Key.Y);
                int top = highest.Key.Y + 1 - ground, bottom = Math.Max(1, column.Min(p => p.Key.Y) - ground);
                if (top > bottom) parts.Add((column.Key.X >> 1, column.Key.Z >> 1, top, bottom, highest.Value));
            }
            shapes[(tree.treeGen, size, variant * 4 + odd)] = parts.ToArray();
        }
        return shapes[(tree.treeGen, size, variant * 4 + place)];
    }

    /// <summary>Lets a tree grow in an empty world with flat ground, just to see what it looks like.</summary>
    public class TreeCatcher : DispatchProxy
    {
        public IList<Block> Blocks;
        public int Height, Ground;
        /// <summary>What the ground is made of.</summary>
        public int Soil;
        public System.Func<AssetLocation, Block> Named;
        public readonly Dictionary<(int X, int Y, int Z), int> Placed = new();

        protected override object Invoke(MethodInfo method, object[] args)
        {
            var place = args.OfType<BlockPos>().FirstOrDefault();
            if (method.Name is "SetBlock" or "ExchangeBlock" && args[0] is int id && place != null)
            {
                Placed[(place.X, place.Y, place.Z)] = id;
                return null;
            }
            int there = place == null ? 0 : Placed.TryGetValue((place.X, place.Y, place.Z), out int found) ? found : place.Y <= Ground ? Soil : 0;
            if (method.ReturnType == typeof(Block) && place == null && args.OfType<AssetLocation>().FirstOrDefault() is { } name) return Named(name) ?? Blocks[0];
            if (method.ReturnType == typeof(Block)) return Blocks[place == null && args.Length == 1 && args[0] is int number ? number : there];
            if (method.Name is "get_MapSizeY") return Height;
            if (method.Name is "get_MapSizeX" or "get_MapSizeZ") return 8192;
            if (method.Name is "GetBlockId") return there;
            if (method.ReturnType == typeof(bool)) return true;
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        }
    }
}
