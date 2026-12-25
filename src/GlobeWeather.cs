using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// Makes the weather go around the globe. Places still have their own weather, but both sides of the
/// seam have the same rain, clouds, wind, fog and lightning.
/// </summary>
public static class GlobeWeather
{
    /// <summary>Over how many blocks before the seam the rain turns into the rain from the other side.</summary>
    const int LongestRainBlend = 2048;

    static readonly AccessTools.FieldRef<WeatherSystemBase, object> SimsLock = AccessTools.FieldRefAccess<WeatherSystemBase, object>("weatherSimByMapRegionLock");
    static readonly AccessTools.FieldRef<WeatherDataReaderBase, WeatherSystemBase> ReaderSystem = AccessTools.FieldRefAccess<WeatherDataReaderBase, WeatherSystemBase>("ws");
    /// <summary>Gone since 1.23, which takes it from the weather around instead.</summary>
    static readonly AccessTools.FieldRef<WeatherDataReaderBase, IMapRegion> ReaderRegion = AccessTools.Field(typeof(WeatherDataReaderBase), "hereMapRegion") == null ? null : AccessTools.FieldRefAccess<WeatherDataReaderBase, IMapRegion>("hereMapRegion");
    static readonly AccessTools.FieldRef<WeatherDataReaderBase, WeatherPattern> ReaderOverlay = AccessTools.FieldRefAccess<WeatherDataReaderBase, WeatherPattern>("rainOverlayData");
    static readonly AccessTools.FieldRef<SystemRenderParticles, IParticlePool[]> MainPools = AccessTools.FieldRefAccess<SystemRenderParticles, IParticlePool[]>("mainthreadpools");
    static readonly AccessTools.FieldRef<SystemRenderParticles, IParticlePool[]> ThreadPools = AccessTools.FieldRefAccess<SystemRenderParticles, IParticlePool[]>("offthreadpools");
    static readonly AccessTools.FieldRef<ParticlePoolQuads, Vec3d[]> PoolCameras = AccessTools.FieldRefAccess<ParticlePoolQuads, Vec3d[]>("cameraPos");
    static readonly Func<WeatherSystemBase, double, double, double, float, float> RainNoise = AccessTools.MethodDelegate<Func<WeatherSystemBase, double, double, double, float, float>>(
        Patches.Need(typeof(WeatherSystemBase), "getPrecipNoise"));

