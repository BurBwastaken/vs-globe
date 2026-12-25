using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// Keeps the clouds where they are when the player is moved to another part of the map. The game makes its clouds in squares on a
/// map of their own, around the player. That map doesn't jump along: it only remembers how far the player's place is from
/// the place on the cloud map, and when the land turns, the squares turn with it.
/// The shapes come from noise on the cloud map, so they never repeat, also where the weather is the same everywhere.
/// </summary>
public static class CloudLayer
{
    internal const int TileSize = 50;

    /// <summary>
    /// The place on the cloud map is the player's place plus X and Z. Noise leads from the squares of the cloud map, without the
    /// wind, to those of the noise. Replaced as a whole, because another thread reads it.
    /// </summary>
    sealed record Place(double X, double Z, Step Noise);

    static volatile Place now = new(0, 0, Step.None);

    // For patterns that a shader makes: how the cloud map is turned, and how far it is moved, in squares
    static int turns;
    static double moveX, moveZ;

    /// <summary>One of the two kinds of clouds the game has. Only one of them is in use at a time.</summary>
    abstract class Layer
    {
        public WeatherDataReaderPreLoad Reader;
        public abstract bool InUse { get; }
        /// <summary>The other thread has finished a round and waits for the next frame.</summary>
        public abstract bool Waiting { get; }
        /// <summary>The middle of the cloud map, as it will be from the next frame on: in squares, how far the wind took them, and in blocks.</summary>
        public abstract (int X, int Z, int WindX, int WindZ, double BlockX, double BlockZ) Middle { get; }
        /// <summary>How far the wind has taken the squares since they last moved on by a whole one.</summary>
        public abstract (double X, double Z) Drift { get; }
        public abstract void Turn(int turns);
        public abstract void Renew();
    }

    sealed class Layer<TRenderer, TTile, TState> : Layer where TRenderer : class
    {
        public TRenderer Renderer;
        public Func<TRenderer, (double X, double Z)> Wind;
        public Func<TRenderer, int> Length;
        public Func<TState, (int X, int Z, int WindX, int WindZ)> Read;
        public Func<TTile, (short X, short Z)> Grid;
        public Action<TTile, short, short> SetGrid;
        public Action<TRenderer> AtOnce;

        static readonly AccessTools.FieldRef<TRenderer, TTile[]> Tiles = AccessTools.FieldRefAccess<TRenderer, TTile[]>("Tiles"), Spare = AccessTools.FieldRefAccess<TRenderer, TTile[]>("tempTiles");
        static readonly AccessTools.FieldRef<TRenderer, TState> Committed = AccessTools.FieldRefAccess<TRenderer, TState>("committedState"), Next = AccessTools.FieldRefAccess<TRenderer, TState>("offThreadState");
        static readonly AccessTools.FieldRef<TRenderer, bool> Ready = AccessTools.FieldRefAccess<TRenderer, bool>("newStateRready"), First = AccessTools.FieldRefAccess<TRenderer, bool>("isFirstTick");
        static readonly AccessTools.FieldRef<TRenderer, float> SpeedX = AccessTools.FieldRefAccess<TRenderer, float>("cloudSpeedX"), SpeedZ = AccessTools.FieldRefAccess<TRenderer, float>("cloudSpeedZ");
        readonly AccessTools.FieldRef<TRenderer, bool> shown;

        public Layer(TRenderer renderer, string shownField)
        {
            Renderer = renderer;
            shown = AccessTools.FieldRefAccess<TRenderer, bool>(shownField);
            Reader = AccessTools.FieldRefAccess<TRenderer, WeatherDataReaderPreLoad>("wreaderpreload")(renderer);
        }

        public override bool InUse => shown(Renderer) && !First(Renderer);
        public override bool Waiting => System.Threading.Volatile.Read(ref Ready(Renderer));

