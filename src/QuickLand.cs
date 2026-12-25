using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>
/// Works out from the seed what the surface of the land looks like, without making the land. The game decides for every single block
/// whether it is ground. This only looks for the highest one, with the same rules and the same noise, and only as many places as can
/// be seen. Nothing here changes after the start, so all processor cores can work on it at once.
/// Only for land with the game's own shape. With a terrain mod FarSketch asks that mod instead, which is slower.
/// </summary>
public sealed class QuickLand
{
    const int Blend = RoundLayer.Blend;
    const double SeventyFive = 763.6753236814714, Hundred = 1909.1883092036783;

    /// <summary>What lies on top of one place. Without water, Water is 0.</summary>
    public struct Surface
    {
        /// <summary>The height of the highest ground, and the blocks from there down.</summary>
        public int Top, First, Second, Third, Rock, Water;
        /// <summary>How high the water stands when that isn't the sea.</summary>
        public int WaterTop;
    }

    /// <summary>The game's maps for one square of 512 blocks.</summary>
    public sealed class Area
    {
        public ServerMapRegion Region;
        public LerpedWeightedIndex2DMap Landforms, Provinces;
    }

    readonly ServerMain server;
    readonly ICoreServerAPI api;
    readonly GlobalConfig blocks;
    readonly int height, seaLevel, regionSize, regionChunks, octaves;
    readonly NewNormalizedSimplexFractalNoise terrain;
    readonly SimplexNoise warpX, warpZ, rockX, rockZ, soilX, soilZ;
    readonly NormalizedSimplexNoise upheaval;
    readonly LandformVariant[] landforms;
    readonly RockStrataConfig strata;
    readonly GeologicProvinces provinces;
    readonly BlockLayerConfig layers;
    readonly PolarSea sea;
    readonly MapRegionGeneratorDelegate[] mapMakers;
    readonly double slow;
    readonly float oceanDepth;
    readonly StoryStructureLocation ruined;
    readonly SimplexNoise ruinEdge;
    readonly NormalizedSimplexNoise ruinKind;
    readonly byte[] cracks;
    readonly int cracksWide, cracksLong;

    static T Private<T>(object from, string name) => (T)(AccessTools.Field(from.GetType(), name) ?? throw new MissingFieldException("vsglobe: " + name)).GetValue(from);

    /// <summary>Null when the land here isn't shaped by the game alone.</summary>
    public static QuickLand For(ICoreServerAPI api, IWorldGenHandler handler)
    {
        if (!Globe.Enabled || Globe.TerrainVersion < 2 || api.WorldManager.SaveGame.WorldType != "standard") return null;
        var steps = handler.OnChunkColumnGen[(int)EnumWorldGenPass.Terrain];
        var known = new[] { typeof(GenTerra).Assembly, typeof(QuickLand).Assembly, typeof(ServerMain).Assembly, typeof(GenDevastationLayer).Assembly };
        if (steps.Any(step => !known.Contains(step.Method.DeclaringType?.Assembly)) || !steps.Any(step => step.Target is GenTerra)) return null;
        foreach (var method in new[] { Patches.Need(typeof(GenTerra), "generate"), Patches.Need(typeof(GenTerra), "OnChunkColumnGen"), RoundTerrain.ColumnMethod(), Patches.Need(typeof(GenBlockLayers), "OnChunkColumnGeneration"), Patches.Need(typeof(GenRockStrataNew), "genBlockColumn") })
        {
            if (Harmony.GetPatchInfo(method)?.Owners.Any(owner => owner != Patches.Id) == true) return null;
        }
        return new QuickLand(api, handler);
    }

    QuickLand(ICoreServerAPI api, IWorldGenHandler handler)
    {
        this.api = api;
        server = (ServerMain)api.World;
        blocks = GlobalConfig.GetInstance(api);
        height = api.WorldManager.MapSizeY;
        seaLevel = TerraGenConfig.seaLevel;
        regionSize = api.WorldManager.RegionSize;
        regionChunks = regionSize / 32;

        var terra = api.ModLoader.GetModSystem<GenTerra>();
        octaves = Private<int>(terra, "terrainGenOctaves");
        terrain = Private<NewNormalizedSimplexFractalNoise>(terra, "terrainNoise");
        warpX = Private<SimplexNoise>(terra, "distort2dx");
        warpZ = Private<SimplexNoise>(terra, "distort2dz");
        upheaval = Private<NormalizedSimplexNoise>(terra, "geoUpheavalNoise");
        landforms = NoiseLandforms.landforms.LandFormsByIndex;
        slow = 0.5 / TerraGenConfig.terrainNoiseVerticalScale;
        oceanDepth = height / 256 * 0.33333f;

        var rocks = api.ModLoader.GetModSystem<GenRockStrataNew>();
        strata = Private<RockStrataConfig>(rocks, "strata");
        rockX = Private<SimplexNoise>(rocks, "distort2dx");
        rockZ = Private<SimplexNoise>(rocks, "distort2dz");
        provinces = NoiseGeoProvince.provinces;

        var soil = api.ModLoader.GetModSystem<GenBlockLayers>();
        layers = Private<BlockLayerConfig>(soil, "blockLayerConfig");
        soilX = Private<SimplexNoise>(soil, "distort2dx");
        soilZ = Private<SimplexNoise>(soil, "distort2dz");
        if (Globe.Islands) sea = new PolarSea(Versions.Seed(api));
        var ruin = api.ModLoader.GetModSystem<GenDevastationLayer>();
        ruined = Private<StoryStructureLocation>(ruin, "devastationLocation");
        if (TerraGenConfig.DoDecorationPass && ruined != null && GenDevastationLayer.DevastationBlockIds != null)
        {
            ruinEdge = Private<SimplexNoise>(ruin, "distDistort");
            ruinKind = Private<NormalizedSimplexNoise>(ruin, "devastationDensity");
            cracks = Private<byte[]>(ruin, "noisemap");
            (cracksWide, cracksLong) = (Private<int>(ruin, "cellnoiseWidth"), Private<int>(ruin, "cellnoiseHeight"));
        }
        else ruined = null;
        mapMakers = handler.OnMapRegionGen.Where(step => step.Target is GenMaps or GenRockStrataNew).ToArray();
    }

