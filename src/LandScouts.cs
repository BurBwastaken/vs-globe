using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace VSGlobe;

/// <summary>
/// For the globe screen: finds out what the land of a new world will look like, also when other mods shape it. That takes the real game
/// with those mods, so a <see cref="LandScout"/> does it. Starting one takes a while, so the next one is always kept waiting.
/// The game's own land is measured straight from the seed, for which one is enough. Another mod has to be asked for its land bit by bit,
/// and may not be made for more than one thread. So then a whole team does it, each its own part, whatever mod it is.
/// </summary>
public class LandScouts : IDisposable
{
    /// <summary>What a mod that shapes land can't do without. One of these names is then somewhere in its code.</summary>
    static readonly string[] Signs = { "GenTerra", "GenMaps", "NoiseLandforms", "LandformVariant", "NoiseClimate", "IChunkColumnGenerateRequest" };
    static readonly string[] Shapes = { "worldgen/landforms", "worldgen/geologicprovinces", "worldgen/global" };
    /// <summary>In milliseconds. Someone who moves a slider isn't done yet.</summary>
    const int Patience = 700;

    sealed class Scout
    {
        public Process Program;
        public string Folder;
        public DateTime Seen;
        /// <summary>What it has found so far, and which part of the work it does.</summary>
        public LandGrid Grid;
        public int Share;
        public bool Over;
    }

    readonly ILogger logger;
    readonly string folder, mods, config;
    readonly Action<LandWish, LandGrid> found;
    readonly object turn = new();
    LandWish? wanted, finished;
    long since;
    volatile bool stopped;
    /// <summary>Those that are ready for the next wish, and those that are at work.</summary>
    readonly List<Scout> waiting = new(), looking = new();
    LandWish? lookingFor;
    readonly int team;
    int failures;
    bool tellAgain;

    /// <summary>Null when it can't be done here.</summary>
    /// <param name="found">Gets ever better pictures of the last wish. Called on another thread.</param>
    public static LandScouts For(ICoreServerAPI api, int mapSizeY, Action<LandWish, LandGrid> found)
    {
        var shapers = api.ModLoader.Mods.Where(ShapesLand).ToList();
        if (ServerProgram() == null)
        {
            api.Logger.Notification("[vsglobe] The game's own server program is not here, so the globe screen only shows an example of the hills.");
            return null;
        }
        api.Logger.Notification("[vsglobe] The globe screen shows the real land, shaped by {0}.", shapers.Count == 0 ? "the game" : string.Join(", ", shapers.Select(mod => mod.Info.Name)));
        bool any = shapers.Count > 0;
        // River Atlas first looks for rivers around the start, and a helper would wait for that forever. The hills are nearly the same without it
        shapers.RemoveAll(mod => mod.Info.ModID == "riveratlas");
        return new LandScouts(api, shapers, mapSizeY, found) { HasLandMods = any };
    }

    /// <summary>Whether a mod shapes the land.</summary>
    public static bool AnyLandMod(ICoreAPI api) => api.ModLoader.Mods.Any(ShapesLand);

    public bool HasLandMods { get; private init; }

    static string ServerProgram()
    {
        string path = Path.Combine(GamePaths.Binaries, "VintagestoryServer" + (RuntimeEnv.OS == OS.Windows ? ".exe" : ""));
        return File.Exists(path) ? path : null;
    }

    // ---- Which mods ----

    static bool BelongsToGame(Mod mod) => mod.Info.ModID is "game" or "creative" or "survival" or "vsglobe";