    static HarmonyMethod Mine(string name) => new(typeof(GlobeWeather).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));

    static MethodInfo Need(Type type, string name, params Type[] args) => Patches.Need(type, name, args);

    /// <summary>What a server needs. In single player the client uses these too.</summary>
    public static void Apply(Harmony harmony)
    {
        // Both sides: the same rain and the same weather regions around the globe
        harmony.Patch(Need(typeof(WeatherSystemBase), "getPrecipNoise"), prefix: Mine(nameof(RainAround)));
        harmony.Patch(Need(typeof(WeatherSystemBase), "getOrCreateWeatherSimForRegion", typeof(long), typeof(IMapRegion)),
            prefix: Mine(nameof(UseTwinSim)), postfix: Mine(nameof(AgreeOnSim)));
        harmony.Patch(Need(typeof(WeatherSimulationRegion), "TickEvery25ms"), prefix: Mine(nameof(TickOnce)));
        harmony.Patch(Need(typeof(WeatherSystemServer), "OnServerGameTick"), prefix: Mine(nameof(TickStart)), finalizer: Mine(nameof(TickEnd)));

        // Both sides: reading the weather at a place
        harmony.Patch(Need(typeof(WeatherDataReaderBase), "LoadAdjacentSims"), prefix: Mine(nameof(SimsAround)));
        harmony.Patch(Need(typeof(WeatherDataReaderBase), "LoadLerp", typeof(Vec3d), typeof(bool), typeof(float), typeof(float), typeof(float)), prefix: Mine(nameof(LerpAround)),
            transpiler: ReaderRegion == null ? Mine(nameof(ClimateFromHere)) : null);
        harmony.Patch(Need(typeof(WeatherDataReaderBase), "pgetBlendedCloudThicknessAt"), prefix: Mine(nameof(CloudsAround)));

        // Server
        harmony.Patch(Need(typeof(WeatherSystemServer), "SendWeatherStateUpdate"), postfix: Mine(nameof(TellFarSide)));
        harmony.Patch(Need(typeof(WeatherSystemServer), "SpawnLightningFlash"), prefix: Mine(nameof(StrikeRealLand)));
        harmony.Patch(Need(typeof(WeatherSimulationSnowAccum), "GetSnowUpdate"), prefix: Mine(nameof(SnowOnRealLandOnly)));
    }

    public static void ApplyClient(Harmony harmony)
    {
        harmony.Patch(Need(typeof(WeatherSystemClient), "OnClientGameTick"), prefix: Mine(nameof(TickStart)), finalizer: Mine(nameof(TickEnd)));
        harmony.Patch(Need(typeof(WeatherSystemClient), "ProcessWeatherUpdate"), prefix: Mine(nameof(UpdateLoadedSide)));
        harmony.Patch(Need(typeof(WeatherSimulationLightning), "genLightningFlash"), prefix: Mine(nameof(StrikeNearestCopy)));
        foreach (var clouds in new[] { typeof(CloudRenderer), AccessTools.TypeByName("FluffyClouds.CloudRendererMap") })
        {
            harmony.Patch(Need(clouds, "CloudTick"), transpiler: Mine(nameof(CloudTranspiler)));
            harmony.Patch(Need(clouds, "OnRenderFrame"), transpiler: Mine(nameof(CloudTranspiler)));
        }
        CloudLayer.ApplyClient(harmony);
        harmony.Patch(Need(typeof(SystemRenderParticles), "OnSeperateThreadGameTick"), prefix: Mine(nameof(ParticlesStart)), finalizer: Mine(nameof(ParticlesEnd)));
    }

    // ---- Rain ----

    [ThreadStatic] static bool plainNoise;

    static bool RainAround(WeatherSystemBase __instance, double posX, double posZ, double totalDays, float wgenRain, ref float __result)
    {
        if (!Globe.Enabled || plainNoise) return true;
        plainNoise = true;
        try
        {
            __result = Blended(posX, posZ, LongestRainBlend, (x, z) => RainNoise(__instance, x, z, totalDays, wgenRain));
        }
        finally
        {
            plainNoise = false;
        }
        return false;
    }

    /// <summary>Makes any smooth value go around the globe: near the seam and the poles it turns into the value from the other side.</summary>
    internal static float Blended(double posX, double posZ, int longest, System.Func<double, double, float> noise)
    {
        int period = Globe.Period, blend = Math.Min(period / 2, longest);
        float AroundSeam(double x, double z)
        {
            float here = noise(x, z);
            double t = (x - (Globe.East - blend)) / blend;
            return t <= 0 ? here : GameMath.Lerp(here, noise(x - period, z), (float)GameMath.SmoothStep(t));
        }

        var (homeX, homeZ) = Home(posX, posZ);
        if (Globe.Islands)
        {
            // Around the lids it is the same everywhere, so it also joins up in the corners. Every pole has its own value.
            double reach = Math.Min(Globe.Lid / 2, longest), sea = GameMath.Clamp(1 - Globe.DistanceToLids(homeX, homeZ) / reach, 0, 1);
            bool north = homeZ < Globe.Length ? homeZ < (Globe.North + Globe.South) / 2 : Globe.LidAt(homeZ) > 0;
            float place = sea >= 1 ? 0 : Globe.LidAt(homeZ) == 0 ? AroundSeam(homeX, homeZ) : noise(homeX, homeZ);
            return sea <= 0 ? place : GameMath.Lerp(place, noise(Globe.LidWest + Globe.Lid / 2, Globe.LidNorth(north) + Globe.Lid / 2), (float)GameMath.SmoothStep(sea));
        }
        float result = AroundSeam(homeX, homeZ);
        // Towards a pole, it becomes the average of both sides of the pole
        double pole = 0.5 * (1 - Globe.DistanceToPole(homeZ) / Math.Min((Globe.South - Globe.North) / 2, longest));
        if (!Globe.HasPoles || pole <= 0) return result;
        int edge = homeZ < (Globe.North + Globe.South) / 2 ? Globe.North : Globe.South;
        // Just past the pole, seen from there as if it were on this side of it
        double otherX = Globe.HomeStep(homeX, edge == Globe.North ? edge - 1 : edge).ToX(homeX, homeZ);
        float otherSide = AroundSeam(otherX, 2 * edge - homeZ);
        return GameMath.Lerp(result, otherSide, (float)(GameMath.SmoothStep(2 * pole) / 2));
    }

    /// <summary>
    /// The real place for any place, also far off the map, where clouds can be. Works for a globe of any size.
    /// </summary>
    internal static (double X, double Z) Home(double x, double z)
    {
        if (Globe.LidAt(z) != 0 || (Globe.HasPoles || Globe.Islands) && (z < Globe.North || z >= Globe.South))
        {
            (x, z) = Globe.HomeStep(x, z).To(x, z);
            if (Globe.LidAt(z) != 0) return (x, z);
        }
        return (Globe.West + GameMath.Mod(x - Globe.West, Globe.Period), z);
    }

    // ---- Weather regions ----

    /// <summary>How many weather regions fit around the globe. If they don't fit exactly, all share one.</summary>
    static int RegionsAround(int regionSize) => Globe.Period % regionSize == 0 ? Globe.Period / regionSize : 1;

    /// <summary>
    /// With polar islands, each lid has the same kind of weather everywhere, together with the regions of the band next to it.
    /// Its rain still differs from place to place. 1 for the north, -1 for the south, 0 for the rest.
    /// </summary>
    static int CapOf(int regionZ, int regionSize)
    {
        if (!Globe.Islands) return 0;
        int lid = Globe.LidAt(regionZ * regionSize + regionSize / 2);
        return lid != 0 ? lid : regionZ * regionSize <= Globe.North ? 1 : (regionZ + 1) * regionSize >= Globe.South ? -1 : 0;
    }

    /// <summary>All regions on the map that show the same part of the globe.</summary>
    static IEnumerable<(int X, int Z)> TwinRegions(int regionX, int regionZ, int regionSize)
    {
        int around = RegionsAround(regionSize);
        IEnumerable<(int, int)> Row(int first, int z)
        {
            for (int x = GameMath.Mod(first, around); x * regionSize < Globe.Width; x += around) yield return (x, z);
        }
        foreach (var region in Row(regionX, regionZ)) yield return region;
        if (!Globe.HasPoles) yield break;
        foreach (int pole in new[] { Globe.North, Globe.South })
        {
            int z = 2 * pole / regionSize - 1 - regionZ;
            // With the pole in the middle of a region this is the same row, but a different part of it
            if (z < 0 || z * regionSize >= Globe.Length) continue;
            int middle = regionX * regionSize + regionSize / 2;
            int over = (int)Globe.HomeStep(middle, pole == Globe.North ? pole - 1 : pole).ToX(middle, 0);
            foreach (var region in Row(over / regionSize, z)) yield return region;
        }
    }

    static bool UseTwinSim(WeatherSystemBase __instance, long index2d, IMapRegion mapregion, ref WeatherSimulationRegion __result)
    {
        if (!Globe.Enabled) return true;
        var sims = __instance.weatherSimByMapRegion;
        lock (SimsLock(__instance))
        {
            if (sims.TryGetValue(index2d, out __result)) return false;
            __result = FindSim(__instance, index2d);
            if (__result == null) return true;
            sims[index2d] = __result;
        }
        if (__instance is WeatherSystemServer) mapregion.SetModdata("weatherState", __result.ToBytes());
        return false;
    }

    /// <summary>Two threads can make a sim for the same part of the globe at the same moment. Keep one of them.</summary>
    static void AgreeOnSim(WeatherSystemBase __instance, long index2d, ref WeatherSimulationRegion __result, bool __runOriginal)
    {
        if (!Globe.Enabled || !__runOriginal) return;
        var sims = __instance.weatherSimByMapRegion;
        lock (SimsLock(__instance))
        {
            __result = FindSim(__instance, index2d) ?? __result;
            var position = __instance.MapRegionPosFromIndex2D(index2d);
            int size = __instance.api.World.BlockAccessor.RegionSize;
            if (CapOf(position.Z, size) is var cap and not 0)
            {
                foreach (long key in new List<long>(sims.Keys))
                {
                    if (CapOf(__instance.MapRegionPosFromIndex2D(key).Z, size) == cap) sims[key] = __result;
                }
                return;
            }
            foreach (var (x, z) in TwinRegions(position.X, position.Z, size))
            {
                long twin = __instance.MapRegionIndex2D(x, z);
                if (sims.ContainsKey(twin)) sims[twin] = __result;
            }
        }
    }

    static WeatherSimulationRegion FindSim(WeatherSystemBase system, long index2d)
    {
        var position = system.MapRegionPosFromIndex2D(index2d);
        int size = system.api.World.BlockAccessor.RegionSize;
        if (CapOf(position.Z, size) is var cap and not 0)
        {
            foreach (var (key, sim) in system.weatherSimByMapRegion)
            {
                if (CapOf(system.MapRegionPosFromIndex2D(key).Z, size) == cap) return sim;
            }
            return null;
        }
        foreach (var (x, z) in TwinRegions(position.X, position.Z, system.api.World.BlockAccessor.RegionSize))
        {
            if (system.weatherSimByMapRegion.TryGetValue(system.MapRegionIndex2D(x, z), out var sim)) return sim;
        }
        return null;
    }

    // The game goes through all regions, and would run a shared one once for every place it is used
    [ThreadStatic] static HashSet<WeatherSimulationRegion> ticked;
    [ThreadStatic] static bool ticking;

    static void TickStart()
    {
        if (!Globe.Enabled) return;
        (ticked ??= new()).Clear();
        ticking = true;
    }

    static void TickEnd() => ticking = false;

    static bool TickOnce(WeatherSimulationRegion __instance) => !ticking || ticked.Add(__instance);

    // ---- The weather at a place ----

    /// <summary>The same place on the globe, on the side of the map that is loaded.</summary>
    static Vec3d Loaded(IBlockAccessor blocks, Vec3d pos)
    {
        int size = blocks.RegionSize;
        var (x, z) = Home(pos.X, pos.Z);
        if (blocks.GetMapRegion((int)x / size, (int)z / size) == null)
        {
            // Turned copies are left out, there the clouds would be on the wrong side
            foreach (var step in Globe.Copies((int)x, (int)z))
            {
                if (!step.Turn && blocks.GetMapRegion((int)step.ToX(x, z) / size, (int)step.ToZ(x, z) / size) != null) return new Vec3d(step.ToX(x, z), pos.Y, step.ToZ(x, z));
            }
        }
        return new Vec3d(x, pos.Y, z);
    }

    static bool SimsAround(WeatherDataReaderBase __instance, Vec3d pos)
    {
        if (!Globe.Enabled) return true;
        var system = ReaderSystem(__instance);
        var blocks = system.api.World.BlockAccessor;
        int size = blocks.RegionSize;
        bool clouds = CloudLayer.IsForClouds(__instance);
        SetSims(__instance, system, clouds ? Under(__instance, blocks, pos) : Loaded(blocks, pos), clouds);
        return false;
    }

    /// <summary>For clouds: the real place under a place on the cloud map.</summary>
    static Vec3d Under(WeatherDataReaderBase reader, IBlockAccessor blocks, Vec3d pos)
    {
        pos = CloudLayer.MiddleOf(reader, pos);
        if (!Globe.Islands) return Loaded(blocks, new Vec3d(CloudLayer.OnMapX(pos.X), pos.Y, CloudLayer.OnMapZ(pos.Z)));
        var (x, z) = CloudLayer.RealPlace(pos.X, pos.Z);
        return Loaded(blocks, new Vec3d(x, pos.Y, z));
    }

    static void SetSims(WeatherDataReaderBase __instance, WeatherSystemBase system, Vec3d place, bool clouds)
    {
        var blocks = system.api.World.BlockAccessor;
        int size = blocks.RegionSize;
        int west = (int)Math.Round(place.X / size) - 1;
        int north = (int)Math.Round(place.Z / size) - 1;
        for (int i = 0; i <= 1; i++)
        {
            for (int j = 0; j <= 1; j++)
            {
                __instance.AdjacentSims[i * 2 + j] = LoadedSim(system, west + i, north + j, size) ?? system.dummySim;
            }
        }
        var here = blocks.GetMapRegion((int)place.X / size, (int)place.Z / size);
        if (here != null && ReaderRegion != null) ReaderRegion(__instance) = here;
        if (clouds) CloudLayer.SetFor(__instance, west, north);
    }

    static WeatherSimulationRegion LoadedSim(WeatherSystemBase system, int regionX, int regionZ, int regionSize)
    {
        if (CapOf(regionZ, regionSize) != 0)
        {
            var region = system.api.World.BlockAccessor.GetMapRegion(regionX, regionZ);
            if (region != null) return system.getOrCreateWeatherSimForRegion(system.MapRegionIndex2D(regionX, regionZ), region);
            lock (SimsLock(system)) return FindSim(system, system.MapRegionIndex2D(regionX, regionZ));
        }
        foreach (var (x, z) in TwinRegions(regionX, regionZ, regionSize))
        {
            var region = system.api.World.BlockAccessor.GetMapRegion(x, z);
            if (region != null) return system.getOrCreateWeatherSimForRegion(system.MapRegionIndex2D(x, z), region);
        }
        return null;
    }

    static void LerpAround(WeatherDataReaderBase __instance, ref Vec3d pos, bool useArgValues)
    {
        if (!Globe.Enabled) return;
        var system = ReaderSystem(__instance);
        var blocks = system.api.World.BlockAccessor;
        bool clouds = CloudLayer.IsForClouds(__instance);
        pos = clouds ? Under(__instance, blocks, pos) : Loaded(blocks, pos);
        // The squares of the clouds can lie across the regions in any way
        if (clouds && !CloudLayer.IsSetFor(__instance, (int)Math.Round(pos.X / blocks.RegionSize) - 1, (int)Math.Round(pos.Z / blocks.RegionSize) - 1)) SetSims(__instance, system, pos, true);
        if (ReaderRegion != null && useArgValues) return;
        var here = blocks.GetMapRegion((int)pos.X / blocks.RegionSize, (int)pos.Z / blocks.RegionSize);
        if (ReaderRegion == null) regionHere = here;
        else if (here != null) ReaderRegion(__instance) = here;
    }

    [ThreadStatic] static IMapRegion regionHere;

    /// <summary>1.23 takes the climate from the region that the weather belongs to. Places that share their weather each have their own climate.</summary>
    static IEnumerable<CodeInstruction> ClimateFromHere(IEnumerable<CodeInstruction> code)
    {
        var region = AccessTools.Field(typeof(WeatherSimulationRegion), "MapRegion");
        int found = 0;
        foreach (var line in code)
        {
            yield return line;
            if (!line.LoadsField(region)) continue;
            found++;
            yield return CodeInstruction.Call(typeof(GlobeWeather), nameof(RegionHere));
        }
        if (found == 0) throw new InvalidOperationException("The game's weather reader has changed");
    }

    static IMapRegion RegionHere(IMapRegion ofWeather) => Globe.Enabled ? regionHere ?? ofWeather : ofWeather;

    static bool CloudsAround(WeatherDataReaderBase __instance, int cloudTileX, int cloudTileZ, ref double __result)
    {
        if (!Globe.Enabled) return true;
        if (CloudLayer.IsForClouds(__instance))
        {
            __result = GameMath.Lerp(CloudLayer.Thickness(__instance, cloudTileX, cloudTileZ), (double)ReaderOverlay(__instance).State.nowbaseThickness, __instance.lerpRainCloudOverlay);
            return false;
        }
        var system = ReaderSystem(__instance);
        int size = system.api.World.BlockAccessor.RegionSize;
        int tileSize = system.CloudTileSize;
        if ((Globe.HasPoles || Globe.Islands) && (cloudTileZ * tileSize < Globe.North || cloudTileZ * tileSize >= Globe.South))
        {
            var (x, z) = Home((cloudTileX + 0.5) * tileSize, (cloudTileZ + 0.5) * tileSize);
            cloudTileX = (int)(x / tileSize);
            cloudTileZ = (int)(z / tileSize);
        }
        int west = (int)Math.Round(cloudTileX * tileSize / (double)size) - 1;
        int north = (int)Math.Round(cloudTileZ * tileSize / (double)size) - 1;

        // Each region knows its own cloud tiles only, so count from the region's own corner
        double Thickness(int side, int row, int sim)
        {
            var region = __instance.AdjacentSims[sim];
            int fromWest = cloudTileX - (int)Math.Floor((west + side) * size / (double)tileSize);
            int fromNorth = cloudTileZ - (int)Math.Floor((north + row) * size / (double)tileSize);
            return region.GetBlendedCloudThicknessAt(region.cloudTilebasePosX + fromWest, region.cloudTilebasePosZ + fromNorth);
        }

        double clouds = GameMath.BiLerp(Thickness(0, 0, 0), Thickness(0, 1, 1), Thickness(1, 0, 2), Thickness(1, 1, 3), __instance.LerpLeftRight, __instance.LerpTopBot);
        __result = GameMath.Lerp(clouds, (double)ReaderOverlay(__instance).State.nowbaseThickness, __instance.lerpRainCloudOverlay);
        return false;
    }

    // ---- Server ----

    static void TellFarSide(WeatherSystemServer __instance, WeatherState state)
    {
        if (!Globe.Enabled) return;
        int size = __instance.sapi.WorldManager.RegionSize, cap = CapOf(state.RegionZ, size);
        var data = SerializerUtil.Serialize(state);
        foreach (var player in __instance.sapi.World.AllOnlinePlayers)
        {
            if (player.Entity == null) continue;
            int hereX = (int)player.Entity.Pos.X / size, hereZ = (int)player.Entity.Pos.Z / size;
            // The game itself tells players close to the region
            if (Math.Abs(state.RegionX - hereX) <= 1 && Math.Abs(state.RegionZ - hereZ) <= 1) continue;
            bool near = false;
            if (cap != 0) near = CapOf(hereZ, size) == cap || CapOf(hereZ - 1, size) == cap || CapOf(hereZ + 1, size) == cap;
            else foreach (var (x, z) in TwinRegions(state.RegionX, state.RegionZ, size)) near |= Math.Abs(x - hereX) <= 1 && Math.Abs(z - hereZ) <= 1;
            if (near) __instance.serverChannel.SendPacket(state, data, (IServerPlayer)player);
        }
        if (cap != 0)
        {
            foreach (long key in new List<long>(__instance.weatherSimByMapRegion.Keys))
            {
                var region = __instance.MapRegionPosFromIndex2D(key);
                if (CapOf(region.Z, size) == cap && (region.X != state.RegionX || region.Z != state.RegionZ)) __instance.sapi.WorldManager.GetMapRegion(region.X, region.Z)?.SetModdata("weatherState", data);
            }
            return;
        }
        foreach (var (x, z) in TwinRegions(state.RegionX, state.RegionZ, size))
        {
            if (x != state.RegionX || z != state.RegionZ) __instance.sapi.WorldManager.GetMapRegion(x, z)?.SetModdata("weatherState", data);
        }
    }

    static void StrikeRealLand(ref Vec3d pos)
    {
        if (!Globe.Enabled) return;
        var (x, z) = Home(pos.X, pos.Z);
        pos = new Vec3d(x, pos.Y, z);
    }

    /// <summary>The strips get their snow by copying, like every other block.</summary>
    static bool SnowOnRealLandOnly(Vec2i chunkPos) => !Globe.Enabled || !Globe.IsCopyChunk(chunkPos.X, chunkPos.Y);

    // ---- Client ----

    static ICoreClientAPI capi;
    static readonly object ParticleGate = new();

    public static void StartClient(ICoreClientAPI api)
    {
        capi = api;
        CloudLayer.StartClient(api);
    }

    static void UpdateLoadedSide(WeatherSystemClient __instance, WeatherState msg)
    {
        if (!Globe.Enabled) return;
        var blocks = __instance.capi.World.BlockAccessor;
        if (blocks.GetMapRegion(msg.RegionX, msg.RegionZ) != null) return;
        if (CapOf(msg.RegionZ, blocks.RegionSize) is var cap and not 0)
        {
            foreach (long key in __instance.weatherSimByMapRegion.Keys)
            {
                var region = __instance.MapRegionPosFromIndex2D(key);
                if (CapOf(region.Z, blocks.RegionSize) != cap || blocks.GetMapRegion(region.X, region.Z) == null) continue;
                (msg.RegionX, msg.RegionZ) = (region.X, region.Z);
                return;
            }
            return;
        }
        foreach (var (x, z) in TwinRegions(msg.RegionX, msg.RegionZ, blocks.RegionSize))
        {
            if (blocks.GetMapRegion(x, z) == null) continue;
            msg.RegionX = x;
            msg.RegionZ = z;
            return;
        }
    }

    static void StrikeNearestCopy(ref Vec3d pos)
    {
        var player = capi?.World.Player?.Entity;
        if (!Globe.Enabled || player == null) return;
        var step = Globe.StepTowards(pos.X, pos.Z, player.Pos.X, player.Pos.Z);
        if (!step.IsNone) pos = new Vec3d(step.ToX(pos.X, pos.Z), pos.Y, step.ToZ(pos.X, pos.Z));
    }

    static IEnumerable<CodeInstruction> CloudTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(Patches.Swap(code,
        AccessTools.PropertyGetter(typeof(EntityPos), nameof(EntityPos.X)), Patches.Need(typeof(GlobeWeather), nameof(CloudX)), "clouds"),
        AccessTools.PropertyGetter(typeof(EntityPos), nameof(EntityPos.Z)), Patches.Need(typeof(GlobeWeather), nameof(CloudZ)), "clouds");

    /// <summary>Where the player is on the map of the clouds.</summary>
    public static double CloudX(EntityPos pos) => pos == capi?.World.Player?.Entity.Pos ? CloudLayer.X(pos) : pos.X;
    public static double CloudZ(EntityPos pos) => pos == capi?.World.Player?.Entity.Pos ? CloudLayer.Z(pos) : pos.Z;

    static void ParticlesStart(ref bool __state) => Monitor.Enter(ParticleGate, ref __state);

    static void ParticlesEnd(bool __state)
    {
        if (__state) Monitor.Exit(ParticleGate);
    }

    /// <summary>
    /// Moves the player's view with moveView, and takes the clouds, rain drops, snow flakes and smoke along.
    /// Rain is worked out on another thread, which must not see half of the move.
    /// </summary>
    public static void Cross(ClientMain game, Step offset, Action moveView)
    {
        CloudLayer.Cross(offset);
        bool locked = Monitor.TryEnter(ParticleGate, 50);
        try
        {
            moveView();
            // Without the lock the rain has to fade back in, but that beats freezing the game
            if (locked) MoveParticles(game, offset);
        }
        finally
        {
            if (locked) Monitor.Exit(ParticleGate);
        }
    }

    static void MoveParticles(ClientMain game, Step offset)
    {
        foreach (var system in game.clientSystems ?? Array.Empty<ClientSystem>())
        {
            if (system is not SystemRenderParticles particles) continue;
            foreach (var pool in MainPools(particles)) MovePool(pool as ParticlePoolQuads, offset);
            foreach (var pool in ThreadPools(particles)) MovePool(pool as ParticlePoolQuads, offset);
        }
    }

    public static void MovePool(ParticlePoolQuads pool, Step offset)
    {
        if (pool == null) return;
        for (var particle = pool.ParticlesPool.FirstAlive; particle != null; particle = particle.Next)
        {
            (particle.Position.X, particle.Position.Z) = offset.To(particle.Position.X, particle.Position.Z);
            if (!offset.Turn) continue;
            var (speedX, speedZ) = offset.Direction(particle.Velocity.X, particle.Velocity.Z);
            (particle.Velocity.X, particle.Velocity.Z) = ((float)speedX, (float)speedZ);
        }
        foreach (var camera in PoolCameras(pool) ?? Array.Empty<Vec3d>()) offset.Apply(camera);
    }
}