    // ---- The game's maps ----

    static readonly AccessTools.FieldRef<ServerMain, ConcurrentDictionary<long, ServerMapRegion>> Loaded = AccessTools.FieldRefAccess<ServerMain, ConcurrentDictionary<long, ServerMapRegion>>("loadedMapRegions");

    /// <summary>Like the game makes them, but without those for ore. Only one thread at a time, but each only takes a few milliseconds.</summary>
    public Area At(int x, int z)
    {
        ServerMapRegion region;
        lock (OtherTerrain.Turns)
        {
            if (!Loaded(server).TryGetValue(server.WorldMap.MapRegionIndex2D(x, z), out region) || region.RockStrata == null)
            {
                region = ServerMapRegion.CreateNew();
                foreach (var make in mapMakers) make(region, x, z, null);
            }
        }
        return AreaOf(region);
    }

    static Area AreaOf(ServerMapRegion region)
    {
        LerpedWeightedIndex2DMap Smooth(IntDataMap2D map, int radius) => new(map.Data, map.Size, radius, map.TopLeftPadding, map.BottomRightPadding);
        return new Area
        {
            Region = region,
            Landforms = Smooth(region.LandformMap, TerraGenConfig.landFormSmoothingRadius),
            Provinces = region.GeologicProvinceMap.Data.Length == 0 ? null : Smooth(region.GeologicProvinceMap, TerraGenConfig.geoProvSmoothingRadius),
        };
    }

