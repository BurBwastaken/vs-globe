using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VSGlobe;

/// <summary>Things that keep the server fast enough for flying around with a big view distance.</summary>
public static class ServerSpeed
{
    /// <summary>
    /// How far from the border the copied land is still made by the game, in blocks. Land at the border looks at what is next to it
    /// while it is made. Everything further out only waits for its copy.
    /// </summary>
    const int StillMade = 64;
    const int Waiting = 16384;

    static readonly Type ChunkSupply = typeof(ServerMain).Assembly.GetType("Vintagestory.Server.ServerSystemSupplyChunks", true);

    /// <summary>How many extra threads make land. Usually this depends on the computer.</summary>
    public static int? Threads { get; set; }

    static int sunlight;

    /// <summary>Set to turn this off, for tests that compare.</summary>
    public static bool MakeEverything { get; set; }

    static readonly AccessTools.FieldRef<ChunkColumnLoadRequest, ServerChunk[]> Chunks = AccessTools.FieldRefAccess<ChunkColumnLoadRequest, ServerChunk[]>("Chunks");
    static readonly AccessTools.FieldRef<ChunkColumnLoadRequest, ServerMapChunk> MapOf = AccessTools.FieldRefAccess<ChunkColumnLoadRequest, ServerMapChunk>("MapChunk");
    static readonly AccessTools.FieldRef<ServerChunk, ServerMapChunk> MapUnder = AccessTools.FieldRefAccess<ServerChunk, ServerMapChunk>("serverMapChunk");
    static readonly AccessTools.FieldRef<ServerMain, ChunkDataPool> Pool = AccessTools.FieldRefAccess<ServerMain, ChunkDataPool>("serverChunkDataPool");

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(typeof(ServerSpeed), name);
        harmony.Patch(Patches.Need(ChunkSupply, "GenerateNewChunkColumn"), prefix: Mine(nameof(OnlyRealLand)));
        harmony.Patch(Patches.Need(ChunkSupply, "loadChunkAreaBlocking"), prefix: Mine(nameof(NowNeeded)), finalizer: Mine(nameof(NoLongerNeeded)), transpiler: Mine(nameof(PatienceTranspiler)));
        harmony.Patch(Patches.Need(ChunkSupply, "GeneratorThreadLoop"), transpiler: Mine(nameof(RestTranspiler)));
    }

    // ---- Pausing while somebody waits for land ----
    // For a teleport the game makes one piece of land at once, and even a paused game first finishes it. The extra threads
    // stop straight away when it is paused, though, so that land would never be done. After 12 seconds the game then thinks
    // it is stuck and closes the world. So they go on until that piece is there.

    static volatile bool needed;

    static void NowNeeded() => needed = true;

    static void NoLongerNeeded() => needed = false;

    /// <summary>12 seconds are too few on a slow computer, or when real heights have to be downloaded first.</summary>
    static IEnumerable<CodeInstruction> PatienceTranspiler(IEnumerable<CodeInstruction> code)
    {
        foreach (var instruction in code)
        {
            if (instruction.LoadsConstant(12000)) instruction.operand = 90000;
            yield return instruction;
        }
    }

    static IEnumerable<CodeInstruction> RestTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        AccessTools.PropertyGetter(typeof(ServerMain), nameof(ServerMain.Suspended)), Patches.Need(typeof(ServerSpeed), nameof(MayRest)), "land making threads");

    public static bool MayRest(ServerMain server) => server.Suspended && !needed;

    /// <summary>
    /// The land in the strips is replaced by copies anyway, so don't make it twice. It is empty and finished from the start, or
    /// another thread could begin to work on it. That also saves the time in which the game would get everything around it ready.
    /// </summary>
    static bool OnlyRealLand(ServerMapChunk mapChunk, ChunkColumnLoadRequest chunkRequest)
    {
        IChunkColumnGenerateRequest column = chunkRequest;
        var server = MirrorSystem.Instance?.Server;
        if (!Globe.Enabled || MakeEverything || server == null || !Globe.OnlyCopied(column.ChunkX, column.ChunkZ, StillMade)) return true;
        var chunks = new ServerChunk[server.WorldMap.ChunkMapSizeY];
        for (int i = 0; i < chunks.Length; i++)
        {
            chunks[i] = ServerChunk.CreateNew(Pool(server));
            MapUnder(chunks[i]) = mapChunk;
            chunks[i].Lighting.ClearWithSunlight((ushort)sunlight);
            chunks[i].MarkModified();
        }
        Chunks(chunkRequest) = chunks;
        MapOf(chunkRequest) = mapChunk;
        mapChunk.WorldGenVersion = 3;
        mapChunk.CurrentIncompletePass = EnumWorldGenPass.Done;
        mapChunk.DirtyForSaving = true;
        return false;
    }

    /// <summary>
    /// With a view distance over 700 blocks or so, more land waits to be made than the game has room for. It then throws
    /// all of it away and starts again. This makes more room, and lets more than one thread work on it. Both are settings
    /// the game has itself, but they are read before mods start.
    /// </summary>
    public static void MoreRoom(ServerMain server, ILogger log)
    {
        sunlight = server.SunBrightness;
        try
        {
            if (MakeEverything) return;
            var thread = AccessTools.Field(typeof(ServerMain), "chunkThread").GetValue(server);
            var field = AccessTools.Field(thread.GetType(), "requestedChunkColumns");
            var queue = field.GetValue(thread);
            int room = (int)AccessTools.Property(queue.GetType(), "Capacity").GetValue(queue), used = (int)AccessTools.Property(queue.GetType(), "Count").GetValue(queue);
            var threads = AccessTools.Field(thread.GetType(), "additionalWorldGenThreadsCount");
            int before = (int)threads.GetValue(thread), wanted = before;
            // Every thread does other steps of the work, and there are not enough steps for more than this
            if (!server.ReducedServerThreads && before == 0) wanted = Threads ?? GameMath.Clamp(Environment.ProcessorCount / 4 - 1, 0, 3);
            if (used > 0) return;
            if (room < Waiting || wanted > before) field.SetValue(thread, AccessTools.Constructor(queue.GetType(), new[] { typeof(int), typeof(int) }).Invoke(new object[] { Math.Max(room, Waiting), wanted + 2 }));
            threads.SetValue(thread, wanted);
            log.Notification("[vsglobe] Room for {0} pieces of land to be made, was {1}. Extra threads for it: {2}, was {3}", Math.Max(room, Waiting), room, wanted, before);
        }
        catch (Exception e)
        {
            log.Warning("[vsglobe] Could not make room for more land, so a big view distance may be slow: {0}", e.Message);
        }
    }
}