        public override (int, int, int, int, double, double) Middle
        {
            get
            {
                var next = Read(Next(Renderer));
                var before = Read(Committed(Renderer));
                var (windX, windZ) = Wind(Renderer);
                return (next.X, next.Z, next.WindX, next.WindZ,
                    (next.X - next.WindX + before.WindX) * TileSize + windX, (next.Z - next.WindZ + before.WindZ) * TileSize + windZ);
            }
        }

        public override (double X, double Z) Drift
        {
            get
            {
                var (x, z) = Wind(Renderer);
                return (x % TileSize, z % TileSize);
            }
        }

        public override void Turn(int turns)
        {
            var step = new Step(turns, 0, 0);
            int length = Length(Renderer), half = length / 2;
            var tiles = Tiles(Renderer);
            var turned = Spare(Renderer);
            foreach (var tile in tiles)
            {
                var (x, z) = Grid(tile);
                int toX = GameMath.Mod(step.BlockX(x, z) + half, length), toZ = GameMath.Mod(step.BlockZ(x, z) + half, length);
                SetGrid(tile, (short)(toX - half), (short)(toZ - half));
                turned[toX * length + toZ] = tile;
            }
            (Tiles(Renderer), Spare(Renderer)) = (turned, tiles);
            // The wind goes on in the direction it had, and then slowly takes the one from here
            var (speedX, speedZ) = step.To(SpeedX(Renderer), SpeedZ(Renderer));
            (SpeedX(Renderer), SpeedZ(Renderer)) = ((float)speedX, (float)speedZ);
        }

        public override void Renew() => AtOnce(Renderer);
    }

    static readonly List<Layer> layers = new();
    static ICoreClientAPI capi;
    static long heldAt = -1000;
    static double lastX = double.NaN, lastZ;

