using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>A player on a big planet asks what is really far away.</summary>
[ProtoContract]
public class WideRequest
{
    /// <summary>Three numbers for each square: its level, and which one it is along x and z.</summary>
    [ProtoMember(1, IsPacked = true)] public int[] Squares;
    /// <summary>Which polar island the camera is on, 0 for none. The squares are counted from there.</summary>
    [ProtoMember(2)] public int Lid;
}

[ProtoContract]
public class WideReply
{
    [ProtoMember(1)] public int Level;
    [ProtoMember(2)] public int X;
    [ProtoMember(3)] public int Z;
    [ProtoMember(4)] public int Lid;
    [ProtoMember(5)] public byte[] Data;
    /// <summary>The blocks it is made of. Data has their places in this list.</summary>
    [ProtoMember(6)] public string[] Names;
}

/// <summary>One square of it: what is at each of its points. It only knows the surface.</summary>
public sealed class WideSquare
{
    /// <summary>Squares along one side, and how many blocks those are at the first level. Each level after that is twice as wide.</summary>
    public const int Cells = 64, Finest = 32, Levels = 7;
    /// <summary>Points along one side, as the last ones are also those of the next square.</summary>
    public const int Points = Cells + 1;

    public static int CellBlocks(int level) => Finest << level;
    public static int Blocks(int level) => Cells * Finest << level;

    /// <summary>The height of the ground with its trees, or of the water.</summary>
    public readonly short[] Top = new short[Points * Points];
    /// <summary>The climate at the height of the sea, in the steps that far land uses, and which part of it are trees.</summary>
    public readonly byte[] Warm = new byte[Points * Points], Rain = new byte[Points * Points], Wood = new byte[Points * Points];
    public readonly ushort[] Ground = new ushort[Points * Points], Leaves = new ushort[Points * Points];
    /// <summary>Which of the kinds of ground are water or ice. Only the client works that out.</summary>
    public bool[] WetGrounds;

    public byte[] Write()
    {
        using var to = new MemoryStream();
        using (var zip = new DeflateStream(to, CompressionLevel.Fastest, true))
        {
            // From one point to the next hardly anything changes, and that packs well
            void Pack(System.Func<int, int> at, bool wide)
            {
                var bytes = new byte[Top.Length * (wide ? 2 : 1)];
                for (int i = 0; i < Top.Length; i++)
                {
                    int step = at(i) - (i == 0 ? 0 : at(i - 1));
                    bytes[i] = (byte)step;
                    if (wide) bytes[Top.Length + i] = (byte)(step >> 8);
                }
                zip.Write(bytes);
            }
            Pack(i => Top[i], true);
            Pack(i => Warm[i], false);
            Pack(i => Rain[i], false);
            Pack(i => Wood[i], false);
            Pack(i => Ground[i], true);
            Pack(i => Leaves[i], true);
        }
        return to.ToArray();
    }

    public static WideSquare Read(byte[] data)
    {
        var square = new WideSquare();
        int count = square.Top.Length;
        using var zip = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        void Unpack(Action<int, int> to, bool wide)
        {
            var bytes = new byte[count * (wide ? 2 : 1)];
            zip.ReadExactly(bytes);
            int now = 0;
            for (int i = 0; i < count; i++)
            {
                now += bytes[i] | (wide ? bytes[count + i] << 8 : 0);
                to(i, now);
            }
        }
        Unpack((i, value) => square.Top[i] = (short)value, true);
        Unpack((i, value) => square.Warm[i] = (byte)value, false);
        Unpack((i, value) => square.Rain[i] = (byte)value, false);
        Unpack((i, value) => square.Wood[i] = (byte)value, false);
        Unpack((i, value) => square.Ground[i] = (ushort)value, true);
        Unpack((i, value) => square.Leaves[i] = (ushort)value, true);
        return square;
    }
}

