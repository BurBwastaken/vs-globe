using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Intrinsics;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// Server side: fills the strips with copies of the opposite side, keeps both copies equal when blocks
/// change.
/// </summary>
public class MirrorSystem : ModSystem
{
    public static MirrorSystem Instance { get; private set; }

    const string CopiedKey = "vsglobeCopied";
    const string UndecidedKey = "vsglobeUndecided";
    static readonly AccessTools.FieldRef<BlockEntity, List<long>> TickHandlers = AccessTools.FieldRefAccess<BlockEntity, List<long>>("TickHandlers");

    readonly record struct Change(int X, int Y, int Z, bool Decor);

    readonly HashSet<(int, int)> mirrored = new();
    readonly Queue<(int, int)> toMirror = new();
    readonly HashSet<(int, int)> queued = new();
    readonly ConcurrentQueue<Change> changes = new();
    readonly HashSet<Change> batch = new();
    readonly Dictionary<BlockPos, byte[]> lastContents = new();
    [ThreadStatic] static bool applying;

    /// <summary>Copied since the last time, so players may need them.</summary>
    readonly List<Vec2i> resend = new();
    long lastResend;

    ICoreServerAPI sapi;
    ServerMain server;

    public void SortEntities() => SeamEntities.Sort(server, this);

    public int MirroredCount => mirrored.Count;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // Before the world generators (0.0) so the globe is set up when they start
    public override double ExecuteOrder() => -0.5;

    /// <summary>
    /// Mods that already look at the size and seed of the world in their Start, and can't have those changed afterwards. With River Atlas
    /// the game stopped with "world mismatch". Without such a mod it is better to choose later: the helpers of the globe screen then have
    /// their slow work behind them.
    /// </summary>
    static readonly string[] NeedsSizeEarly = { "riveratlas" };
    bool chosenEarly, cancelled;

    internal const string NotStarted = "VS Globe could not start with this version of the game, so this world is not a globe. The reason is in ";
    internal static bool toldInGame;