    static bool ShapesLand(Mod mod)
    {
        if (BelongsToGame(mod) || mod.Info.Side == EnumAppSide.Client) return false;
        try
        {
            if (Directory.Exists(mod.SourcePath))
            {
                return Directory.EnumerateFiles(mod.SourcePath, "*", SearchOption.AllDirectories)
                    .Any(file => Says(Path.GetRelativePath(mod.SourcePath, file).Replace('\\', '/'), () => File.ReadAllBytes(file)));
            }
            if (!mod.SourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return Says(mod.SourcePath, () => File.ReadAllBytes(mod.SourcePath));
            using var zip = ZipFile.OpenRead(mod.SourcePath);
            return zip.Entries.Any(entry => Says(entry.FullName, () =>
            {
                using var from = entry.Open();
                using var bytes = new MemoryStream();
                from.CopyTo(bytes);
                return bytes.ToArray();
            }));
        }
        catch (Exception) { return false; }
    }

    static bool Says(string path, Func<byte[]> read)
    {
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            if (Shapes.Any(shape => path.Contains(shape, StringComparison.OrdinalIgnoreCase))) return true;
            if (!path.Contains("/patches/", StringComparison.OrdinalIgnoreCase)) return false;
            string text = Encoding.UTF8.GetString(read());
            return Shapes.Any(shape => text.Contains(shape, StringComparison.OrdinalIgnoreCase));
        }
        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        byte[] code = read();
        // Names are in there as plain text, or with two bytes for each letter when they are looked up while it runs
        return Signs.Any(sign => code.AsSpan().IndexOf(Encoding.ASCII.GetBytes(sign)) >= 0 || code.AsSpan().IndexOf(Encoding.Unicode.GetBytes(sign)) >= 0);
    }

    // ---- Getting ready ----

    LandScouts(ICoreServerAPI api, List<Mod> shapers, int mapSizeY, Action<LandWish, LandGrid> found)
    {
        logger = api.Logger;
        this.found = found;
        string all = Path.Combine(GamePaths.Cache, "vsglobe-scouts");
        // From a game that was closed in a hard way. One that is still in use can't be removed on Windows.
        if (Directory.Exists(all))
        {
            foreach (string old in Directory.GetDirectories(all))
            {
                if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) Remove(old);
            }
        }
        folder = Path.Combine(all, Guid.NewGuid().ToString("N"));
        mods = Directory.CreateDirectory(Path.Combine(folder, "mods")).FullName;

        // Fewer mods start faster, so only those that matter, and what they can't do without
        var needed = new HashSet<Mod>();
        void Need(Mod mod)
        {
            if (mod == null || BelongsToGame(mod) && mod.Info.ModID != "vsglobe" || !needed.Add(mod)) return;
            foreach (var other in mod.Info.Dependencies ?? Array.Empty<ModDependency>()) Need(api.ModLoader.GetMod(other.ModID));
        }
        foreach (var mod in shapers) Need(mod);
        Need(api.ModLoader.GetMod("vsglobe"));
        foreach (var mod in needed) Copy(mod.SourcePath, Path.Combine(mods, mod.Info.ModID + (Directory.Exists(mod.SourcePath) ? "" : Path.GetExtension(mod.SourcePath))));

        var save = api.WorldManager.SaveGame;
        var settings = JObject.Parse(((TreeAttribute)save.WorldConfiguration).ToJsonToken());
        foreach (string key in settings.Properties().Select(one => one.Name).Where(name => name.StartsWith("vsglobe")).ToList()) settings.Remove(key);
        var usual = new ServerConfig();
        usual.InitializeRoles();
        var settingsOfServer = JObject.FromObject(usual);
        settingsOfServer.Merge(new JObject
        {
            ["Ip"] = "127.0.0.1",
            ["Upnp"] = false,
            ["AdvertiseServer"] = false,
            ["VerifyPlayerAuth"] = false,
            ["MaxClients"] = 1,
            ["MapSizeY"] = mapSizeY,
            ["ServerLanguage"] = "en",
            ["ModPaths"] = new JArray("Mods", mods),
            ["WorldConfig"] = new JObject
            {
                ["WorldName"] = "vsglobe",
                ["PlayStyle"] = save.PlayStyle,
                ["WorldType"] = save.WorldType,
                ["MapSizeY"] = mapSizeY,
                ["WorldConfiguration"] = settings,
            },
        }, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        config = settingsOfServer.ToString();
        team = shapers.Count == 0 ? 1 : TeamFor(Environment.ProcessorCount, GC.GetGCMemoryInfo());
        if (team > 1) logger.Notification("[vsglobe] {0} helpers share the work of finding the land of other mods.", team);
        waiting.Add(Start());
        new Thread(Work) { IsBackground = true, Name = "vsglobe-scouts" }.Start();
    }

