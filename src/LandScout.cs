using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>What the globe screen wants to see.</summary>
public readonly record struct LandWish(int Around, int Seed, GlobeLook Look)
{
    /// <param name="share">Which helper this is for, from 0.</param>
    /// <param name="shares">How many share the work.</param>
    public string TextFor(int share, int shares) => $"{Text};{share};{shares}";

    public static (int Share, int Shares) ShareIn(string text) => text.Split(';') is { Length: >= 10 } parts ? (int.Parse(parts[8]), int.Parse(parts[9])) : (0, 1);

    public string Text => string.Join(';', new double[] { Around, Seed, Look.Water, Look.Seas, Look.SeaLevel, Look.Warmth, Look.Rain, Look.Hills }.Select(n => n.ToString("R", CultureInfo.InvariantCulture)));

    public static LandWish Read(string text)
    {
        double[] n = text.Split(';').Select(part => double.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        return new LandWish((int)n[0], (int)n[1], new GlobeLook(n[2], (int)n[3], (int)n[4], n[5], n[6], n[7]));
    }
}

/// <summary>
/// Runs in a second copy of the game's server that nobody sees or plays on. <see cref="LandScouts"/> starts it while someone looks at
/// the globe for a new world. It makes a world like the new one, with the same terrain mods, measures the ground here and there, and
/// stops before any land is put in it. Because this is another program, nothing of it can end up in the real world.
/// </summary>
public static class LandScout
{
    public const string FolderVariable = "VSGLOBE_SCOUT", ParentVariable = "VSGLOBE_SCOUT_FOR";
    public const string WishFile = "wish.txt", LandFile = "land.bin";
    const int MostRegions = 1200;
    /// <summary>In seconds.</summary>
    const double LongestRound = 240;

    static int Owner(int regionX, int regionZ) => (int)((uint)(regionX * 73856093 ^ regionZ * 19349663) % 10007 % shares);

    static int PlacesIn(int row, int step)
    {
        int apart = Math.Max(step, LandGrid.Apart(row));
        return (LandGrid.Width + apart - 1) / apart;
    }

    static readonly string Folder = Environment.GetEnvironmentVariable(FolderVariable);
    public static bool Active => !string.IsNullOrEmpty(Folder);

    static LandWish asked;
    static int share, shares = 1;

    static void Leave() => Process.GetCurrentProcess().Kill();

    /// <summary>The rest of the world is only set up when it is known what to look for.</summary>
    public static GlobeChoice Wait(ILogger logger)
    {
        StayWithParent();
        string wish = Path.Combine(Folder, WishFile);
        while (!File.Exists(wish)) Thread.Sleep(30);
        string text = File.ReadAllText(wish);
        asked = LandWish.Read(text);
        (share, shares) = LandWish.ShareIn(text);
        logger.Notification("[vsglobe] Looking at the land of a globe of {0} blocks, seed {1}", asked.Around, asked.Seed);
        return new GlobeChoice(GlobeAnswer.Globe, new GlobeSize(asked.Around), false, asked.Look, asked.Seed);
    }

    static void StayWithParent()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(ParentVariable), out int id)) return;
        new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(id);
                parent.WaitForExit();
            }
            catch (Exception) { }
            Leave();
        }) { IsBackground = true, Name = "vsglobe-parent" }.Start();
    }

    public static void Apply(Harmony harmony)
    {
        if (!Active) return;
        harmony.Patch(Patches.Need(AccessTools.TypeByName("Vintagestory.Server.ServerEventAPI"), "TriggerInitWorldGen"), postfix: new HarmonyMethod(typeof(LandScout), nameof(AllReady)));
        // Someone is waiting, and these take seconds without changing the shape of the land
        foreach (var (type, method) in new[] { ("Vintagestory.ServerMods.GenDungeons", "OnInitWorldGenerator"), ("Vintagestory.ServerMods.GenStructures", "initWorldGen"), ("Vintagestory.Client.NoObf.ShapeTesselatorManager", "LoadEntityShapes") })
        {
            if (AccessTools.TypeByName(type) is { } from && AccessTools.DeclaredMethod(from, method) is { } slow) harmony.Patch(slow, prefix: new HarmonyMethod(typeof(LandScout), nameof(NotNow)));
        }
    }

    static bool NotNow() => false;

    /// <summary>All mods are ready to make land. The game would now begin with the land around the start.</summary>
    static void AllReady(ServerMain ___server, object __result)
    {
        try { Look(___server, __result); }
        catch (Exception e)
        {
            ServerMain.Logger.Error("[vsglobe] Could not look at the land:");
            ServerMain.Logger.Error(e);
        }
        // Or the end of the log gets lost
        Thread.Sleep(300);
        Leave();
    }

    /// <summary>Kinds of rock, ores and grass take most of the time, and don't change the shape of the land.</summary>
    static void Forget(IWorldGenHandler handler)
    {
        static bool Extra(object from) => from is GenDeposits or GenRockStrataNew or GenBlockLayers or GenDevastationLayer or GenCreatures or GenDungeons;
        handler.OnMapRegionGen.RemoveAll(step => Extra(step.Target));
        handler.OnChunkColumnGen[(int)EnumWorldGenPass.Terrain].RemoveAll(step => Extra(step.Target));
    }

    static void Look(ServerMain server, object handler)
    {
        const int width = LandGrid.Width, height = LandGrid.Height;
        object thread = AccessTools.Field(typeof(ServerMain), "chunkThread").GetValue(server);
        object supply = AccessTools.Field(thread.GetType(), "loadsavechunks").GetValue(thread);
        AccessTools.Field(supply.GetType(), "worldgenHandler").SetValue(supply, handler);
        Forget((IWorldGenHandler)handler);
        var sketch = server.Api.ModLoader.GetModSystem<FarSketch>();
        sketch.SetUp(supply);

        var grid = new LandGrid { SeaLevel = TerraGenConfig.seaLevel, Top = server.WorldMap.MapSizeY };
        string file = Path.Combine(Folder, LandFile);
        bool finished = false;
        var seen = new bool[width * height];
        var regions = new Dictionary<(int, int), ServerMapRegion>();
        var written = Stopwatch.StartNew();
        long started = Stopwatch.GetTimestamp(), told = started;
        // On a huge globe the first round says all there is to know
        int finest = asked.Around > LandGrid.Biggest ? LandGrid.Coarsest : 1;
        int measured = 0, columns = 0, made = 0, all = Enumerable.Range(0, (height + finest - 1) / finest).Sum(row => PlacesIn(row * finest, finest)) / shares;

        // With only the game's own land this takes seconds instead of a minute
        QuickLand quick = null;
        try { quick = QuickLand.For((ICoreServerAPI)server.Api, (IWorldGenHandler)handler); }
        catch (Exception e) { ServerMain.Logger.Warning("[vsglobe] The land can't be measured straight from the seed, so it takes longer: {0}", e.Message); }
        var areas = new ConcurrentDictionary<(int, int), QuickLand.Area>();
        var workers = quick == null ? null : new ThreadLocal<QuickLand.Worker>(() => new QuickLand.Worker(quick));

        for (int step = LandGrid.Coarsest; step >= finest; step /= 2)
        {
            var places = new List<(int Cell, int X, int Z)>();
            for (int row = 0; row < height; row += step)
            {
                for (int column = 0; column < width; column += Math.Max(step, LandGrid.Apart(row)))
                {
                    int cell = row * width + column;
                    if (seen[cell]) continue;
                    seen[cell] = true;
                    var (x, z) = Globe.PlaceAt((column + 0.5) / width, 1 - 2 * (row + 0.5) / height);
                    places.Add((cell, (int)x, (int)z));
                }
            }
            // Which helper does what only depends on the place, so they don't have to talk to each other
            if (shares > 1) places = places.Where(p => Owner(p.X / 512, p.Z / 512) == share).ToList();
            // Mods that shape land can be slow. Nobody waits that long for the last bit of sharpness
            if (step < LandGrid.Coarsest && quick == null && Stopwatch.GetElapsedTime(started).TotalSeconds / measured * places.Count > LongestRound) break;
            if (quick != null)
            {
                var measuring = Task.Run(() => Parallel.ForEach(places.GroupBy(p => (p.X / 512, p.Z / 512)), near =>
                {
                    if (!areas.TryGetValue(near.Key, out var area))
                    {
                        Interlocked.Increment(ref made);
                        // On a big globe there are only a few places in each region, or even just one
                        if (near.Count() <= 4) area = workers.Value.HeightsAt(near.Key.Item1, near.Key.Item2, near.Min(p => p.X), near.Min(p => p.Z), near.Max(p => p.X), near.Max(p => p.Z));
                        else
                        {
                            area = workers.Value.HeightsAt(near.Key.Item1, near.Key.Item2);
                            if (areas.Count < MostRegions) areas[near.Key] = area;
                        }
                    }
                    foreach (var (cell, x, z) in near)
                    {
                        var (top, climate) = workers.Value.HeightAt(area, x, z);
                        bool water = top < grid.SeaLevel - 1;
                        for (int i = cell; i < cell + LandGrid.Apart(cell / width); i++)
                        {
                            grid.Ground[i] = (ushort)Math.Max(top, grid.SeaLevel - 1);
                            grid.Warm[i] = (byte)(climate >> 16);
                            grid.Rain[i] = (byte)(climate >> 8);
                            Volatile.Write(ref grid.Kind[i], (byte)(water ? 2 : 1));
                        }
                        Interlocked.Increment(ref measured);
                    }
                }));
                while (!measuring.Wait(500)) Write();
                Write();
                Tell($"Round {step} is over: ");
                continue;
            }
            foreach (var near in places.GroupBy(p => (p.X / 512, p.Z / 512)))
            {
                if (!regions.TryGetValue(near.Key, out var region))
                {
                    if (regions.Count >= MostRegions) regions.Clear();
                    regions[near.Key] = region = sketch.RegionAt(near.Key.Item1, near.Key.Item2);
                    made++;
                }
                foreach (var column in near.GroupBy(p => (X: p.X / 32, Z: p.Z / 32)))
                {
                    var look = new bool[1024];
                    foreach (var (_, x, z) in column) look[(z & 31) * 32 + (x & 31)] = true;
                    columns++;
                    measured += column.Count();
                    if (!sketch.Shape(column.Key.X, column.Key.Z, region, look, Environment.ProcessorCount, out var chunks, out var map)) continue;
                    foreach (var (cell, x, z) in column)
                    {
                        int at = (z & 31) * 32 + (x & 31), y = Math.Min((int)map.RainHeightMap[at], grid.Top - 1);
                        int climate = region.ClimateMap.GetUnpaddedColorLerped((x & 511) / 512f * region.ClimateMap.InnerSize, (z & 511) / 512f * region.ClimateMap.InnerSize);
                        bool water = chunks[y / 32].Data.GetFluid(y % 32 * 1024 + at) != 0;
                        // Close to a pole one place stands for a few, because they are close together
                        for (int i = cell; i < cell + LandGrid.Apart(cell / width); i++)
                        {
                            grid.Ground[i] = (ushort)y;
                            grid.Kind[i] = (byte)(water ? 2 : 1);
                            grid.Warm[i] = (byte)(climate >> 16);
                            grid.Rain[i] = (byte)(climate >> 8);
                        }
                    }
                    foreach (var chunk in chunks) chunk.Dispose();
                    if (written.ElapsedMilliseconds < 700) continue;
                    Write();
                }
            }
            Write();
            Tell($"Round {step} is over: ");
        }

        finished = true;
        Write();

        void Tell(string what) => ServerMain.Logger.Notification("[vsglobe] {0}{1} places in {2} columns and {3} regions after {4:0.0} s. {5}", what, measured, columns, made,
            Stopwatch.GetElapsedTime(started).TotalSeconds, string.Join(", ", sketch.Times.Select(time => $"{time.Key} {time.Value:0} ms")));

        void Write()
        {
            if (Stopwatch.GetElapsedTime(told).TotalSeconds > 10)
            {
                told = Stopwatch.GetTimestamp();
                Tell("");
            }
            grid.Done = finished ? 1 : Math.Min(0.99f, measured / (float)all);
            // Someone may just be reading it
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    grid.Write(file);
                    break;
                }
                catch (IOException) { Thread.Sleep(25); }
                catch (UnauthorizedAccessException) { Thread.Sleep(25); }
            }
            written.Restart();
        }
    }
}