    public override void Start(ICoreAPI api)
    {
        if (api is not ICoreServerAPI here || !NeedsSizeEarly.Any(api.ModLoader.IsModEnabled)) return;
        sapi = here;
        server = (ServerMain)api.World;
        chosenEarly = true;
        ChooseWorld();
        // The game took the size from the save before this. Without a new height River Atlas still stops, and the sea would be too low
        if (!cancelled) server.WorldMap.Init(SaveData.MapSizeX, SaveData.MapSizeY, SaveData.MapSizeZ);
    }

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        server = (ServerMain)api.World;
        toldInGame = false;
        try { Patches.Acquire(api.Logger, client: false); }
        catch
        {
            // Without this it is just a flat world, and nobody knows why. The error itself goes to the log
            Patches.Release();
            toldInGame = true;
            api.Event.PlayerNowPlaying += player => player.SendMessage(Vintagestory.API.Config.GlobalConstants.GeneralChatGroup, NotStarted + "server-main.log, look for \"vsglobe\".", EnumChatType.Notification);
            throw;
        }
        if (!chosenEarly) ChooseWorld();
        if (!cancelled) SetUp();
    }

    public ServerMain Server => server;

    public SaveGame SaveData => (SaveGame)AccessTools.Field(typeof(ServerMain), "SaveGameData").GetValue(server);

    int SavedWidth() => SaveData.MapSizeX;

    /// <summary>For a new world: whether it becomes a globe, how big, and with which land.</summary>
    void ChooseWorld()
    {
        var save = sapi.WorldManager.SaveGame;
        // Not WorldManager.MapSizeX: for a new world that still holds the default size at this point
        int width = SavedWidth();
        var config = save.WorldConfiguration;

        // Only brand new worlds become globes: the strips overwrite land, which must never happen to an old save.
        if ((save.IsNew || config.GetBool(UndecidedKey)) && !config.HasAttribute(Globe.ConfigKey))
        {
            // Set until there is a choice, so that a cancelled world asks again when it is opened later
            config.SetBool(UndecidedKey, true);
            Keep();
            var choice = LandScout.Active ? LandScout.Wait(sapi.Logger) : server.IsDedicatedServer ? null : GlobeCreator.Ask(sapi, width, SaveData.MapSizeY);
            var answer = choice?.Answer ?? GlobeAnswer.None;
            bool timeZones = choice?.TimeZones ?? false;
            if (answer == GlobeAnswer.Cancelled)
            {
                Globe.Disable();
                cancelled = true;
                return;
            }
            config.RemoveAttribute(UndecidedKey);
            if (choice != null) UseSeed(choice.Seed);
            if (answer == GlobeAnswer.Globe)
            {
                if (choice.Discovered) DiscoveredMap.Use(config, choice.Land);
                var chosen = choice.Size;
                choice.Look.Save(config, chosen.Around, Versions.Seed(sapi));
                if (choice.Look.Picture is { } picture) MakePlanet(picture, chosen.Around, choice.Look.Water < 0 ? null : choice.Look.Water, choice.Look.Hills, choice.Look.RealHeights);
                width = SaveData.MapSizeX = chosen.Width;
                SaveData.MapSizeZ = chosen.Length;
                config.SetString("worldWidth", chosen.Width.ToString());
                config.SetString("worldLength", chosen.Length.ToString());
            }
            // A server has no globe screen, so there the name of the picture is one of the settings for a new world
            else if (answer == GlobeAnswer.None && LandForServer(width) is { } picture)
            {
                double? water = AskedFor("landcover")?.ToFloat(1) is < 1 and var land ? 1 - land : null;
                MakePlanet(picture, width - 2 * (GlobeSize.Matching(width, SaveData.MapSizeZ)?.Strip ?? Globe.StripForWidth(width)), water, (AskedFor(Planet.MountainsKey) ?? "").ToFloat((float)GlobeLook.PlanetMountains), (AskedFor(RealHeights.ConfigKey) ?? "").ToBool());
                config.SetString("landcover", "1");
                config.SetString("upheavelCommonness", "0");
            }
            if (answer == GlobeAnswer.None && (AskedFor(DiscoveredMap.ConfigKey) ?? "").ToBool()) config.SetBool(DiscoveredMap.ConfigKey, true);
            int strip = GlobeSize.Matching(width, SaveData.MapSizeZ)?.Strip ?? Globe.StripForWidth(width);
            config.SetInt(Globe.ConfigKey, answer != GlobeAnswer.Flat && Globe.WidthIsSupported(width) ? strip : 0);
            config.SetInt(Globe.WidthKey, width);
            config.SetInt(Globe.TerrainKey, Globe.NewestTerrain);
            config.SetInt(Globe.LengthKey, SaveData.MapSizeZ);
            bool islands = config.GetInt(Globe.TerrainKey) >= 6 && config.GetInt(Globe.ConfigKey) > 0 && Globe.IslandsFit(width, SaveData.MapSizeZ, strip);
            config.SetBool(Globe.IslandsKey, islands);
            if (islands)
            {
                SaveData.MapSizeZ = Globe.MapLength(width, SaveData.MapSizeZ, strip);
                config.SetString("worldLength", SaveData.MapSizeZ.ToString());
            }
            if (answer == GlobeAnswer.None) timeZones = width - 2 * strip >= TimeZones.SmallestUsual;
            if (!config.HasAttribute(TimeZones.ConfigKey)) config.SetBool(TimeZones.ConfigKey, timeZones);
            if (Globe.ReadConfig(config, width) && Globe.HasClimate) GlobeClimate.SetUpNewWorld(config);
            Keep();
            // Once more when it is known where the world starts
            sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, Keep);
        }
    }

    void SetUp()
    {
        var save = sapi.WorldManager.SaveGame;
        int width = SavedWidth();
        var config = save.WorldConfiguration;
        if (!Globe.ReadConfig(config, width))
        {
            Globe.Disable();
            sapi.Logger.Notification("[vsglobe] This world is not a globe (width {0}). Nothing is changed.", width);
            return;
        }

        Planet.Open(save, SaveData.MapSizeY);
        if (Planet.Current != null) sapi.Logger.Notification("[vsglobe] The land follows the picture {0}", config.GetString(Planet.NameKey));
        Planet.Current?.UseRealHeights(save, sapi.Logger);
        if (Planet.Current?.Real is { } heights)
        {
            sapi.Logger.Notification("[vsglobe] Real heights are downloaded for the land around players, zoom {0}", heights.Zoom);
            // The last time is after this has been thrown away
            sapi.Event.GameWorldSave += () => heights.Save(save);
            sapi.Event.RegisterGameTickListener(_ =>
            {
                foreach (var player in sapi.World.AllOnlinePlayers)
                {
                    if (player.Entity?.Pos is { } at) heights.Prepare(at.X, at.Z, Math.Max(256, player.WorldData.LastApprovedViewDistance) + 512);
                }
            }, 1000);
        }

        if (Planet.Current is { HasTrueHeights: true } && SaveData.MapSizeY > TallWorld.Usual)
        {
            TallWorld.Set(SaveData.MapSizeY - TallWorld.Usual);
            config.SetInt(TallWorld.ConfigKey, TallWorld.Higher);
            Climate.Sealevel = TerraGenConfig.seaLevel = RealHeights.SeaLevel(SaveData.MapSizeY);
            sapi.WorldManager.SetSeaLevel(TerraGenConfig.seaLevel);
        }
        int higher = GameMath.Clamp(config.GetInt(GlobeLook.SeaLevelKey), GlobeLook.LowestSea, GlobeLook.HighestSea);
        if (higher != 0)
        {
            // The game works out its own sea level each time a world is opened, just before this
            Climate.Sealevel = TerraGenConfig.seaLevel += higher;
            sapi.WorldManager.SetSeaLevel(TerraGenConfig.seaLevel);
        }

        sapi.Logger.Notification("[vsglobe] Globe is on: map {0} wide, {1} blocks around, strips of {2}", width, Globe.Period, Globe.Strip);
        Instance = this;
        TimeZones.AddCommands(sapi);
        ServerSpeed.MoreRoom(server, sapi.Logger);
        sapi.Event.SaveGameLoaded += CheckSize;
        // The game sets its rule for the sun just before this
        sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () => sapi.World.Calendar.OnGetSolarSphericalCoords =
            TimeZones.Around(sapi.World.Calendar.OnGetSolarSphericalCoords, sapi.World.Calendar));
        sapi.Event.ChunkColumnLoaded += OnColumnLoaded;
        sapi.Event.ChunkColumnUnloaded += OnColumnUnloaded;
        sapi.Event.RegisterGameTickListener(dt => Timed("server copies", () => OnTick(dt)), 20);
        sapi.Event.RegisterGameTickListener(_ => Timed("server creatures", () => SeamEntities.Sort(server, this)), 100);
        sapi.Event.RegisterGameTickListener(_ => Timed("server chests", SyncContainers), 500);
    }

    /// <summary>From serverconfig.json. The game itself leaves out settings that it doesn't know.</summary>
    string AskedFor(string setting) => server.IsDedicatedServer ? server.Config.WorldConfig?.WorldConfiguration?[setting]?.AsString() : null;

    /// <summary>
    /// Which land a new world on a server gets, null for the game's own. Unless something else is asked for that is the realistic land,
    /// but not where it can't join up around the poles, and not instead of the land of another mod.
    /// </summary>
    string LandForServer(int width)
    {
        if (LandScout.Active || !server.IsDedicatedServer) return null;
        if (AskedFor(Planet.NameKey) is { Length: > 0 } name) return name.Equals(Planet.GamesOwn, StringComparison.OrdinalIgnoreCase) ? null : name;
        int strip = GlobeSize.Matching(width, SaveData.MapSizeZ)?.Strip ?? Globe.StripForWidth(width);
        return Globe.WidthIsSupported(width) && Globe.IslandsFit(width, SaveData.MapSizeZ, strip) && !LandScouts.AnyLandMod(sapi) ? MadeLand.Name : null;
    }

    /// <param name="water">Null for what suits the picture.</param>
    void MakePlanet(string name, int around, double? water, double mountains, bool real)
    {
        try
        {
            if (name == MadeLand.Name)
            {
                var clock = Stopwatch.StartNew();
                RaiseWorld(MadeLand.WorldHeight(SaveData.MapSizeY));
                Planet.From(MadeLand.Once(Versions.Seed(sapi), around, MadeLand.WidthFor(around), water ?? MadeLand.UsualWater), around, mountains).Store(sapi.WorldManager.SaveGame, name);
                sapi.Logger.Notification("[vsglobe] Made the land of the whole planet in {0:0.0} s", clock.Elapsed.TotalSeconds);
                return;
            }
            var picture = PlanetPicture.Load(name);
            Planet.From(picture, around, water ?? picture.UsualWater, mountains).Store(sapi.WorldManager.SaveGame, name);
            if (!real || name != PlanetPicture.Earth || around < RealHeights.SmallestAround) return;
            RaiseWorld(RealHeights.WorldHeight(SaveData.MapSizeY, around));
            double sea = RealHeights.Lowest + (picture.SeaLevel(water ?? picture.UsualWater) + 0.5) / 65535 * (RealHeights.Highest - RealHeights.Lowest);
            sapi.WorldManager.SaveGame.WorldConfiguration.SetBool(RealHeights.ConfigKey, true);
            sapi.WorldManager.SaveGame.WorldConfiguration.SetDouble(RealHeights.SeaKey, Math.Abs(sea) < 2 ? 0 : sea);
        }
        catch (Exception e)
        {
            sapi.WorldManager.SaveGame.WorldConfiguration.RemoveAttribute(Planet.NameKey);
            sapi.Logger.Error("[vsglobe] Could not use the picture {0}, so this globe gets the game's own land: {1}", name, e);
        }
    }

    /// <summary>For a new world: high mountains need a high world.</summary>
    void RaiseWorld(int height)
    {
        if (height == SaveData.MapSizeY) return;
        SaveData.MapSizeY = height;
        sapi.WorldManager.SaveGame.WorldConfiguration.SetString("worldHeight", height.ToString());
        // The game worked this out before the world had its size
        Climate.Sealevel = TerraGenConfig.seaLevel = height - GuiScreenGlobe.RoomIn(height);
        sapi.WorldManager.SetSeaLevel(TerraGenConfig.seaLevel);
        sapi.Logger.Notification("[vsglobe] The world is {0} blocks high, so that there is room for the mountains", height);
    }

    static void Timed(string what, Action job)
    {
        var mark = Smoothness.Mark.Now;
        job();
        mark.Next(what);
    }

    /// <summary>
    /// The game writes down what kind of world it is before this mod has a say, and next only after five minutes. After a crash in
    /// between the world would no longer be a globe, so write it down again.
    /// </summary>
    void Keep()
    {
        try
        {
            using var stream = new FastMemoryStream();
            Patches.Need(typeof(SaveGame), "WillSave").Invoke(SaveData, new object[] { stream });
            object thread = AccessTools.Field(typeof(ServerMain), "chunkThread").GetValue(server);
            var database = (GameDatabase)AccessTools.Field(thread.GetType(), "gameDatabase").GetValue(thread);
            database.StoreSaveGame(SaveData, stream);
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[vsglobe] Can't write down the settings of the world yet: {0}", e.Message);
        }
    }

    /// <summary>The game has started with another seed, but only its weather has used it by now.</summary>
    void UseSeed(int seed)
    {
        if (Versions.Seed(sapi) == seed || !Versions.SetSeed(SaveData, seed)) return;
        var weather = sapi.ModLoader.GetModSystem<ModTemperature>();
        AccessTools.Field(typeof(ModTemperature), "YearlyTemperatureNoise").SetValue(weather, SimplexNoise.FromDefaultOctaves(3, 0.001, 0.95, seed + 12109));
        AccessTools.Field(typeof(ModTemperature), "DailyTemperatureNoise").SetValue(weather, SimplexNoise.FromDefaultOctaves(3, 1.0, 0.95, seed + 128109));
    }

    /// <summary>Wrong sizes would hide land from players, so better no globe than a broken one.</summary>
    void CheckSize()
    {
        if (SavedWidth() == Globe.Width) return;
        sapi.Logger.Error("[vsglobe] The map is {0} wide but the globe was set up for {1}. The globe is switched off.", SavedWidth(), Globe.Width);
        Instance = null;
        Globe.Disable();
    }

    public override void Dispose()
    {
        if (sapi == null) return;
        if (Instance == this) Instance = null;
        Globe.Disable();
        Planet.Close();
        sapi = null;
        Patches.Release();
    }

    // ---- Which columns are ready ----

    public bool ReadyToSend(int cx, int cz)
    {
        if (!Globe.IsCopyChunk(cx, cz) || mirrored.Contains((cx, cz))) return true;
        // Not loaded yet: let it through so the game loads it. Loaded but not copied yet: hold it back.
        return server.WorldMap.GetServerChunk(cx, 0, cz) == null;
    }

    /// <summary>Whether something can be moved from this chunk column to another copy without anyone noticing.</summary>
    public bool BothCopiesReady(int cx, int cz, Step step)
    {
        int otherX = step.ChunkX(cx, cz), otherZ = step.ChunkZ(cx, cz);
        return IsReady(cx, cz) && IsReady(otherX, otherZ);
    }

    bool IsReady(int cx, int cz) => server.WorldMap.GetServerChunk(cx, 0, cz) != null && (!Globe.IsCopyChunk(cx, cz) || mirrored.Contains((cx, cz)));

    static Step HomeOf(int cx, int cz) => Globe.HomeStep(cx * 32 + 16, cz * 32 + 16);

    void OnColumnLoaded(Vec2i coord, IWorldChunk[] chunks)
    {
        void Add(int cx, int cz)
        {
            if (queued.Add((cx, cz))) toMirror.Enqueue((cx, cz));
        }
        if (Globe.IsCopyChunk(coord.X, coord.Y)) Add(coord.X, coord.Y);
        else foreach (var step in Globe.ChunkCopies(coord.X, coord.Y)) Add(step.ChunkX(coord.X, coord.Y), step.ChunkZ(coord.X, coord.Y));
    }

    void OnColumnUnloaded(Vec3i coord)
    {
        if (Globe.IsCopyChunk(coord.X, coord.Z)) mirrored.Remove((coord.X, coord.Z));
        else foreach (var step in Globe.ChunkCopies(coord.X, coord.Z)) mirrored.Remove((step.ChunkX(coord.X, coord.Z), step.ChunkZ(coord.X, coord.Z)));
    }

    void OnTick(float dt)
    {
        // First what was built in a strip, or copying its whole column could undo that
        SyncChanges();
        long start = Stopwatch.GetTimestamp();
        while (toMirror.Count > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 8)
        {
            var column = toMirror.Dequeue();
            queued.Remove(column);
            if (!MirrorColumn(column.Item1, column.Item2)) continue;
            Smoothness.Count("border columns copied");
            resend.Add(new Vec2i(column.Item1, column.Item2));
        }
        // Resending starts again from the player outwards, so don't restart it for every single column
        if (resend.Count > 0 && (toMirror.Count == 0 || sapi.World.ElapsedMilliseconds - lastResend > 1000))
        {
            lastResend = sapi.World.ElapsedMilliseconds;
            foreach (var client in server.Clients.Values)
            {
                if (client.Player?.Entity is { } player) client.CurrentChunkSentRadius = Math.Min(client.CurrentChunkSentRadius, RadiusOfClosest((int)player.Pos.X / 32, (int)player.Pos.Z / 32));
            }
            resend.Clear();
        }
        SyncChanges();
    }

    /// <summary>Land is sent in rings around a player. This is the first ring that could have some of the new copies in it.</summary>
    int RadiusOfClosest(int x, int z)
    {
        int closest = int.MaxValue;
        void Look(int cx, int cz) => closest = Math.Min(closest, Math.Max(Math.Abs(cx - x), Math.Abs(cz - z)));
        foreach (var column in resend)
        {
            Look(column.X, column.Y);
            foreach (var step in Globe.ChunkCopies(column.X, column.Y)) Look(step.ChunkX(column.X, column.Y), step.ChunkZ(column.X, column.Y));
        }
        return closest;
    }

    // ---- Copying a whole column ----

    bool MirrorColumn(int stripX, int stripZ)
    {
        var home = HomeOf(stripX, stripZ);
        int sourceX = home.ChunkX(stripX, stripZ), sourceZ = home.ChunkZ(stripX, stripZ);
        var map = server.WorldMap;
        int height = map.ChunkMapSizeY;
        if (map.GetServerChunk(sourceX, 0, sourceZ) == null || map.GetServerChunk(stripX, 0, stripZ) == null) return false;

        var stripMap = (ServerMapChunk)map.GetMapChunk(stripX, stripZ);
        bool firstTime = stripMap?.GetModdata(CopiedKey) == null;

        applying = true;
        try
        {
            for (int cy = 0; cy < height; cy++)
            {
                var source = map.GetServerChunk(sourceX, cy, sourceZ);
                var target = map.GetServerChunk(stripX, cy, stripZ);
                if (source == null || target == null) return false;
                CopyChunk(source, target, home.Back, firstTime);
                long index = map.ChunkIndex3D(stripX, cy, stripZ);
                foreach (var client in server.Clients.Values) client.RemoveChunkSent(index);
            }
            CopyMapChunk((ServerMapChunk)map.GetMapChunk(sourceX, sourceZ), stripMap, home.Back.Turns);
            stripMap?.SetModdata(CopiedKey, new byte[] { 1 });
        }
        finally
        {
            applying = false;
        }
        mirrored.Add((stripX, stripZ));
        return true;
    }

    static readonly AccessTools.FieldRef<ChunkDataLayer, int[][]> Bits = AccessTools.FieldRefAccess<ChunkDataLayer, int[][]>("dataBits");
    static readonly AccessTools.FieldRef<ChunkDataLayer, int> BitCount = AccessTools.FieldRefAccess<ChunkDataLayer, int>("bitsize");
    /// <summary>One bit for each of eight blocks.</summary>
    static readonly Vector256<int> Eight = Vector256.Create(1, 2, 4, 8, 16, 32, 64, 128);
    readonly int[] now = new int[32768], before = new int[32768], turnedNow = new int[32768];

    /// <summary>
    /// All of a chunk at once. The game keeps for every block a number in a list of what is in that chunk, one bit of it in each of a few
    /// arrays. False when nothing was ever put in it.
    /// </summary>
    static bool Read(ChunkDataLayer layer, int[] into)
    {
        if (layer?.palette == null)
        {
            Array.Clear(into);
            return false;
        }
        layer.readWriteLock.AcquireReadLock();
        try
        {
            var bits = Bits(layer);
            var palette = layer.palette;
            int count = BitCount(layer);
            Span<int> words = stackalloc int[32];
            for (int row = 0; row < 1024; row++)
            {
                int same = 0;
                bool mixed = false;
                for (int k = 0; k < count; k++)
                {
                    int word = words[k] = bits[k][row];
                    if (word == -1) same |= 1 << k;
                    else if (word != 0) mixed = true;
                }
                var to = into.AsSpan(row * 32, 32);
                if (!mixed)
                {
                    to.Fill(palette[same]);
                    continue;
                }
                for (int part = 0; part < 32; part += 8)
                {
                    var number = Vector256<int>.Zero;
                    for (int k = 0; k < count; k++) number |= Vector256.ShiftRightLogical(Vector256.Equals(Vector256.Create(words[k] >> part) & Eight, Eight), 31) << k;
                    for (int i = 0; i < 8; i++) to[part + i] = palette[number.GetElement(i)];
                }
            }
        }
        finally { layer.readWriteLock.ReleaseReadLock(); }
        return true;
    }

    /// <summary>Turns a whole chunk, see <see cref="Turned"/>.</summary>
    static void Turn(int[] from, int[] to, int turns)
    {
        // Every layer is turned in the same way
        Span<int> places = stackalloc int[1024];
        for (int i = 0; i < 1024; i++) places[i] = Turned(i, turns);
        for (int y = 0; y < 32768; y += 1024)
        {
            for (int i = 0; i < 1024; i++) to[y + places[i]] = from[y + i];
        }
    }

    /// <summary>For each block or light the number it has in the chunk's list, 0 for not looked up yet. A dictionary took most of the time.</summary>
    int[] numbers = new int[1 << 16];
    readonly List<int> numbered = new();

    void ForgetNumbers()
    {
        foreach (int value in numbered) numbers[value] = 0;
        numbered.Clear();
    }


    /// <summary>Writes 32 blocks at a time, where they are different. The game does it for one after another, and new land is thousands of those.</summary>
    /// <param name="layer">It isn't always there before the first block is set.</param>
    /// <param name="set">The game's own way, which also adds something that wasn't in this chunk yet to its list.</param>
    void WriteRows(int[] wanted, int[] had, Func<ChunkDataLayer> layer, Action<int, int> set)
    {
        ForgetNumbers();
        Span<int> words = stackalloc int[32], each = stackalloc int[32];
        for (int row = 0; row < 1024; row++)
        {
            var want = wanted.AsSpan(row * 32, 32);
            if (want.SequenceEqual(had.AsSpan(row * 32, 32))) continue;
            // First everything has to be in the list, because that can change how it is kept
            int last = 0;
            for (int i = 0; i < 32; i++)
            {
                int value = want[i];
                if (value == last || value == 0) continue;
                last = value;
                while (value >= numbers.Length) Array.Resize(ref numbers, numbers.Length * 2);
                if (numbers[value] != 0) continue;
                var (list, count) = (layer()?.palette, layer()?.paletteCount ?? 0);
                int at = list == null ? -1 : Array.IndexOf(list, value, 1, count - 1);
                if (at < 0)
                {
                    set(row * 32 + i, value);
                    at = Array.IndexOf(layer().palette, value, 1);
                    if (layer().palette != list || layer().paletteCount != count + 1)
                    {
                        // It may have been tidied up, and then the others have another number now
                        ForgetNumbers();
                        (i, last) = (-1, 0);
                        continue;
                    }
                }
                numbers[value] = at;
                numbered.Add(value);
            }
            var to = layer();
            var bits = Bits(to);
            int planes = BitCount(to);
            words[..planes].Clear();
            int number = 0;
            last = 0;
            for (int i = 0; i < 32; i++)
            {
                int value = want[i];
                if (value != last) (last, number) = (value, numbers[value]);
                each[i] = number;
            }
            for (int part = 0; part < 32; part += 8)
            {
                var eight = Vector256.Create<int>(each.Slice(part, 8));
                // The highest bit of each is what can be taken out for all at once
                for (int k = 0; k < planes; k++) words[k] |= (int)((eight << (31 - k)).ExtractMostSignificantBits() << part);
            }
            to.readWriteLock.AcquireWriteLock();
            try
            {
                for (int k = 0; k < planes; k++) bits[k][row] = words[k];
            }
            finally { to.readWriteLock.ReleaseWriteLock(); }
        }
    }

    void CopyChunk(ServerChunk source, ServerChunk target, Step step, bool firstTime)
    {
        source.Unpack();
        target.Unpack();
        var from = (ChunkData)source.Data;
        var to = (ChunkData)target.Data;

        // Reading all of it at once is a lot faster than block by block, and then only the rows that are different have to be written
        int turns = step.Turns;
        void Write(ChunkDataLayer have, bool blocks, Func<ChunkDataLayer> to, Action<int, int> set)
        {
            // Not |, as both have to be read
            bool some = Read(have, now), others = Read(to(), before);
            if (!some && !others) return;
            var wanted = now;
            if (turns != 0)
            {
                Turn(now, turnedNow, turns);
                wanted = turnedNow;
                int last = 0, faced = 0;
                for (int i = 0; blocks && i < wanted.Length; i++)
                {
                    int id = wanted[i];
                    if (id == 0) continue;
                    if (id != last) (last, faced) = (id, Facing(id, step));
                    wanted[i] = faced;
                }
            }
            WriteRows(wanted, before, to, set);
        }
        Write(from.blocksLayer, true, () => to.blocksLayer, (j, solid) => to[j] = solid);
        Write(from.fluidsLayer, true, () => to.fluidsLayer, to.SetFluid);
        if (from.lightLayer == null) to.ClearLight();
        else Write(from.lightLayer, false, () => to.lightLayer, (j, light) => to.SetLight(j, (uint)light));

        target.Decors = CopyDecors(source, step);
        target.LightPositions = source.LightPositions == null ? null : new HashSet<int>(source.LightPositions.Select(i => Turned(i, turns)));
        target.Empty = source.Empty;

        // Creatures that were generated on the land we just replaced. Later ones really live there.
        if (firstTime && target.Entities != null)
        {
            foreach (var entity in target.Entities.Take(target.EntitiesCount).ToArray())
            {
                if (entity != null && entity is not EntityPlayer) server.DespawnEntity(entity, new EntityDespawnData { Reason = EnumDespawnReason.Removed });
            }
        }

        foreach (var old in Versions.AllEntities(target)) old.OnBlockUnloaded();
        Versions.ClearEntities(target);
        foreach (var be in Versions.AllEntities(source))
        {
            CloneBlockEntity(be, target, step);
        }
        target.MarkModified();
    }

    static void CopyMapChunk(ServerMapChunk source, ServerMapChunk target, int turns)
    {
        if (source == null || target == null) return;
        void Copy<T>(T[] from, T[] to)
        {
            for (int i = 0; i < 1024; i++) to[Turned(i, turns)] = from[i];
        }
        Copy(source.RainHeightMap, target.RainHeightMap);
        Copy(source.WorldGenTerrainHeightMap, target.WorldGenTerrainHeightMap);
        if (source.TopRockIdMap != null) Copy(source.TopRockIdMap, target.TopRockIdMap = new int[1024]);
        Copy(source.SnowAccum, target.SnowAccum);
        target.YMax = source.YMax;
        target.MarkDirty();
    }

    // ---- Blocks that face the other way in a copy over a pole ----

    /// <summary>Where a block of a chunk ends up when the chunk is turned. x is in the lowest five bits and z in the next five.</summary>
    public static int Turned(int index, int turns) => turns switch
    {
        0 => index,
        1 => index & ~1023 | (index & 31) << 5 | 31 - (index >> 5 & 31),
        2 => index ^ 1023,
        _ => index & ~1023 | 31 - (index & 31) << 5 | index >> 5 & 31,
    };

    readonly int[][] turnedBlocks = new int[4][];

    int Facing(int id, Step step)
    {
        if (!step.Turn || id == 0) return id;
        var turned = turnedBlocks[step.Turns] ??= new int[sapi.World.Blocks.Count];
        if (id >= turned.Length) return id;
        // 0 means not looked up yet
        return turned[id] != 0 ? turned[id] : turned[id] = TurnBlock(sapi.World.Blocks[id], step.Turns);
    }

    static readonly string[] FlowsClockwise = { "n", "ne", "e", "se", "s", "sw", "w", "nw" };

    int TurnBlock(Block block, int turns)
    {
        int After(Block one, int quarters)
        {
            if (one?.Code == null) return one?.Id ?? 0;
            // The game has no rule for flowing water, because water works out by itself where to flow
            string flow = one.Variant?["flow"];
            int way = flow == null ? -1 : Array.IndexOf(FlowsClockwise, flow);
            var code = way >= 0 ? one.CodeWithVariant("flow", FlowsClockwise[(way + 2 * quarters) % 8]) : one.GetRotatedBlockCode(90 * quarters);
            var found = code == null ? null : sapi.World.GetBlock(code);
            return found == null || found.Id == 0 ? one.Id : found.Id;
        }
        try
        {
            int turned = After(block, turns);
            // Turning back must give the same block again, or a change would not find its way back
            return turned != block.Id && After(sapi.World.Blocks[turned], 4 - turns) == block.Id ? turned : block.Id;
        }
        catch (Exception e)
        {
            sapi.Logger.VerboseDebug("[vsglobe] Could not turn {0}: {1}", block.Code, e.Message);
            return block.Id;
        }
    }

    /// <summary>Things stuck on the side of a block. The key holds the block's index, and above that the side and spot.</summary>
    Dictionary<int, Block> CopyDecors(ServerChunk source, Step step)
    {
        if (source.Decors == null) return null;
        if (!step.Turn) return new Dictionary<int, Block>(source.Decors);
        var result = new Dictionary<int, Block>();
        foreach (var (key, block) in source.Decors)
        {
            int index = Turned(DecorBits.Index3dFromIndex(key), step.Turns);
            var bits = new DecorBits(DecorBits.FaceAndSubpositionFromIndex(key));
            int face = bits.Face < 4 ? (bits.Face + step.Turns) % 4 : bits.Face;
            int side = (int)bits - bits.Face + face;
            // Spots on a top or bottom are counted along x and z, those on a side count the same way after turning
            if (face >= 4 && bits.SubPosition > 0) side += (TurnedSpot(bits.SubPosition, step.Turns, face == 5) - bits.SubPosition) * 6;
            result[index + DecorBits.FaceAndSubpositionToIndex(side)] = sapi.World.Blocks[Facing(block.Id, step)];
        }
        return result;
    }

    /// <summary>Spots count from 1 in rows of 16 along x. On the bottom of a block the rows count from the far side.</summary>
    static int TurnedSpot(int spot, int turns, bool bottom)
    {
        int x = (spot - 1) % 16, z = (spot - 1) / 16;
        if (bottom) z = 15 - z;
        for (int i = 0; i < turns; i++) (x, z) = (15 - z, x);
        return 1 + x + (bottom ? 15 - z : z) * 16;
    }

    // ---- Keeping both copies equal ----

    public void NoteChange(int x, int y, int z, bool decor)
    {
        if (applying || !Globe.Enabled || y >= server.WorldMap.MapSizeY || !Globe.Copies(x, z).Any()) return;
        changes.Enqueue(new Change(x, y, z, decor));
    }

    void SyncChanges()
    {
        if (changes.IsEmpty) return;
        batch.Clear();
        // An eruption or a flood can change thousands of blocks at once. The rest comes in the next tick
        long start = Stopwatch.GetTimestamp();
        applying = true;
        try
        {
            while ((batch.Count % 32 != 31 || Stopwatch.GetElapsedTime(start).TotalMilliseconds < 6) && changes.TryDequeue(out var change))
            {
                if (!batch.Add(change)) continue;
                foreach (var step in Globe.Copies(change.X, change.Z)) CopyBlock(change, step);
            }
        }
        finally
        {
            applying = false;
        }
        Smoothness.Count("border blocks changed", batch.Count);
    }

    void CopyBlock(Change change, Step step)
    {
        var map = server.WorldMap;
        var pos = new BlockPos(change.X, change.Y, change.Z, 0);
        var twinPos = step.Block(pos);
        if (!IsReady(pos.X / 32, pos.Z / 32) || !IsReady(twinPos.X / 32, twinPos.Z / 32)) return;

        var source = map.GetServerChunk(pos.X / 32, pos.Y / 32, pos.Z / 32);
        var target = map.GetServerChunk(twinPos.X / 32, pos.Y / 32, twinPos.Z / 32);
        if (source == null || target == null) return;
        source.Unpack();
        target.Unpack();

        var from = (ChunkData)source.Data;
        var to = (ChunkData)target.Data;
        int index = map.ChunkSizedIndex3D(change.X & 31, change.Y & 31, change.Z & 31);
        int twinIndex = Turned(index, step.Turns);

        if (change.Decor)
        {
            target.Decors = CopyDecors(source, step);
            target.MarkModified();
            map.MarkDecorsDirty(twinPos);
        }

        int solid = Facing(from.GetSolidBlock(index), step), oldSolid = to.GetSolidBlock(twinIndex);
        int fluid = Facing(from.GetFluid(index), step), oldFluid = to.GetFluid(twinIndex);
        if (solid != oldSolid || fluid != oldFluid)
        {
            if (solid != 0 || fluid != 0) target.Empty = false;
            if (solid != oldSolid)
            {
                to[twinIndex] = solid;
                map.UpdateLighting(oldSolid, solid, twinPos);
                map.SendSetBlock(solid, twinPos.X, twinPos.Y, twinPos.Z);
            }
            if (fluid != oldFluid)
            {
                to.SetFluid(twinIndex, fluid);
                map.UpdateLighting(oldFluid, fluid, twinPos);
            }
            // A solid block can wash away the water on the player's side, so always confirm it
            map.SendSetBlock(-fluid - 1, twinPos.X, twinPos.Y, twinPos.Z);

            var fromMap = (ServerMapChunk)map.GetMapChunk(change.X / 32, change.Z / 32);
            var toMap = (ServerMapChunk)map.GetMapChunk(twinPos.X / 32, twinPos.Z / 32);
            if (fromMap != null && toMap != null)
            {
                int column = (change.Z & 31) * 32 + (change.X & 31);
                toMap.RainHeightMap[Turned(column, step.Turns)] = fromMap.RainHeightMap[column];
                toMap.YMax = Math.Max(toMap.YMax, fromMap.YMax);
                toMap.MarkDirty();
            }
            target.MarkModified();
        }

        SyncBlockEntity(source, target, pos, step);
    }

    void SyncBlockEntity(ServerChunk source, ServerChunk target, BlockPos pos, Step step)
    {
        var twinPos = step.Block(pos);
        var be = Versions.EntityAt(source, pos);
        var twin = Versions.EntityAt(target, twinPos);
        if (be == null && twin == null) return;
        if (be != null) SilenceIfInStrip(be);

        if (be != null && twin != null && be.GetType() == twin.GetType())
        {
            var tree = Save(be, step);
            if (!tree.ToBytes().AsSpan().SequenceEqual(Save(twin, Step.None).ToBytes()))
            {
                twin.FromTreeAttributes(tree, server);
                target.MarkModified();
                server.WorldMap.MarkBlockEntityDirty(twinPos);
            }
            return;
        }

        if (twin != null)
        {
            twin.OnBlockUnloaded();
            target.RemoveBlockEntity(twinPos);
        }
        if (be != null) CloneBlockEntity(be, target, step);
        target.MarkModified();
        server.WorldMap.MarkBlockEntityDirty(twinPos);
    }

    /// <summary>
    /// The game doesn't report items moving in or out of a chest, so containers a player could reach on
    /// both sides of the seam are compared with what they held last time. The side that changed wins.
    /// </summary>
    void SyncContainers()
    {
        var map = server.WorldMap;
        applying = true;
        try
        {
            foreach (var (cx, cz) in mirrored)
            {
                if (!TouchesRealLand(cx, cz)) continue;
                var home = HomeOf(cx, cz);
                for (int cy = 0; cy < map.ChunkMapSizeY; cy++)
                {
                    var strip = map.GetServerChunk(cx, cy, cz);
                    var real = map.GetServerChunk(home.ChunkX(cx, cz), cy, home.ChunkZ(cx, cz));
                    if (strip == null || real == null || Versions.CountEntities(strip) == 0) continue;
                    foreach (var be in Versions.AllEntities(strip))
                    {
                        if (be is IBlockEntityContainer) SyncContainer(strip, real, be, home);
                    }
                }
            }
        }
        finally
        {
            applying = false;
        }
    }

    static bool TouchesRealLand(int cx, int cz)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!Globe.IsCopyChunk(cx + dx, cz + dz)) return true;
            }
        }
        return false;
    }

    void SyncContainer(ServerChunk strip, ServerChunk real, BlockEntity copy, Step home)
    {
        var pos = copy.Pos;
        var realPos = home.Block(pos);
        if (Versions.EntityAt(real, realPos) is not { } original) return;

        var copyNow = Save(copy, home).ToBytes();
        var realNow = Save(original, Step.None).ToBytes();
        if (!copyNow.AsSpan().SequenceEqual(realNow))
        {
            bool copyChanged = lastContents.TryGetValue(realPos, out var last)
                && realNow.AsSpan().SequenceEqual(last) && !copyNow.AsSpan().SequenceEqual(last);
            if (copyChanged)
            {
                SyncBlockEntity(strip, real, pos, home);
                realNow = copyNow;
            }
            else SyncBlockEntity(real, strip, realPos, home.Back);
        }
        lastContents[realPos] = realNow;
    }

    Dictionary<int, AssetLocation> blockCodes, itemCodes;

    /// <summary>What a block entity holds, as it should be in another copy.</summary>
    TreeAttribute Save(BlockEntity be, Step step)
    {
        var tree = new TreeAttribute();
        be.ToTreeAttributes(tree);
        var pos = step.Block(be.Pos);
        if (step.Turn && be is IRotatable)
        {
            // The game turns the saved data of a block entity that isn't in the world, like when it places a building
            blockCodes ??= sapi.World.Blocks.Where(b => b?.Code != null).ToDictionary(b => b.Id, b => b.Code);
            itemCodes ??= sapi.World.Items.Where(i => i?.Code != null).ToDictionary(i => i.Id, i => i.Code);
            if (Create(be, pos, step) is IRotatable turner) turner.OnTransformed(server, tree, 90 * step.Turns, blockCodes, itemCodes, null);
        }
        tree.SetInt("posx", pos.X);
        tree.SetInt("posz", pos.Z);
        return tree;
    }

    BlockEntity Create(BlockEntity like, BlockPos pos, Step step)
    {
        string name = sapi.ClassRegistry.GetBlockEntityClass(like.GetType());
        if (name == null) return null;
        var created = sapi.ClassRegistry.CreateBlockEntity(name);
        created.Pos = pos.Copy();
        created.CreateBehaviors(sapi.World.Blocks[Facing(like.Block.Id, step)], server);
        return created;
    }

    void CloneBlockEntity(BlockEntity be, ServerChunk target, Step step)
    {
        try
        {
            var clone = Create(be, step.Block(be.Pos), step);
            if (clone == null) return;
            clone.FromTreeAttributes(Save(be, step), server);
            clone.Initialize(sapi);
            Versions.SetEntity(target, clone);
            SilenceIfInStrip(clone);
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[vsglobe] Could not copy {0} at {1}", be.GetType().Name, be.Pos);
            sapi.Logger.Warning(e);
        }
    }

    /// <summary>Only the real one runs (burns, grows, cooks). The copy in the strip just follows it.</summary>
    void SilenceIfInStrip(BlockEntity be)
    {
        if (!Globe.IsCopy(be.Pos.X, be.Pos.Z)) return;
        var handlers = TickHandlers(be);
        if (handlers == null || handlers.Count == 0) return;
        foreach (long id in handlers) sapi.Event.UnregisterGameTickListener(id);
        handlers.Clear();
    }

    // ---- Self check, used by /globe check ----

    public string Check()
    {
        var map = server.WorldMap;
        long blocks = 0, wrong = 0, light = 0, beWrong = 0, be = 0;
        foreach (var (stripX, stripZ) in mirrored)
        {
            var home = HomeOf(stripX, stripZ);
            var back = home.Back;
            int turns = back.Turns;
            for (int cy = 0; cy < map.ChunkMapSizeY; cy++)
            {
                var a = map.GetServerChunk(home.ChunkX(stripX, stripZ), cy, home.ChunkZ(stripX, stripZ));
                var b = map.GetServerChunk(stripX, cy, stripZ);
                if (a == null || b == null) continue;
                a.Unpack_ReadOnly();
                b.Unpack_ReadOnly();
                var da = (ChunkData)a.Data;
                var db = (ChunkData)b.Data;
                for (int i = 0; i < 32768; i++)
                {
                    blocks++;
                    if (Facing(da.GetSolidBlock(i), back) != db.GetSolidBlock(Turned(i, turns)) || Facing(da.GetFluid(i), back) != db.GetFluid(Turned(i, turns))) wrong++;
                    if ((da.lightLayer?.Get(i) ?? 0) != (db.lightLayer?.Get(Turned(i, turns)) ?? 0)) light++;
                }
                be += Versions.CountEntities(a);
                if (Versions.CountEntities(a) != Versions.CountEntities(b)) beWrong++;
            }
        }
        return $"{mirrored.Count} columns copied, {blocks} blocks compared, {wrong} different, {light} with different light, {be} block entities, {beWrong} chunks with a different number of them";
    }
}