    /// <summary>Each needs a bit more than a gigabyte, and there can be a second team that is getting ready.</summary>
    static int TeamFor(int threads, GCMemoryInfo memory)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("VSGLOBE_TEAM"), out int asked)) return Math.Max(1, asked);
        double free = (memory.TotalAvailableMemoryBytes - Math.Max(memory.MemoryLoadBytes, memory.TotalAvailableMemoryBytes / 4)) / (double)(1L << 30);
        return Math.Clamp(Math.Min(threads / 2, (int)(free / 3)), 1, 8);
    }

    static void Copy(string from, string to)
    {
        if (!Directory.Exists(from))
        {
            File.Copy(from, to);
            return;
        }
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string inside in Directory.GetDirectories(from)) Copy(inside, Path.Combine(to, Path.GetFileName(inside)));
    }

    static void Remove(string path)
    {
        try { Directory.Delete(path, true); }
        catch (Exception) { }
    }

    /// <summary>Other programs can be using a port, and Windows keeps whole rows of them for itself. So ask for one that is free.</summary>
    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    Scout Start()
    {
        string place = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var own = JObject.Parse(config);
        // Never used, but the game wants one
        own["Port"] = FreePort();
        own["WorldConfig"]["SaveFileLocation"] = Path.Combine(place, "Saves", "vsglobe.vcdbs");
        File.WriteAllText(Path.Combine(place, "serverconfig.json"), own.ToString());
        // The mods have to do the same as in the real world
        if (Directory.Exists(GamePaths.ModConfig)) Copy(GamePaths.ModConfig, Path.Combine(place, "ModConfig"));

        var info = new ProcessStartInfo(ServerProgram())
        {
            WorkingDirectory = GamePaths.Binaries,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--dataPath");
        info.ArgumentList.Add(place);
        info.Environment[LandScout.FolderVariable] = place;
        info.Environment[LandScout.ParentVariable] = Environment.ProcessId.ToString();
        // It only runs for a short time, so making its code as fast as possible costs more than it brings
        info.Environment["DOTNET_TieredPGO"] = "0";
        var program = Process.Start(info);
        program.OutputDataReceived += (_, _) => { };
        program.ErrorDataReceived += (_, _) => { };
        program.BeginOutputReadLine();
        program.BeginErrorReadLine();
        try { program.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception) { }
        return new Scout { Program = program, Folder = place };
    }

    void Stop(Scout scout)
    {
        if (scout == null) return;
        try
        {
            if (!scout.Program.HasExited)
            {
                scout.Program.Kill();
                scout.Program.WaitForExit(2000);
            }
            scout.Program.Dispose();
        }
        catch (Exception) { }
        Remove(scout.Folder);
    }

    // ---- While the screen is there ----

    /// <summary>Whether there will be a better picture of this than there is now.</summary>
    public bool Busy
    {
        get { lock (turn) return !stopped && wanted != finished; }
    }

    /// <param name="wish">Null when there is nothing to look for now.</param>
    public void Want(LandWish? wish)
    {
        lock (turn)
        {
            if (wanted == wish) return;
            // Someone can go back to what has just been found
            tellAgain = true;
            finished = null;
            wanted = wish;
            since = Environment.TickCount64;
        }
    }

    int failed;

    void Work()
    {
        try
        {
            while (!stopped)
            {
                Thread.Sleep(100);
                LandWish? wish;
                lock (turn)
                {
                    wish = Environment.TickCount64 - since >= Patience ? wanted : null;
                    if (wish != null && tellAgain)
                    {
                        tellAgain = false;
                        if (lookingFor == wish) again = true;
                    }
                }
                if (wish != null && lookingFor != wish) Send(wish.Value);
                if (looking.Count > 0) Follow();
                for (int i = 0; i < waiting.Count; i++)
                {
                    if (!waiting[i].Program.HasExited) continue;
                    if (++failed > 2) throw new InvalidOperationException("it stopped by itself, " + LastWords(waiting[i]));
                    Stop(waiting[i]);
                    waiting[i] = Start();
                }
            }
        }
        catch (Exception e)
        {
            if (!stopped) logger.Warning("[vsglobe] The globe screen can't show the real land, so it shows an example: {0}", e);
        }
        lock (turn)
        {
            stopped = true;
            StopAll(looking);
            StopAll(waiting);
        }
        Remove(folder);
    }

    void StopAll(List<Scout> scouts)
    {
        foreach (var scout in scouts) Stop(scout);
        scouts.Clear();
    }

    /// <summary>Those that are ready can start at once. The others follow a few seconds later.</summary>
    void Send(LandWish wish)
    {
        StopAll(looking);
        lookingFor = wish;
        while (looking.Count < team)
        {
            Scout next;
            if (waiting.Count == 0) next = Start();
            else
            {
                next = waiting[0];
                waiting.RemoveAt(0);
            }
            next.Share = looking.Count;
            looking.Add(next);
            Tell(next);
        }
    }

    void Tell(Scout scout)
    {
        string file = Path.Combine(scout.Folder, LandScout.WishFile);
        File.WriteAllText(file + ".new", lookingFor.Value.TextFor(scout.Share, team));
        File.Move(file + ".new", file);
    }

    bool again;

    void Follow()
    {
        bool news = again;
        for (int i = 0; i < looking.Count; i++)
        {
            var scout = looking[i];
            if (scout.Over) continue;
            string file = Path.Combine(scout.Folder, LandScout.LandFile);
            bool over = scout.Program.HasExited;
            if (File.Exists(file) && File.GetLastWriteTimeUtc(file) is var time && time != scout.Seen)
            {
                try { scout.Grid = LandGrid.Read(file); }
                catch (IOException) when (!over) { continue; }
                scout.Seen = time;
                news = true;
                if (scout.Grid.Done >= 1) scout.Over = true;
            }
            else if (over)
            {
                if (scout.Grid == null)
                {
                    if (++failures >= 3) throw new InvalidOperationException("it stopped by itself, " + LastWords(scout));
                    Stop(scout);
                    looking[i] = Start();
                    looking[i].Share = scout.Share;
                    Tell(looking[i]);
                }
                // Then its part stays as rough as it is
                else (scout.Over, news) = (true, true);
            }
        }
        if (!news || looking.All(scout => scout.Grid == null)) return;
        again = false;
        var grid = new LandGrid();
        foreach (var scout in looking)
        {
            if (scout.Grid != null) grid.Add(scout.Grid);
        }
        bool done = looking.All(scout => scout.Over);
        grid.Done = done ? 1 : Math.Min(0.99f, grid.Done / team);
        // The next ones start when these are well on their way, so that they don't hold each other up
        if (waiting.Count == 0) waiting.Add(Start());
        while (done && waiting.Count < team) waiting.Add(Start());
        if (!stopped) found(lookingFor.Value, grid);
        if (!done) return;
        lock (turn)
        {
            if (wanted == lookingFor) finished = lookingFor;
        }
    }

    string LastWords(Scout scout)
    {
        try
        {
            var lines = File.ReadLines(Path.Combine(scout.Folder, "Logs", "server-main.log")).ToList();
            return "its log says: " + string.Join("\n", lines.Where(line => line.Contains("[Error]") || line.Contains("[Fatal]")).TakeLast(12).DefaultIfEmpty(lines.LastOrDefault()));
        }
        catch (Exception) { return "without a log"; }
    }

    public void Dispose() => stopped = true;
}