    public static void StartClient(ICoreClientAPI api)
    {
        capi = api;
        now = new Place(0, 0, Step.None);
        turns = 0;
        moveX = moveZ = 0;
        heldAt = -1000;
        lastX = double.NaN;
        lock (layers) layers.Clear();
        lock (caches) caches.Clear();
    }

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(CloudLayer), name));
        foreach (var type in new[] { typeof(CloudRenderer), AccessTools.TypeByName("FluffyClouds.CloudRendererMap") })
        {
            harmony.Patch(Patches.Need(type, "InitCloudTiles"), postfix: Mine(type == typeof(CloudRenderer) ? nameof(FlatMade) : nameof(ThickMade)));
            harmony.Patch(Patches.Need(type, "CloudTick"), prefix: Mine(nameof(BeforeTick)));
        }
        harmony.Patch(Patches.Need(typeof(WeatherDataReaderBase), "ensureCloudTileCacheIsFresh"), prefix: Mine(nameof(KnowWind)));
    }

    static void FlatMade(CloudRenderer __instance)
    {
        Add(__instance, () => new Layer<CloudRenderer, CloudTile, CloudTilesState>(__instance, "renderClouds")
        {
            Wind = r => (r.windOffsetX, r.windOffsetZ),
            Length = r => r.CloudTileLength,
            Read = s => (s.CenterTilePos.X, s.CenterTilePos.Z, s.WindTileOffsetX, s.WindTileOffsetZ),
            Grid = t => (t.GridXOffset, t.GridZOffset),
            SetGrid = (t, x, z) => (t.GridXOffset, t.GridZOffset) = (x, z),
            AtOnce = r => r.instantTileBlend = true,
        });
    }

    static void ThickMade(object __instance) => AddThick((FluffyClouds.CloudRendererMap)__instance);

    internal static void AddThick(FluffyClouds.CloudRendererMap renderer)
    {
        Add(renderer, () => new Layer<FluffyClouds.CloudRendererMap, FluffyClouds.CloudTile, FluffyClouds.CloudTilesState>(renderer, "renderCloudMap")
        {
            Wind = r => (r.windOffsetX, r.windOffsetZ),
            Length = r => r.CloudTileLength,
            Read = s => (s.CenterTilePos.X, s.CenterTilePos.Z, s.WindTileOffsetX, s.WindTileOffsetZ),
            Grid = t => (t.GridXOffset, t.GridZOffset),
            SetGrid = (t, x, z) => (t.GridXOffset, t.GridZOffset) = (x, z),
            AtOnce = r => r.instantTileBlend = true,
        });
    }

    static readonly HashSet<object> known = new(ReferenceEqualityComparer.Instance);

    static void Add(object renderer, Func<Layer> make)
    {
        lock (layers)
        {
            if (layers.Count == 0) known.Clear();
            if (known.Add(renderer)) layers.Add(make());
        }
    }

    static Layer Active()
    {
        lock (layers) return layers.Find(layer => layer.InUse);
    }

    // ---- Crossing ----

    public static double X(EntityPos pos) => pos.X + now.X;
    public static double Z(EntityPos pos) => pos.Z + now.Z;

    /// <summary>
    /// Ask this before turning. The clouds are worked out on another thread, and their squares can only be turned between two rounds.
    /// That takes a few frames, in which the clouds stand still.
    /// </summary>
    public static bool ReadyToTurn()
    {
        heldAt = Environment.TickCount64;
        return Active()?.Waiting ?? true;
    }

    static bool BeforeTick(object __instance)
    {
        if (!Globe.Enabled) return true;
        if (Environment.TickCount64 - heldAt < 100) return false;
        var pos = capi?.World.Player?.Entity?.Pos;
        if (pos == null) return true;
        // After a teleport there is another sky, and it doesn't have to grow slowly
        double x = X(pos), z = Z(pos);
        if (Math.Abs(x - lastX) + Math.Abs(z - lastZ) > 1500) Active()?.Renew();
        (lastX, lastZ) = (x, z);
        return true;
    }

    /// <summary>The player goes to another place that shows the same land.</summary>
    public static void Cross(Step offset)
    {
        heldAt = -1000;
        var old = now;
        if (!offset.Turn)
        {
            now = old with { X = old.X - offset.X, Z = old.Z - offset.Z };
            return;
        }
        var layer = Active();
        if (layer == null || !layer.Waiting)
        {
            // Nothing to turn, or it takes too long. Then the clouds are made again
            layer?.Renew();
            return;
        }
        var middle = layer.Middle;
        var turn = new Step(offset.Turns, 0, 0);
        layer.Turn(offset.Turns);

        // Everything turns around the middle of the cloud map, and the player there with it
        var (x, z) = turn.To(old.X - middle.BlockX, old.Z - middle.BlockZ);
        int atX = middle.X - middle.WindX, atZ = middle.Z - middle.WindZ;
        var around = new Step(offset.Turns, atX - (int)turn.ToX(atX, atZ), atZ - (int)turn.ToZ(atX, atZ));
        now = new Place(middle.BlockX + x - offset.X, middle.BlockZ + z - offset.Z, around.Back.Then(old.Noise));

        // The same for the patterns in the shader, which counts from the start of the world
        var spawn = capi.World.DefaultSpawnPosition;
        double fromX = (middle.BlockX - spawn.X) / TileSize, fromZ = (middle.BlockZ - spawn.Z) / TileSize;
        var (keepX, keepZ) = Pattern(fromX, fromZ);
        turns = turns - offset.Turns & 3;
        var (nowX, nowZ) = new Step(turns, 0, 0).To(fromX, fromZ);
        (moveX, moveZ) = (keepX - nowX, keepZ - nowZ);
    }

    static (double X, double Z) Pattern(double x, double z)
    {
        (x, z) = new Step(turns, 0, 0).To(x, z);
        return (x + moveX, z + moveZ);
    }

    internal static Vec2f ShaderTurn => turns switch { 1 => new Vec2f(0, 1), 2 => new Vec2f(-1, 0), 3 => new Vec2f(0, -1), _ => new Vec2f(1, 0) };
    internal static Vec2f ShaderMove => new((float)moveX, (float)moveZ);

    // ---- The weather of a square ----

    /// <summary>What is known about one that reads the weather for clouds. Each has its own thread.</summary>
    sealed class Reading
    {
        public Layer Layer;
        public int WindX, WindZ;
        public double DriftX, DriftZ;
        public (int, int) Regions = (int.MinValue, 0);
    }

    static Reading ReadingOf(WeatherDataReaderBase reader)
    {
        lock (layers)
        {
            foreach (var layer in layers)
            {
                if (ReferenceEquals(layer.Reader, reader)) return readings.GetValue(reader, _ => new Reading { Layer = layer });
            }
        }
        return null;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WeatherDataReaderBase, Reading> readings = new();

    public static bool IsForClouds(WeatherDataReaderBase reader) => ReadingOf(reader) != null;

    /// <summary>The game made a piece of noise for every weather region here. That isn't used any more.</summary>
    static bool KnowWind(WeatherDataReaderBase __instance, Vec3i tilePos)
    {
        if (!Globe.Enabled || ReadingOf(__instance) is not { } reading) return true;
        (reading.WindX, reading.WindZ) = (-tilePos.X, -tilePos.Z);
        (reading.DriftX, reading.DriftZ) = reading.Layer.Drift;
        return false;
    }

    /// <summary>Remembers for which weather regions a reader is set. False if it has to be set for others.</summary>
    internal static bool IsSetFor(WeatherDataReaderBase reader, int west, int north) => ReadingOf(reader)?.Regions == (west, north);
    internal static void SetFor(WeatherDataReaderBase reader, int west, int north)
    {
        if (ReadingOf(reader) is { } reading) reading.Regions = (west, north);
    }

    internal static double OnMapX(double x) => x - now.X;
    internal static double OnMapZ(double z) => z - now.Z;

    /// <summary>The middle of a square, given its corner. After a turn that is still the middle.</summary>
    internal static Vec3d MiddleOf(WeatherDataReaderBase reader, Vec3d corner)
    {
        var reading = ReadingOf(reader);
        return corner.AddCopy(TileSize / 2.0 + reading.DriftX, 0, TileSize / 2.0 + reading.DriftZ);
    }

    /// <summary>The real place under a place on the cloud map, however far away it is.</summary>
    internal static (double X, double Z) RealPlace(double x, double z)
    {
        var place = now;
        var pos = capi?.World.Player?.Entity?.Pos;
        return pos == null ? (x, z) : RealPlace(x - place.X, z - place.Z, pos.X, pos.Z);
    }

    /// <summary>
    /// The same for a place counted from the player, on the map without end that goes on from where the player is. Going over a pole
    /// that is the way on the land straight ahead, whether the player is still in front of the lid or on it.
    /// </summary>
    public static (double X, double Z) RealPlace(double x, double z, double playerX, double playerZ)
    {
        double Around(double at) => Globe.West + GameMath.Mod(at - Globe.West, Globe.Period);
        int lid = Globe.LidAt(playerZ), from = -1;
        if (lid == 0)
        {
            if (z >= Globe.North && z < Globe.South) return (Around(x), z);
            lid = z < Globe.North ? 1 : -1;
            int side = (int)Math.Floor((playerX - Globe.Width / 2.0) / Globe.Lid + 0.5);
            from = side & 3;
            double turn = (side - from) * Globe.Lid;
            var onto = Globe.SideOfLid(lid > 0, from);
            (x, z) = onto.To(x - turn, z);
            (playerX, playerZ) = onto.To(playerX - turn, playerZ);
        }
        double half = Globe.Lid / 2.0, middleX = Globe.LidWest + half, middleZ = Globe.LidNorth(lid > 0) + half;
        if (Math.Max(Math.Abs(x - middleX), Math.Abs(z - middleZ)) < half) return (x, z);

        // Outside of the lid the four sides meet at a line at each corner, the same one as for far land (FarLand.AroundLid)
        (double X, double Z) Out(int side) => Globe.SideOfLid(lid > 0, side & 3).Direction(0, lid);
        double ToEdge(int side)
        {
            var (outX, outZ) = Out(side);
            return (side & 3) == from ? 0 : Math.Max(half - 2 * Globe.Margin - (playerX - middleX) * outX - (playerZ - middleZ) * outZ, 0.001);
        }
        double Within(int side, int other)
        {
            var (outX, outZ) = Out(side);
            var (nextX, nextZ) = Out(other);
            double own = ToEdge(side), angle = Math.PI / 2 * own / (own + ToEdge(other)), cos = Math.Cos(angle), sin = Math.Sin(angle);
            return (x - middleX - half * (outX + nextX)) * (outX * cos - nextX * sin) + (z - middleZ - half * (outZ + nextZ)) * (outZ * cos - nextZ * sin);
        }
        int best = 0;
        double most = double.MinValue;
        for (int side = 0; side < 4; side++)
        {
            double within = Math.Min(Within(side, side + 1), Within(side, side + 3));
            if (within > most) (most, best) = (within, side);
        }
        (x, z) = Globe.SideOfLid(lid > 0, best).Back.To(x, z);
        return (Around(x), GameMath.Clamp(z, Globe.North, Globe.South - 1));
    }

    /// <summary>How thick the clouds of the regions around are here, by the same rules as the game's.</summary>
    internal static double Thickness(WeatherDataReaderBase reader, int tileX, int tileZ)
    {
        var reading = ReadingOf(reader);
        var noise = now.Noise;
        int x = tileX - reading.WindX, z = tileZ - reading.WindZ;
        (x, z) = (noise.BlockX(x, z), noise.BlockZ(x, z));
        float time = (float)(capi.World.Calendar.TotalDays / 10);
        var sims = reader.AdjacentSims;
        double first = Of(sims[0]), second = sims[1] == sims[0] ? first : Of(sims[1]);
        double third = sims[2] == sims[0] ? first : Of(sims[2]), fourth = sims[3] == sims[0] ? first : sims[3] == sims[1] ? second : Of(sims[3]);
        return GameMath.BiLerp(first, second, third, fourth, reader.LerpLeftRight, reader.LerpTopBot);

        double Of(WeatherSimulationRegion sim)
        {
            if (sim.IsDummy) return 0;
            float weight = sim.Weight;
            double result = weight <= 0 ? 0 : Density(sim.NewWePattern) * weight;
            return weight >= 1 ? result : result + Density(sim.OldWePattern) * (1 - weight);
        }

        double Density(WeatherPattern pattern) =>
            GameMath.Clamp(pattern.State.nowbaseThickness + (pattern.LocationalCloudThicknessGen == null ? 0 : CacheOf(pattern).At(x, z, time)), 0, 1) * pattern.State.nowThicknessMul;
    }

    // ---- Noise ----

    static readonly ConcurrentDictionary<int, NoiseCache> caches = new();

    /// <summary>A kind of weather has the same noise in every region.</summary>
    static NoiseCache CacheOf(WeatherPattern pattern) =>
        caches.TryGetValue(pattern.State.Index, out var cache) ? cache : caches.GetOrAdd(pattern.State.Index, _ => new NoiseCache(pattern.LocationalCloudThicknessGen));

    /// <summary>A square keeps its noise while the wind takes it along, except that it slowly changes with time. So most of it can be kept.</summary>
    sealed class NoiseCache(SimplexNoise noise)
    {
        const int Size = 512;
        readonly (int X, int Z, float Time, float Value)[] known = NewCache();

        static (int, int, float, float)[] NewCache()
        {
            var empty = new (int, int, float, float)[Size * Size];
            Array.Fill(empty, (0, 0, -1e9f, 0));
            return empty;
        }

        public double At(int x, int z, float time)
        {
            ref var at = ref known[(x & Size - 1) * Size + (z & Size - 1)];
            // Not all at the same moment
            float old = 0.001f + (x * 7 + z * 13 & 15) * 0.0001f;
            if (at.X != x || at.Z != z || Math.Abs(time - at.Time) > old) at = (x, z, time, (float)GameMath.Clamp(noise.Noise(x / 20.0, z / 20.0, time), 0, 1));
            return at.Value;
        }
    }
}
