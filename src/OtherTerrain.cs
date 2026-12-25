using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// Makes land from other terrain mods go around the globe. Such a mod shapes land in its own way, which knows nothing of a globe,
/// so its land at the two ends doesn't fit. This asks the mod itself for the land just past the end, and RoundTerrain then turns
/// one into the other. It works for every mod that shapes land in the usual step of the game, or changes the game's own shapes.
/// </summary>
public class OtherTerrain
{
    static readonly Type Supply = typeof(ServerMain).Assembly.GetType("Vintagestory.Server.ServerSystemSupplyChunks", true);
    static readonly AccessTools.FieldRef<ServerMain, ChunkDataPool> Pool = AccessTools.FieldRefAccess<ServerMain, ChunkDataPool>("serverChunkDataPool");
    static readonly AccessTools.FieldRef<ServerChunk, ServerMapChunk> MapUnder = AccessTools.FieldRefAccess<ServerChunk, ServerMapChunk>("serverMapChunk");
    static readonly AccessTools.FieldRef<ChunkColumnLoadRequest, ServerChunk[]> Chunks = AccessTools.FieldRefAccess<ChunkColumnLoadRequest, ServerChunk[]>("Chunks");
    static readonly AccessTools.FieldRef<ChunkColumnLoadRequest, ServerMapChunk> MapOf = AccessTools.FieldRefAccess<ChunkColumnLoadRequest, ServerMapChunk>("MapChunk");
    const int MostRegions = 32;

    readonly ServerMain server;
    readonly ChunkColumnGenerationDelegate[] shapers;
    readonly System.Func<int, int, long, ITreeAttribute, bool, ServerMapRegion> regionOf;
    readonly Dictionary<long, ServerMapRegion> regions = new();
    readonly Queue<long> oldest = new();
    readonly int water;

    /// <summary>What to call it in the log.</summary>
    public string Names { get; }

    OtherTerrain(ServerMain server, ChunkColumnGenerationDelegate[] shapers, string names, int water)
    {
        this.server = server;
        this.shapers = shapers;
        this.water = water;
        Names = names;
        object thread = AccessTools.Field(typeof(ServerMain), "chunkThread").GetValue(server);
        regionOf = Versions.RegionMaker(AccessTools.Field(thread.GetType(), "loadsavechunks").GetValue(thread));
    }

    // ---- Is there any? ----

    static bool FromTheGame(ChunkColumnGenerationDelegate step) => step.Method.DeclaringType?.Assembly is { } from
        && (from == typeof(GenTerra).Assembly || from == typeof(ServerMain).Assembly || from == typeof(OtherTerrain).Assembly);

    /// <summary>Null when the land has the game's own shape. Call this when all mods have started.</summary>
    /// <param name="mine">The step that joins the land up. It moves to after the mod's step, if it was before it.</param>
    public static OtherTerrain Find(ICoreServerAPI api, ChunkColumnGenerationDelegate mine, int water)
    {
        var steps = api.Event.GetRegisteredWorldGenHandlers("standard")?.OnChunkColumnGen[(int)EnumWorldGenPass.Terrain];
        int at = steps?.IndexOf(mine) ?? -1;
        if (at < 0) return null;
        bool own = steps.Take(at).Any(step => step.Target is GenTerra);
        if (!own && at == 0)
        {
            int first = steps.FindIndex(step => !FromTheGame(step));
            if (first < 0) return null;
            steps.RemoveAt(at);
            steps.Insert(first, mine);
            at = first;
        }
        var others = steps.Take(at).Where(step => !FromTheGame(step)).Select(step => step.Method.DeclaringType?.Assembly.GetName().Name).ToList();
        foreach (var method in new MethodBase[] { Patches.Need(typeof(GenTerra), "generate"), Patches.Need(typeof(GenTerra), "OnChunkColumnGen"), RoundTerrain.ColumnMethod() })
        {
            if (Harmony.GetPatchInfo(method) is { } info) others.AddRange(info.Owners.Where(owner => owner != Patches.Id));
        }
        if (others.Count == 0) return null;
        return new OtherTerrain((ServerMain)api.World, steps.Take(at).ToArray(), string.Join(", ", others.Distinct()), water);
    }