    /// <summary>
    /// A copy of the game's map maker, for one thread. The game's own remembers where it is working, so only one thread at a time can
    /// use it. This one leaves out all maps that don't matter for how high the ground is. Null when a mod has changed something here.
    /// </summary>
    MapRegionGeneratorDelegate OwnMaker(Window window)
    {
        var original = api.ModLoader.GetModSystem<GenMaps>();
        var kept = new object[] { original.climateGen, original.upheavelGen, original.oceanGen, original.landformsGen };
        if (!mapMakers.Any(step => step.Target == original) || mapMakers.Any(step => step.Target is not (GenMaps or GenRockStrataNew))) return null;
        var copies = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        var clone = AccessTools.Method(typeof(object), "MemberwiseClone");
        bool strange = new[] { Patches.Need(typeof(NoiseLandforms), "GetLandformIndexAt"), Patches.Need(typeof(NoiseLandforms), "GetParentLandformIndexAt"), Patches.Need(typeof(MapLayerLandforms), "GenLayer") }.Any(method => Harmony.GetPatchInfo(method) != null);
        object Copy(object from)
        {
            if (from is null) return null;
            if (copies.TryGetValue(from, out var known)) return known;
            var type = from.GetType();
            if (from is MapLayerBase[] or NoiseBase[])
            {
                var all = (Array)((Array)from).Clone();
                copies[from] = all;
                for (int i = 0; i < all.Length; i++) all.SetValue(Copy(all.GetValue(i)), i);
                return all;
            }
            // Everything else is only read
            if (from is not (MapLayerBase or NoiseBase or LCGRandom)) return from;
            if (type.Assembly != typeof(GenMaps).Assembly && type.Assembly != typeof(QuickLand).Assembly && type.Assembly != typeof(LCGRandom).Assembly && type.Assembly != typeof(GenDevastationLayer).Assembly)
            {
                strange = true;
                return from;
            }
            if (from is MapLayerLandforms forms) return copies[from] = new OwnLandforms(forms, Copy);
            var copy = clone.Invoke(from, null);
            copies[from] = copy;
            for (var part = type; part != null && part != typeof(object); part = part.BaseType)
            {
                foreach (var field in part.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType.IsValueType || field.GetValue(from) is not { } value) continue;
                    var other = Copy(value);
                    if (!ReferenceEquals(other, value)) field.SetValue(copy, other);
                }
            }
            return copy;
        }
        var maker = (GenMaps)clone.Invoke(original, null);
        lock (OtherTerrain.Turns)
        {
            maker.climateGen = (MapLayerBase)Copy(kept[0]);
            maker.upheavelGen = (MapLayerBase)Copy(kept[1]);
            maker.oceanGen = (MapLayerBase)Copy(kept[2]);
            maker.landformsGen = (MapLayerBase)Copy(kept[3]);
            maker.climateGen = new Part(maker.climateGen, window, regionSize / maker.noiseSizeClimate, 2);
            maker.upheavelGen = new Part(maker.upheavelGen, window, regionSize / maker.noiseSizeUpheavel, 2);
            maker.oceanGen = maker.oceanGen == null ? null : new Part(maker.oceanGen, window, regionSize / maker.noiseSizeOcean, 2);
            maker.landformsGen = new Part(maker.landformsGen, window, regionSize / maker.noiseSizeLandform, LandformMargin);
        }
        if (strange) return null;
        maker.geologicprovinceGen = maker.forestGen = maker.bushGen = maker.flowerGen = maker.beachGen = new Nothing();
        return AccessTools.MethodDelegate<MapRegionGeneratorDelegate>(Patches.Need(typeof(GenMaps), "OnMapRegionGen"), maker);
    }

    /// <summary>The part of the map that matters right now, in blocks. Everything when it is empty.</summary>
    sealed class Window
    {
        public int West, North, East, South;
        public bool Everything => East <= West;
    }

    static int LandformMargin => TerraGenConfig.landFormSmoothingRadius + 3;

    /// <summary>Only makes a map where it matters, with so many squares more on all sides. The rest stays 0.</summary>
    sealed class Part(MapLayerBase inner, Window window, int scale, int margin) : MapLayerBase(0)
    {
        public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
        {
            if (window.Everything) return inner.GenLayer(xCoord, zCoord, sizeX, sizeZ);
            var result = new int[sizeX * sizeZ];
            int west = Math.Max(xCoord, window.West / scale - margin), north = Math.Max(zCoord, window.North / scale - margin);
            int wide = Math.Min(xCoord + sizeX, window.East / scale + margin + 1) - west, tall = Math.Min(zCoord + sizeZ, window.South / scale + margin + 1) - north;
            if (wide <= 0 || tall <= 0) return result;
            // They all want squares
            wide = tall = Math.Min(Math.Max(wide, tall), Math.Min(xCoord + sizeX - west, zCoord + sizeZ - north));
            var part = inner.GenLayer(west, north, wide, tall);
            for (int z = 0; z < tall; z++) Array.Copy(part, z * wide, result, (north - zCoord + z) * sizeX + west - xCoord, wide);
            return result;
        }
    }

    /// <summary>
    /// The kinds of land, as in MapLayerLandforms and NoiseLandforms. The game writes the chances of a place into the kinds of land
    /// themselves, which everybody shares, so this has to keep them somewhere else.
    /// </summary>
    sealed class OwnLandforms : MapLayerBase
    {
        readonly NoiseLandforms noise;
        readonly NoiseClimate climate;
        readonly NormalizedSimplexNoise wobbleX, wobbleZ;
        readonly float wobble;
        readonly LandformVariant[] kinds = NoiseLandforms.landforms.Variants;
        readonly double[] chances = new double[NoiseLandforms.landforms.Variants.Length];

        public OwnLandforms(MapLayerLandforms from, System.Func<object, object> copy) : base(0)
        {
            noise = (NoiseLandforms)copy(Private<NoiseLandforms>(from, "noiseLandforms"));
            climate = (NoiseClimate)copy(Private<NoiseClimate>(from, "climateNoise"));
            wobbleX = Private<NormalizedSimplexNoise>(from, "noisegenX");
            wobbleZ = Private<NormalizedSimplexNoise>(from, "noisegenY");
            wobble = Private<float>(from, "wobbleIntensity");
        }

        public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
        {
            var result = new int[sizeX * sizeZ];
            for (int i = 0; i < result.Length; i++)
            {
                int x = xCoord + i % sizeX, z = zCoord + i / sizeX;
                int atX = x + (int)(wobble * wobbleX.Noise(x, z) * 1.2f), atZ = z + (int)(wobble * wobbleZ.Noise(x, z) * 1.2f);
                int here = climate.GetLerpedClimateAt(atX / TerraGenConfig.climateMapScale, atZ / TerraGenConfig.climateMapScale);
                result[i] = KindAt(atX, atZ, Climate.GetScaledAdjustedTemperature(here >> 16 & 255, 0), here >> 8 & 255);
            }
            return result;
        }

        static bool Fits(LandformVariant kind, int warm, int rain) =>
            !kind.UseClimateMap || rain - GameMath.Clamp(rain, kind.MinRain, kind.MaxRain) == 0 && (float)warm - GameMath.Clamp(warm, kind.MinTemp, kind.MaxTemp) == 0;

        int KindAt(int x, int z, int warm, int rain)
        {
            noise.InitPositionSeed((int)(x / noise.scale), (int)(z / noise.scale));
            double sum = 0;
            for (int i = 0; i < kinds.Length; i++) sum += chances[i] = Fits(kinds[i], warm, rain) ? kinds[i].Weight : 0;
            double left = sum * noise.NextInt(10000) / 10000.0;
            int found = 0;
            for (; found < kinds.Length - 1; found++)
            {
                left -= chances[found];
                if (left <= 0) break;
            }
            var kind = kinds[found];
            if (kind.Mutations is not { Length: > 0 } others) return kind.index;
            noise.InitPositionSeed(x / 2, z / 2);
            float chance = noise.NextInt(101) / 100f;
            foreach (var other in others)
            {
                if (!Fits(other, warm, rain)) continue;
                chance -= other.Chance;
                if (chance <= 0) return other.index;
            }
            return kind.index;
        }
    }

    sealed class Nothing : MapLayerBase
    {
        public Nothing() : base(0) { }
        public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ) => Array.Empty<int>();
    }

    // ---- One column of chunks ----

    /// <summary>What one thread needs to work on a column of chunks. Not for sharing.</summary>
    public sealed class Worker
    {
        readonly QuickLand land;
        readonly double[][] strong = new double[4][], limit = new double[4][];
        readonly double[] strongHere, limitHere, needed;
        readonly float[] weights, provinceWeights;
        readonly List<(float Weight, float[] Limits)> kinds = new();
        readonly LCGRandom random;
        readonly BlockPos pos = new(0);
        Area area;
        int cx, cz;
        (float NW, float NE, float SW, float SE) ocean, lift, beach;
        float stepLandform, atX, atZ;

        public Worker(QuickLand land)
        {
            this.land = land;
            for (int i = 0; i < 4; i++) (strong[i], limit[i]) = (new double[land.octaves], new double[land.octaves]);
            (strongHere, limitHere, needed) = (new double[land.octaves], new double[land.octaves], new double[land.height]);
            weights = new float[land.landforms.Length];
            provinceWeights = new float[land.provinces.Variants.Length];
            random = new LCGRandom(Versions.Seed(land.api));
        }

        MapRegionGeneratorDelegate maker;
        bool looked;

        readonly Window window = new();

        /// <summary>Only good for heights. Many workers can do this at once.</summary>
        public Area HeightsAt(int x, int z)
        {
            window.East = window.West;
            return OwnArea(x, z);
        }

        /// <summary>The same for a few places in a region, which is a lot less work. The blocks are counted from the corner of the map.</summary>
        public Area HeightsAt(int x, int z, int west, int north, int east, int south)
        {
            // Land is worked out for whole chunks
            (window.West, window.North, window.East, window.South) = (west / 32 * 32, north / 32 * 32, east / 32 * 32 + 32, south / 32 * 32 + 32);
            return OwnArea(x, z);
        }

        Area OwnArea(int x, int z)
        {
            if (!looked)
            {
                maker = land.OwnMaker(window);
                looked = true;
            }
            if (maker == null) return land.At(x, z);
            var region = ServerMapRegion.CreateNew();
            maker(region, x, z, null);
            if (window.Everything) return AreaOf(region);

            // Smoothing the whole map would take longer than everything else
            var map = region.LandformMap;
            int scale = land.regionSize / map.InnerSize, margin = LandformMargin, pad = map.TopLeftPadding;
            int left = Math.Max(0, (window.West - x * land.regionSize) / scale - margin + pad), top = Math.Max(0, (window.North - z * land.regionSize) / scale - margin + pad);
            // One padding has to do for both directions
            int first = Math.Min(left, top), end = Math.Min(map.Size, Math.Max((window.East - x * land.regionSize) / scale, (window.South - z * land.regionSize) / scale) + margin + pad + 1), size = end - first;
            var data = new int[size * size];
            for (int row = 0; row < size; row++) Array.Copy(map.Data, (first + row) * map.Size + first, data, row * size, size);
            return new Area { Region = region, Landforms = new LerpedWeightedIndex2DMap(data, size, TerraGenConfig.landFormSmoothingRadius, pad - first, map.BottomRightPadding) };
        }

        (float, float, float, float) Corners(IntDataMap2D map)
        {
            if (map?.Data == null || map.Data.Length == 0) return default;
            float size = (float)map.InnerSize / land.regionChunks;
            float x = cx % land.regionChunks * size, z = cz % land.regionChunks * size;
            return (map.GetUnpaddedInt((int)x, (int)z), map.GetUnpaddedInt((int)(x + size), (int)z), map.GetUnpaddedInt((int)x, (int)(z + size)), map.GetUnpaddedInt((int)(x + size), (int)(z + size)));
        }

        static float Between((float NW, float NE, float SW, float SE) corners, int lx, int lz) => GameMath.BiLerp(corners.NW, corners.NE, corners.SW, corners.SE, lx / 32f, lz / 32f);

        /// <summary>
        /// Looks at every so many blocks. The answers are for the middles of those squares, row by row.
        /// </summary>
        public void Look(Area area, int cx, int cz, int apart, Surface[] into)
        {
            bool joined = Begin(area, cx, cz);
            int side = 32 / apart, middle = apart / 2 & ~1;
            for (int i = 0; i < side * side; i++)
            {
                int lx = i % side * apart + middle, lz = i / side * apart + middle;
                into[i] = default;
                ref var here = ref into[i];
                if (joined) Joined(lx, lz, ref here);
                else (here.Top, here.Water) = Shape(lx, lz, 0, 0);
                // The kind of rock hardly changes over a few blocks
                int rockAt = i / side / Math.Max(1, 8 / apart) * Math.Max(1, 8 / apart) * side + i % side / Math.Max(1, 8 / apart) * Math.Max(1, 8 / apart);
                here.Rock = rockAt == i ? RockAt(lx, lz, here.Top) : into[rockAt].Rock;
                int ground = here.Top;
                Cover(lx, lz, ref here);
                if (Planet.Current is { IsMade: true } planet) Volcanic(planet, cx * 32 + lx, cz * 32 + lz, ground, ref here);
                if (land.ruined != null) Ruin(cx * 32 + lx, cz * 32 + lz, ground, ref here);
            }
        }

        /// <summary>The same places, but only how high the ground is, and the climate as the game's maps have it. Takes a lot less time.</summary>
        public void Heights(Area area, int cx, int cz, int apart, short[] tops, int[] climates)
        {
            bool joined = Begin(area, cx, cz);
            int side = 32 / apart, middle = apart / 2 & ~1;
            for (int i = 0; i < side * side; i++)
            {
                (tops[i], climates[i]) = Height(joined, i % side * apart + middle, i / side * apart + middle);
            }
        }

        /// <summary>The same for a single place.</summary>
        public (int Top, int Climate) HeightAt(Area area, int x, int z) => Height(Begin(area, x / 32, z / 32), x & 31, z & 31);

        /// <summary>
        /// Roughly what is at a place, for land so far away that a hill is a dot. On a planet that comes from its own shape, without the
        /// small hills of the game, so it doesn't need any of the game's maps. Those would take most of the time.
        /// </summary>
        public Surface Roughly(int x, int z, bool quickly, out int climate)
        {
            Surface here = default;
            int seaLevel = land.seaLevel, room = land.height - seaLevel;
            bool polar = false;
            if (Planet.Current is { } planet && quickly)
            {
                climate = LatitudeLayer.Current.At(x, z);
                double wet = land.sea != null && PolarSea.Reaches(x / 32, z / 32) ? land.sea.Narrow(x, z) : 0;
                double ground = planet.Ground(x, z, 9, 0, room, out bool salt);
                if (wet > 0) ground = GameMath.Lerp(ground, -PolarSea.Depth, wet);
                else
                {
                    var spot = planet.WaterAt(x, z, room);
                    ground = spot.Shape(ground);
                    if (spot.Wet && spot.Level > 0) here.WaterTop = seaLevel - 1 + spot.Level;
                }
                here.Top = (int)Math.Round(seaLevel - 1 + ground);
                here.Water = salt || wet > 0.4 ? land.blocks.saltWaterBlockId : land.blocks.waterBlockId;
            }
            else
            {
                var area = HeightsAt(x / land.regionSize, z / land.regionSize, x, z, x, z);
                bool joined = Begin(area, x / 32, z / 32);
                if (joined) Joined(x & 31, z & 31, ref here);
                else (here.Top, here.Water) = Shape(x & 31, z & 31, 0, 0);
                polar = here.Third == -1;
                here.Third = 0;
                climate = ClimateAt(x & 31, z & 31);
            }
            here.Rock = land.blocks.defaultRockId;
            int warm = climate >> 16 & 255, above = Math.Max(here.Top, Math.Max(here.WaterTop, seaLevel - 1));
            float temperature = Climate.GetScaledAdjustedTemperatureFloat(warm, above - seaLevel), rain = Climate.GetRainFall(climate >> 8 & 255, above) / 255f;
            if (here.Top < seaLevel) here.Top = Math.Max(here.Top + (int)Math.Min(Math.Max(0f, (0.5f - rain) * 40f), seaLevel - here.Top) - 1, here.Top);
            if (here.Top < seaLevel - 1 || here.WaterTop > here.Top)
            {
                if ((polar || temperature < TerraGenConfig.WaterFreezingTempOnGen) && here.Water != land.blocks.saltWaterBlockId) here.Water = land.blocks.lakeIceBlockId;
                return here;
            }
            here.Water = here.WaterTop = 0;
            random.InitPositionSeed(x, z);
            pos.Set(x, here.Top - 1, z);
            double chance = (GameMath.MurmurHash3(x, 1, z) / 2147483647.0 + 1) * land.layers.blockLayerTransitionSize;
            int top = here.Top;
            (here.First, here.Second, here.Third) = Layers(chance, rain, temperature, warm, top, here.Rock, 0, random);
            if (Planet.Current is { IsMade: true } made) Volcanic(made, x, z, top, ref here);
            return here;
        }

        (short Top, int Climate) Height(bool joined, int lx, int lz)
        {
            Surface here = default;
            if (joined) Joined(lx, lz, ref here);
            else here.Top = Shape(lx, lz, 0, 0).Top;
            int climate = ClimateAt(lx, lz), seaLevel = land.seaLevel;
            // Shallow water in dry places is filled up, as in Cover
            if (here.Top < seaLevel - 1)
            {
                float rain = Climate.GetRainFall(climate >> 8 & 255, seaLevel - 1) / 255f;
                here.Top = Math.Max(here.Top, here.Top + (int)Math.Min(Math.Max(0f, (0.5f - rain) * 40f), seaLevel - here.Top) - 1);
            }
            return ((short)here.Top, climate);
        }

        /// <summary>True when the land here is made of more than one piece.</summary>
        bool Begin(Area area, int cx, int cz)
        {
            (this.area, this.cx, this.cz) = (area, cx, cz);
            var region = area.Region;
            ocean = Corners(region.OceanMap);
            lift = Corners(region.UpheavelMap);
            beach = Corners(region.BeachMap);
            stepLandform = region.LandformMap.InnerSize / land.regionChunks;
            atX = cx % land.regionChunks * stepLandform;
            atZ = cz % land.regionChunks * stepLandform;
            for (int i = 0; i < 4; i++)
            {
                area.Landforms.WeightsAt(atX + i % 2 * stepLandform, atZ + i / 2 * stepLandform, weights);
                Array.Clear(strong[i]);
                Array.Clear(limit[i]);
                for (int form = 0; form < weights.Length; form++)
                {
                    if (weights[form] == 0) continue;
                    for (int octave = 0; octave < land.octaves; octave++)
                    {
                        strong[i][octave] += land.landforms[form].TerrainOctaves[octave] * weights[form];
                        limit[i][octave] += land.landforms[form].TerrainOctaveThresholds[octave] * weights[form];
                    }
                }
            }
            return Prepare();
        }

        int ClimateAt(float lx, float lz)
        {
            var map = area.Region.ClimateMap;
            float size = (float)map.InnerSize / land.regionChunks;
            return map.GetUnpaddedColorLerped(cx % land.regionChunks * size + size * lx / 32, cz % land.regionChunks * size + size * lz / 32);
        }

        // ---- The shape, as in GenTerra ----

        static (double X, double Z) Calm(double x, double z, double from, double most)
        {
            double length = x * x + z * z, start = from * from;
            if (length <= start) return (0, 0);
            double all = most * most, part = (length - start) / length * (all / (all - start));
            part = part * part * ((most - from) / most);
            return (x * part, z * part);
        }

        /// <summary>The highest ground, and which water would be on it. The noise can be that of another place, like the game's own land making has it.</summary>
        (int Top, int Water) Shape(int lx, int lz, int movedX, int movedZ) => ShapeOf(lx, lz, cx * 32 + lx + movedX, cz * 32 + lz + movedZ);

        (int Top, int Water) ShapeOf(int lx, int lz, int x, int z)
        {
            area.Landforms.WeightsAt(atX + lx * stepLandform / 32, atZ + lz * stepLandform / 32, weights);
            kinds.Clear();
            for (int i = 0; i < weights.Length; i++) if (weights[i] != 0) kinds.Add((weights[i], land.landforms[i].TerrainYThresholds));
            for (int i = 0; i < strongHere.Length; i++)
            {
                strongHere[i] = GameMath.BiLerp(strong[0][i], strong[1][i], strong[2][i], strong[3][i], lx / 32f, lz / 32f);
                limitHere[i] = GameMath.BiLerp(limit[0][i], limit[1][i], limit[2][i], limit[3][i], lx / 32f, lz / 32f);
            }
            SimplexNoise.NoiseFairWarpVector(land.warpX, land.warpZ, x / 400.0, z / 400.0, out double warpX, out double warpZ);
            var bent = Calm(warpX * 4, warpZ * 4, 40, SeventyFive);
            var lifted = Calm(warpX * 10, warpZ * 10, 10, Hundred);
            float wet = Between(ocean, lx, lz) * land.oceanDepth;
            float up = (float)land.upheaval.Noise((x + lifted.X) / 400.0, (z + lifted.Z) / 400.0) * 0.9f;
            float down = wet + Between(lift, lx, lz) * Math.Min(0f, 0.5f - up);
            int water = wet > 1 ? land.blocks.saltWaterBlockId : land.blocks.waterBlockId;

            var noise = land.terrain.ForColumn(land.slow, strongHere, limitHere, x + bent.X, z + bent.Z);
            double surely = noise.BoundMin, never = noise.BoundMax;
            int last = land.height - 2, taper = (int)(land.height * 0.9f), floor = (int)Math.Floor(down), end = last + 1;
            float slide = down - floor;
            for (int y = 1; y <= last; y++)
            {
                int from = GameMath.Clamp(y + floor, 0, last);
                double limitAt = 0;
                foreach (var (weight, limits) in kinds) limitAt += weight * GameMath.Lerp(limits[from], limits[from + 1], slide);
                if (y > taper && down < -2) limitAt += (double)(y - taper) * GameMath.Clamp(-down, y - land.height, y) / (40.0 * 255);
                needed[y] = limitAt;
                if (limitAt > surely && limitAt >= never)
                {
                    end = y;
                    break;
                }
            }
            for (int y = end - 1; y > 0; y--)
            {
                if (needed[y] <= surely || noise.NoiseSign(y, -NormalizedSimplexNoise.NoiseValueCurveInverse(needed[y])) > 0) return (y, water);
            }
            return (1, water);
        }

        // ---- Joined up around the globe, as in RoundTerrain ----

        bool nearPole, nearEast, nearSea, otherNearEast, lid;
        Step over;

        static double Smooth(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);
        static double TowardsEast(double x) => Smooth((x - (Globe.East - Blend)) / Blend);

        bool Prepare()
        {
            int baseX = cx * 32, baseZ = cz * 32;
            bool nearNorth = Globe.HasPoles && baseZ < Globe.North + Blend, nearSouth = Globe.HasPoles && baseZ + 32 > Globe.South - Blend;
            lid = Globe.LidAt(baseZ) != 0;
            nearPole = nearNorth || nearSouth;
            nearEast = !lid && baseX + 32 > Globe.East - Blend;
            nearSea = land.sea != null && PolarSea.Reaches(cx, cz);
            over = nearPole ? Globe.HomeStep(baseX + 16, nearNorth ? Globe.North - 1 : Globe.South) : Step.None;
            otherNearEast = nearPole && over.X - baseX > Globe.East - Blend;
            return nearPole || nearEast || nearSea || lid || Planet.Current != null;
        }

        void Joined(int lx, int lz, ref Surface here)
        {
            int bx = cx * 32 + lx, bz = cz * 32 + lz;
            double x = bx + 0.5, z = bz + 0.5;
            var planet = Planet.Current;
            double wet = !nearSea ? 0 : planet != null ? land.sea.Narrow(x, z) : land.sea.At(x, z);
            double pole = nearPole ? 0.5 * (1 - Smooth(Globe.DistanceToPole(z) / Blend)) : 0;
            double east = nearEast ? TowardsEast(x) : 0, otherEast = otherNearEast ? TowardsEast(over.X - x) : 0;
            double sum = 0, most = -1;
            int water = 0;
            Span<(int X, int Z, double Weight)> parts = stackalloc (int, int, double)[]
            {
                (bx, bz, (1 - pole) * (1 - east)),
                (bx - Globe.Period, bz, (1 - pole) * east),
                (over.BlockX(bx, 0), over.BlockZ(0, bz), pole * (1 - otherEast)),
                (over.BlockX(bx, 0) - Globe.Period, over.BlockZ(0, bz), pole * otherEast),
            };
            foreach (var part in parts)
            {
                // Far from the poles in the sea it doesn't matter what would be there
                if (part.Weight <= 0) continue;
                if (TallWorld.MakesLand) break;
                var shape = ShapeOf(lx, lz, part.X, part.Z);
                sum += shape.Top * part.Weight;
                if (part.Weight > most) (most, water) = (part.Weight, shape.Water);
            }
            if (planet != null)
            {
                double calm = GameMath.Clamp((Globe.DistanceToLids(x, z) - 32) / 128, 0, 1);
                double ground = planet.Ground(x, z, sum - land.seaLevel, calm, land.height - land.seaLevel, out bool salt);
                if (wet > 0) ground = GameMath.Lerp(ground, -PolarSea.Depth, wet);
                else
                {
                    var spot = planet.WaterAt(x, z, land.height - land.seaLevel);
                    ground = spot.Shape(ground);
                    if (ground > 3 && planet.Caves is { } caves) ground = caves.Shape(Globe.Around(x, z), Globe.Latitude(x, z), ground);
                    if (spot.Wet && spot.Level > 0) here.WaterTop = land.seaLevel - 1 + spot.Level;
                }
                bool cold = Climate.GetScaledAdjustedTemperatureFloat(ClimateAt(lx, lz) >> 16 & 255, 0) < TerraGenConfig.WaterFreezingTempOnGen;
                here.Top = (int)Math.Round(land.seaLevel - 1 + ground);
                here.Water = (salt || wet > 0.4) && !cold ? land.blocks.saltWaterBlockId : land.blocks.waterBlockId;
                return;
            }
            if (lid) sum = Math.Max(sum, land.seaLevel + 3);
            sum += (land.seaLevel - PolarSea.Depth - sum) * wet;
            here.Top = (int)Math.Round(sum);
            here.Water = wet > 0.4 ? land.blocks.waterBlockId : water;
            if (wet > 0.4) here.Third = -1;
        }

        // ---- What it is made of ----

        /// <summary>The rock at the top, as in GenRockStrataNew.</summary>
        int RockAt(int lx, int lz, int top)
        {
            float scale = 1f / TerraGenConfig.geoProvMapScale;
            area.Provinces.WeightsAt((cx % land.regionChunks * 32 + lx) * scale, (cz % land.regionChunks * 32 + lz) * scale, provinceWeights);
            Span<float> thickest = stackalloc float[4];
            Span<int> thick = stackalloc int[4];
            thickest.Clear();
            thick.Clear();
            for (int i = 0; i < provinceWeights.Length; i++)
            {
                if (provinceWeights[i] == 0) continue;
                for (int group = 0; group < 4; group++) thickest[group] += land.provinces.Variants[i].RockStrataIndexed[group].ScaledMaxThickness * provinceWeights[i];
            }
            float dx = (float)land.rockX.Noise(cx * 32 + lx, cz * 32 + lz), dz = (float)land.rockZ.Noise(cx * 32 + lx, cz * 32 + lz), thicker = GameMath.Clamp((dx + dz) / 30f, 0.9f, 1.1f);
            int low = 1;
            var maps = area.Region.RockStrata;
            for (int i = 0; i < land.strata.Variants.Length && i < maps.Length; i++)
            {
                var rock = land.strata.Variants[i];
                float size = (float)maps[i].InnerSize / land.regionChunks;
                int group = (int)rock.RockGroup;
                float x = Math.Max(cx % land.regionChunks * size + size * (lx + dx) / 32, -1.499f), z = Math.Max(cz % land.regionChunks * size + size * (lz + dz) / 32, -1.499f);
                float layer = Math.Min(thickest[group] * thicker - thick[group], maps[i].GetIntLerpedCorrectly(x, z));
                if (rock.RockGroup == EnumRockGroup.Sedimentary) layer -= Math.Max(0, top - land.seaLevel) * 0.5f;
                if (layer < 2) continue;
                // From the top down: that is the one
                if (rock.GenDir != EnumStratumGenDir.BottomUp) return rock.BlockId;
                int blocks = (int)Math.Ceiling(layer);
                thick[group] += blocks;
                low += blocks;
                if (low > top) return rock.BlockId;
            }
            return land.blocks.defaultRockId;
        }

        /// <summary>Bare rock and lava, as in <see cref="VolcanoRock"/>.</summary>
        void Volcanic(Planet planet, int x, int z, int ground, ref Surface here)
        {
            var rock = planet.RockAt(x + 0.5, z + 0.5, ground - land.seaLevel + 1, land.height - land.seaLevel, out double lava);
            if (rock == PlanetShapes.Rock.Usual) return;
            if (rock is PlanetShapes.Rock.Bare or PlanetShapes.Rock.Scree)
            {
                int gravel = rock == PlanetShapes.Rock.Scree ? VolcanoRock.GravelOf(land.api, here.Rock) : 0;
                here.First = gravel != 0 ? gravel : here.Rock;
                here.Second = here.Third = here.Rock;
                return;
            }
            var blocks = VolcanoRock.BlocksOf(land.api);
            if (rock == PlanetShapes.Rock.Lava) here.Top = land.seaLevel - 1 + (int)Math.Round(lava);
            here.First = rock switch { PlanetShapes.Rock.Lava => blocks.Lava, PlanetShapes.Rock.Gravel => blocks.Gravel, PlanetShapes.Rock.Ice => blocks.Ice, PlanetShapes.Rock.Snow => blocks.Snow, _ => blocks.Basalt };
            here.Second = here.Third = rock is PlanetShapes.Rock.Ice or PlanetShapes.Rock.Snow ? planet.IceAt(x + 0.5, z + 0.5) > 0 ? blocks.Ice : here.Rock : blocks.Basalt;
        }

        /// <summary>The wasteland of the story, as in GenDevastationLayer.</summary>
        void Ruin(int x, int z, int ground, ref Surface here)
        {
            var middle = land.ruined.CenterPos;
            double radius = land.ruined.GenerationRadius, dx = x - middle.X, dz = z - middle.Z, far = (dx * dx + dz * dz) / (radius * radius);
            if (far > 2) return;
            double edge = land.ruinEdge.Noise(x, z), end = far + edge / 30;
            if (end > 1) return;
            var kinds = GenDevastationLayer.DevastationBlockIds;
            double kind = GameMath.Clamp(land.ruinKind.Noise(x, z) * kinds.Length * 2 - kinds.Length, 0, kinds.Length - 1.01f);
            double flat = GameMath.Clamp((far + edge / 1000 - 0.3) / 0.1, 0, 1);
            double high = Math.Max(GameMath.Clamp((1 - flat) * 10, 0, 10), GameMath.Clamp((0.6 - end) * 20, 0, 10) * GameMath.Clamp(flat + 0.2, 0, 0.8));
            int crackX = (int)dx + land.cracksWide / 2, crackZ = (int)dz + land.cracksLong / 2;
            int crack = crackX >= 0 && crackZ >= 0 && crackX < land.cracksWide && crackZ < land.cracksLong ? land.cracks[crackZ * land.cracksWide + crackX] : 0;
            here.Top = Math.Max(1, ground + (int)Math.Round(high - crack / 30f));
            here.First = here.Second = here.Third = kinds[(int)Math.Round(kind)];
            if (here.Top >= Math.Max(land.seaLevel - 1, here.WaterTop)) here.Water = 0;
        }

        /// <summary>Soil, sand, beaches and water, as in GenBlockLayers.</summary>
        void Cover(int lx, int lz, ref Surface here)
        {
            bool polarSea = here.Third == -1;
            here.Third = 0;
            int x = cx * 32 + lx, z = cz * 32 + lz, seaLevel = land.seaLevel;
            double dx = land.soilX.Noise(x, z), dz = land.soilZ.Noise(x, z);
            int off = (int)(dx / 5), above = Math.Max(here.Top, Math.Max(here.WaterTop, seaLevel - 1));
            int climate = ClimateAt(lx + (float)dx, lz + (float)dz), warm = climate >> 16 & 255;
            float temperature = Climate.GetScaledAdjustedTemperatureFloat(warm, above - seaLevel + off), rain = Climate.GetRainFall(climate >> 8 & 255, above + off) / 255f;
            // Shallow water in dry places is filled up
            if (here.Top < seaLevel)
            {
                int more = (int)Math.Min(Math.Max(0f, (0.5f - rain) * 40f), seaLevel - here.Top);
                here.Top = Math.Max(here.Top + more - 1, here.Top);
            }
            var random = this.random;
            random.InitPositionSeed(x, z);
            int biome = 0;
            if (area.Region.BiomeMap is { Data.Length: > 0 } biomes)
            {
                float size = (float)biomes.InnerSize / land.regionChunks;
                biome = biomes.GetUnpaddedInt((int)((cx % land.regionChunks + lx / 32f) * size), (int)((cz % land.regionChunks + lz / 32f) * size));
            }
            if (here.Top < seaLevel - 1 || here.WaterTop > here.Top)
            {
                bool salt = here.Water == land.blocks.saltWaterBlockId;
                pos.Set(x, here.Top - 1, z);
                here.First = (salt ? land.layers.OceanBedLayer : land.layers.LakeBedLayer).GetSuitable(temperature, rain, (float)pos.Y / land.height, random, here.Rock);
                if (here.First == 0) here.First = here.Rock;
                here.Second = here.Third = here.Rock;
                bool ice = polarSea || Climate.GetScaledAdjustedTemperatureFloat(ClimateAt(lx, lz) >> 16 & 255, Math.Max(0, here.WaterTop - seaLevel)) + (float)land.warpX.Noise(x, z) / 20f < TerraGenConfig.WaterFreezingTempOnGen;
                if (ice && !salt) here.Water = land.blocks.lakeIceBlockId;
                return;
            }
            here.Water = 0;
            double chance = (GameMath.MurmurHash3(x, 1, z) / 2147483647.0 + 1) * land.layers.blockLayerTransitionSize;
            int y = here.Top + (int)(land.soilX.Noise(-x, -z) / 4);
            pos.Set(x, here.Top - 1, z);
            (here.First, here.Second, here.Third) = Layers(chance, rain, temperature, warm, y, here.Rock, biome, random);
            if (here.Top == seaLevel - 1 && Between(beach, lx, lz) / 255f > 0.5f)
            {
                int sand = land.layers.BeachLayer.BlockId;
                if (land.layers.BeachLayer.BlockIdMapping == null || land.layers.BeachLayer.BlockIdMapping.TryGetValue(here.Rock, out sand)) here.First = sand;
            }
        }

        (int, int, int) Layers(double chance, float rain, float temperature, int warm, int y, int rock, int biome, LCGRandom random)
        {
            int seaLevel = land.seaLevel, height = land.height, found = 0;
            Span<int> ids = stackalloc int[3];
            ids.Fill(rock);
            float Fertile(int at) => Climate.GetFertilityFromUnscaledTemp((int)(rain * 255f), warm, (at - (float)seaLevel) / (height - (float)seaLevel)) / 255f;
            float fertile = Fertile(y), thick = TerraGenConfig.SoilThickness(rain, temperature, y - seaLevel, 1f);
            int most = (int)thick;
            if (thick - most > random.NextFloat()) most++;
            if (temperature < -16) most += 10;
            foreach (var layer in land.layers.Blocklayers)
            {
                float farY = layer.CalcYDistance(y, height), far = layer.CalcTrfDistance(temperature, rain, fertile);
                if (layer.Biome != -1)
                {
                    if (layer.Biome != biome) continue;
                    far = 0;
                }
                if (far + farY <= chance)
                {
                    int id = layer.GetBlockId(chance, temperature, rain, fertile, rock, pos, height, biome);
                    if (id != 0)
                    {
                        ids[found++] = id;
                        for (int j = 1; found < 3 && j < layer.Thickness * (1f - far * farY); j++)
                        {
                            ids[found++] = id;
                            y -= 2;
                        }
                        y--;
                        temperature = Climate.GetScaledAdjustedTemperatureFloat(warm, y - seaLevel);
                        fertile = Fertile(y);
                    }
                }
                if (found >= most || found >= 3) break;
            }
            return (ids[0], ids[1], ids[2]);
        }
    }
}