/// <summary>
/// The server's side of <see cref="WideView"/>: on a planet as big as the Earth you can see more than a hundred thousand blocks from a
/// high place. That is far too much to make, even as far land. But from there a hill is only a dot, so it is enough to look at one
/// place every so many blocks and work out what would be there.
/// </summary>
public class WideLand : ModSystem
{
    public const string Channel = "vsglobe-wide";
    /// <summary>In blocks around: on smaller planets far land reaches the horizon by itself.</summary>
    public const int Smallest = 400000;
    const int MostWaiting = 400;

    public static bool Fits => Globe.Enabled && Globe.Islands && Globe.Period >= Smallest;

    sealed record Job(IServerPlayer For, int Level, int X, int Z, int Lid, Action<WideReply> Done);

    ICoreServerAPI api;
    IServerNetworkChannel channel;
    readonly BlockingCollection<Job> jobs = new();
    int started;
    /// <summary>For tests: how many squares were made, and how long that took on one thread.</summary>
    public int Made;
    public double Took;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI sapi)
    {
        api = sapi;
        channel = sapi.Network.RegisterChannel(Channel).RegisterMessageType<WideRequest>().RegisterMessageType<WideReply>().SetMessageHandler<WideRequest>(OnRequest);
    }

    public override void Dispose() => jobs.CompleteAdding();

    void OnRequest(IServerPlayer player, WideRequest asked)
    {
        if (asked.Squares == null || asked.Squares.Length % 3 != 0 || asked.Lid is < -1 or > 1) return;
        int waiting = jobs.Count(job => job.For == player);
        for (int i = 0; i < asked.Squares.Length && waiting < MostWaiting; i += 3, waiting++)
        {
            Make(asked.Squares[i], asked.Squares[i + 1], asked.Squares[i + 2], asked.Lid, player, reply =>
            {
                if (player.ConnectionState == EnumClientState.Playing) channel.SendPacket(reply, player);
            });
        }
    }

    public void Make(int level, int x, int z, int lid, IServerPlayer player, Action<WideReply> done)
    {
        if (!Fits || jobs.IsAddingCompleted || level is < 0 or >= WideSquare.Levels || Math.Abs((long)x * WideSquare.Blocks(level)) > 8L * Globe.Width || Math.Abs((long)z * WideSquare.Blocks(level)) > 8L * Globe.Width) return;
        var far = api.ModLoader.GetModSystem<FarSketch>();
        if (Interlocked.Exchange(ref started, 1) == 0)
        {
            int threads = Math.Clamp(Environment.ProcessorCount / 3, 1, 6);
            for (int i = 0; i < threads; i++) new Thread(() => Loop(far)) { IsBackground = true, Name = "vsglobe-wide" + i, Priority = ThreadPriority.Lowest }.Start();
        }
        jobs.Add(new Job(player, level, x, z, lid, done));
    }

    void Loop(FarSketch far)
    {
        Planet.Roughly = true;
        // What the land is made of is only known after far land has started. When another mod shapes the land that never happens
        while (far.Quick == null)
        {
            if (jobs.IsAddingCompleted) return;
            Thread.Sleep(50);
        }
        var worker = new QuickLand.Worker(far.Quick);
        var woods = new Woods(api, far);
        try
        {
            foreach (var job in jobs.GetConsumingEnumerable())
            {
                if (job.For != null && job.For.ConnectionState != EnumClientState.Playing) continue;
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    var reply = Square(job, worker, woods);
                    lock (jobs) Took += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Interlocked.Increment(ref Made);
                    api.Event.EnqueueMainThreadTask(() => job.Done(reply), "vsglobe-wide");
                }
                catch (Exception e) when (!jobs.IsAddingCompleted) { api.Logger.Warning("[vsglobe] No land at the horizon at {0}, {1}: {2}", job.X, job.Z, e); }
            }
        }
        // The world is closing
        catch (Exception) when (jobs.IsAddingCompleted) { }
    }

    WideReply Square(Job job, QuickLand.Worker worker, Woods woods)
    {
        const int points = WideSquare.Points;
        var square = new WideSquare();
        var names = new List<string>();
        var known = new Dictionary<int, ushort>();
        ushort Number(int block)
        {
            if (known.TryGetValue(block, out ushort number)) return number;
            names.Add(api.World.Blocks[block].Code?.ToString() ?? "");
            return known[block] = (ushort)(names.Count - 1);
        }
        int cell = WideSquare.CellBlocks(job.Level), size = WideSquare.Blocks(job.Level), sea = api.World.SeaLevel;
        for (int i = 0; i < points * points; i++)
        {
            var (x, z) = Globe.RealPlace((double)job.X * size + i % points * cell + 0.5, (double)job.Z * size + i / points * cell + 0.5, job.Lid);
            var here = worker.Roughly((int)x, (int)z, true, out int climate);
            square.Warm[i] = (byte)(climate >> 16);
            square.Rain[i] = (byte)Climate.GetRainFall(climate >> 8 & 255, sea);
            if (here.Water != 0)
            {
                square.Top[i] = (short)Math.Max(sea, here.WaterTop + 1);
                square.Ground[i] = Number(here.Water);
                continue;
            }
            square.Ground[i] = Number(here.First);
            var (leaves, part, high) = api.World.Blocks[here.First].Fertility > 0 ? woods.At((int)x, (int)z, climate, here.Top) : default;
            square.Leaves[i] = Number(leaves);
            square.Wood[i] = (byte)(part * 255);
            square.Top[i] = (short)(here.Top + 1 + Math.Round(high * part * 0.7));
        }
        return new WideReply { Level = job.Level, X = job.X, Z = job.Z, Lid = job.Lid, Data = square.Write(), Names = names.ToArray() };
    }

    /// <summary>How much forest grows at a place and what it looks like from above, by the rules in FarSketch.PlantTrees. For one thread.</summary>
    sealed class Woods
    {
        readonly FarSketch far;
        readonly FarSketch.Gardener gardener;
        readonly MapLayerBase forest;
        readonly IntDataMap2D climate = new() { Data = new int[1], Size = 1 }, result = new() { Data = new int[1], Size = 1 };
        readonly float mod;
        readonly int height, sea;

        public Woods(ICoreServerAPI api, FarSketch far)
        {
            this.far = far;
            gardener = far.NewGardener();
            mod = api.WorldManager.SaveGame.WorldConfiguration.GetString("globalForestation").ToFloat();
            (height, sea) = (api.WorldManager.MapSizeY, api.World.SeaLevel);
            forest = GenMaps.GetForestMapGen(Versions.Seed(api) + 2, TerraGenConfig.forestMapScale);
            forest.SetInputMap(climate, result);
        }

        public (int Leaves, double Part, double High) At(int x, int z, int here, int top)
        {
            if (gardener == null || mod <= -1) return default;
            climate.Data[0] = here;
            float dense = GameMath.Clamp(forest.GenLayer(x / TerraGenConfig.forestMapScale, z / TerraGenConfig.forestMapScale, 1, 1)[0] + mod * 255, 0, 255);
            float rain = Climate.GetRainFall(here >> 8 & 255, top) / 255f, warm = (here >> 16 & 255) / 255f;
            float dry = 1 - GameMath.Clamp(2 * (1 - rain - 0.5f + 1.5f * Math.Max(warm - 0.6f, 0)), 0, 0.8f), wet = 1 + 3 * Math.Max(0, rain - 0.75f);
            gardener.Random.InitPositionSeed(x, z);
            var tree = gardener.Trees.GetRandomTreeGenForClimate(gardener.Random, here, (int)dense, top, false);
            if (tree == null) return default;
            var (leaves, area, high) = far.CrownOf(tree);
            if (leaves == 0) return default;
            double count = 70 * dry * wet * Math.Max(0.0025, dense / 255 * (dense / 255));
            return (leaves, 1 - Math.Exp(-count * area / 1024), high);
        }
    }
}