    // ---- Asking for land ----

    /// <summary>
    /// The mod needs the maps of the place it is asked about. Usually the game makes those on one thread, but land is shaped on
    /// another, so take turns.
    /// </summary>
    internal static readonly object Turns = new();
    static void BeforeRegion() => Monitor.Enter(Turns);
    static void AfterRegion() => Monitor.Exit(Turns);

    public static void Apply(Harmony harmony) => harmony.Patch(Patches.Need(Supply, "GetOrCreateMapRegionNoStore"),
        prefix: new HarmonyMethod(typeof(OtherTerrain), nameof(BeforeRegion)), finalizer: new HarmonyMethod(typeof(OtherTerrain), nameof(AfterRegion)));

    ServerMapRegion Region(int chunkX, int chunkZ)
    {
        int x = chunkX / 16, z = chunkZ / 16;
        long index = server.WorldMap.MapRegionIndex2D(x, z);
        if (regions.TryGetValue(index, out var region)) return region;
        if (regions.Count >= MostRegions) regions.Remove(oldest.Dequeue());
        oldest.Enqueue(index);
        return regions[index] = regionOf(x, z, index, null, false);
    }

    /// <summary>The land as the mod shapes it somewhere else, turned the way it is seen from here.</summary>
    public (BitArray Solid, int Water)[] ShapeAt(Step step, int chunkX, int chunkZ, int seaLevel)
    {
        int cx = step.ChunkX(chunkX, chunkZ), cz = step.ChunkZ(chunkX, chunkZ);
        var map = ServerMapChunk.CreateNew(Region(cx, cz));
        var request = new ChunkColumnLoadRequest(server.WorldMap.MapChunkIndex2D(cx, cz), cx, cz, 0, (int)EnumWorldGenPass.Terrain, server);
        var chunks = new ServerChunk[server.WorldMap.ChunkMapSizeY];
        for (int i = 0; i < chunks.Length; i++)
        {
            chunks[i] = ServerChunk.CreateNew(Pool(server));
            MapUnder(chunks[i]) = map;
            chunks[i].Unpack();
        }
        Chunks(request) = chunks;
        MapOf(request) = map;
        foreach (var shaper in shapers) shaper(request);
        var there = Read(chunks, seaLevel);
        foreach (var chunk in chunks) chunk.Dispose();
        if (!step.Turn) return there;
        var turned = new (BitArray, int)[1024];
        for (int i = 0; i < 1024; i++)
        {
            int x = step.BlockX(chunkX * 32 + i % 32, chunkZ * 32 + i / 32), z = step.BlockZ(chunkX * 32 + i % 32, chunkZ * 32 + i / 32);
            turned[i] = there[(z & 31) * 32 + (x & 31)];
        }
        return turned;
    }

    public (BitArray Solid, int Water)[] Read(IServerChunk[] chunks, int seaLevel)
    {
        var result = new (BitArray Solid, int Water)[1024];
        for (int i = 0; i < 1024; i++) result[i] = (new BitArray(chunks.Length * 32), 0);
        for (int y = 0; y < chunks.Length * 32; y++)
        {
            var data = chunks[y / 32].Data;
            for (int i = 0, index = y % 32 * 1024; i < 1024; i++, index++)
            {
                if (data.GetBlockIdUnsafe(index) != 0) result[i].Solid[y] = true;
                // Ice is only on top, so what is one further down counts
                else if (y < seaLevel && (y < seaLevel - 1 || result[i].Water == 0) && data.GetFluid(index) is var fluid && fluid != 0) result[i].Water = fluid;
            }
        }
        for (int i = 0; i < 1024; i++)
        {
            if (result[i].Water == 0) result[i].Water = water;
        }
        return result;
    }
}
