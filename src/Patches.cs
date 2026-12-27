using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Vintagestory.Server.Systems;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// Changes to the game's own code. In single player the client and server share one process, so the
/// patches are applied once and counted.
/// </summary>
public static class Patches
{
    internal const string Id = "vsglobe";
    static readonly object Lock = new();
    static int users;
    static bool clientPatched;
    static Harmony harmony;

    public static void Acquire(ILogger logger, bool client)
    {
        lock (Lock)
        {
            bool first = users++ == 0;
            if (!first && (!client || clientPatched)) return;
            if (first)
            {
                harmony = new Harmony(Id);
                Apply();
                GlobeWeather.Apply(harmony);
                SnowCaps.Apply(harmony);
                SeamEntities.Apply(harmony);
                SeamEffects.Apply(harmony);
                GlobeClimate.Apply(harmony);
                RoundWorldGen.Apply(harmony);
                TimeZones.Apply(harmony);
                FarOut.Apply(harmony);
                Ropes.Apply(harmony);
                TallWorld.Apply(harmony);
            }
            // A server on its own has no graphics code, so these can't be patched there
            if (client)
            {
                GlobeWeather.ApplyClient(harmony);
                Curve.ApplyClient(harmony);
                Sky.ApplyClient(harmony);
                DustCloud.ApplyClient(harmony);
                TimeZones.ApplyClient(harmony);
                GlobeMap.ApplyClient(harmony);
                MapTeleport.ApplyClient(harmony);
                SafeClosing.ApplyClient(harmony);
                NearPicture.Apply(harmony);
                clientPatched = true;
            }
            logger.Notification("[vsglobe] {0} game methods patched", harmony.GetPatchedMethods().Count());
        }
    }

    public static void Release()
    {
        lock (Lock)
        {
            if (--users > 0) return;
            users = 0;
            harmony?.UnpatchAll(Id);
            harmony = null;
            clientPatched = false;
        }
    }

    static HarmonyMethod Mine(string name) => new(typeof(Patches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));

    internal static MethodInfo Need(Type type, string name, params Type[] args)
    {
        var method = args.Length == 0 ? OnlyOne(type, name) : AccessTools.DeclaredMethod(type, name, args);
        return method ?? throw new MissingMethodException(type?.FullName, name);
    }

    /// <summary>
    /// Changed versions of the game, such as Optimum, can have more methods with the same name, and then the search for a name alone fails.
    /// The game's own one is the one with the fewest parameters that the others start with.
    /// </summary>
    static MethodInfo OnlyOne(Type type, string name)
    {
        try { return AccessTools.DeclaredMethod(type, name); }
        catch (AmbiguousMatchException)
        {
            MethodInfo best = null;
            foreach (var method in type.GetMethods(AccessTools.allDeclared))
                if (method.Name == name && !method.ContainsGenericParameters && (best == null || method.GetParameters().Length < best.GetParameters().Length)) best = method;
            return best;
        }
    }

    static void Apply()
    {
        // Server: send and keep the land on both sides of the seam
        var send = AccessTools.TypeByName("Vintagestory.Server.ServerSystemSendChunks");
        var unload = AccessTools.TypeByName("Vintagestory.Server.ServerSystemUnloadChunks");
        harmony.Patch(Need(send, "loadSendableChunksAtCurrentRadius"), transpiler: Mine(nameof(SendTranspiler)));
        harmony.Patch(Need(unload, "SendOutOfRangeChunkUnloads"), transpiler: Mine(nameof(KeepTranspiler)));
        harmony.Patch(Need(unload, "FindUnloadableChunkColumnCandidates"), transpiler: Mine(nameof(KeepTranspiler)));

        ServerSpeed.Apply(harmony);
        OtherTerrain.Apply(harmony);
        FarSketch.Apply(harmony);
        LandScout.Apply(harmony);

        // Server: notice every block change
        var map = typeof(ServerWorldMap);
        harmony.Patch(Need(typeof(ServerMain), "SendSetBlock", typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool)), postfix: Mine(nameof(ChangedXyz)));
        harmony.Patch(Need(map, "MarkBlockModified"), postfix: Mine(nameof(ChangedPos)));
        harmony.Patch(Need(map, "MarkBlockEntityDirty"), postfix: Mine(nameof(ChangedPos)));
        harmony.Patch(Need(map, "MarkDecorsDirty"), postfix: Mine(nameof(ChangedDecor)));
        // The game's compiler folds MarkBlockModified and MarkDecorsDirty into these, so they need their own patch
        harmony.Patch(Need(map, "SendBlockUpdateBulk"), postfix: Mine(nameof(ChangedMany)));
        harmony.Patch(Need(map, "SendDecorUpdateBulk"), postfix: Mine(nameof(ChangedDecors)));
        harmony.Patch(Need(map, "SendBlockUpdateBulkMinimal"), postfix: Mine(nameof(ChangedBulk)));

        // Server: newer game versions refuse a player who suddenly moves over 128 blocks, so follow them over the seam first
        harmony.Patch(Need(typeof(EntityPosExtensions), "SetFromPacket"), prefix: Mine(nameof(FollowCrossing)));

        // Server: no trees growing through the seam, they would be cut in half
        harmony.Patch(Need(typeof(TreeGenInstance), "GrowTree", typeof(IBlockAccessor), typeof(BlockPos), typeof(LCGRandom)), prefix: Mine(nameof(NoTreeOnSeam)));

        // Client: don't hide land near the seam, and give both copies the same random plant looks
        harmony.Patch(Need(typeof(ChunkCuller), "CullInvisibleChunks"), transpiler: Mine(nameof(CullTranspiler)));
        harmony.Patch(Need(typeof(ChunkTesselator), "NowProcessChunk"), prefix: Mine(nameof(MeshStart)), finalizer: Mine(nameof(MeshEnd)));
        var ints = new[] { typeof(int), typeof(int), typeof(int) };
        harmony.Patch(Need(typeof(GameMath), "MurmurHash3", ints), prefix: Mine(nameof(SameHash)));
        harmony.Patch(Need(typeof(GameMath), "oaatHash", ints), prefix: Mine(nameof(SameHash)));
        harmony.Patch(Need(typeof(GameMath), "oaatHashU", ints), prefix: Mine(nameof(SameHash)));
    }

    internal static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code, MethodInfo from, MethodInfo to, string where)
    {
        int swapped = 0;
        foreach (var instruction in code)
        {
            if (instruction.Calls(from))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = to;
                swapped++;
            }
            yield return instruction;
        }
        if (swapped == 0) throw new InvalidOperationException("vsglobe: nothing to replace in " + where + ", game version not supported");
    }

    static IEnumerable<CodeInstruction> SendTranspiler(IEnumerable<CodeInstruction> code) => Swap(code,
        Need(typeof(ShapeUtil), nameof(ShapeUtil.GetOctagonPoints)), Need(typeof(Patches), nameof(PointsToSend)), "chunk sending");

    static IEnumerable<CodeInstruction> KeepTranspiler(IEnumerable<CodeInstruction> code) => Swap(code,
        Need(typeof(ShapeUtil), nameof(ShapeUtil.LoadOctagonIndices)), Need(typeof(Patches), nameof(IndicesToKeep)), "chunk unloading");

    static IEnumerable<CodeInstruction> CullTranspiler(IEnumerable<CodeInstruction> code) => Swap(code,
        AccessTools.PropertyGetter(typeof(ClientSettings), nameof(ClientSettings.Occlusionculling)), Need(typeof(Patches), nameof(CullingAllowed)), "occlusion culling");

    public static Vec2i[] PointsToSend(int x, int z, int radius)
    {
        var points = ShapeUtil.GetOctagonPoints(x, z, radius);
        var mirror = MirrorSystem.Instance;
        if (!Globe.Enabled || mirror == null) return points;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();

        int width = Globe.Width / 32;
        var seen = new HashSet<(int, int)>();
        var result = new List<Vec2i>(points.Length * 2);
        void Add(int cx, int cz)
        {
            if (cx < 0 || cx >= width || cz < 0 || !seen.Add((cx, cz))) return;
            if (mirror.ReadyToSend(cx, cz)) result.Add(new Vec2i(cx, cz));
        }
        foreach (var point in points)
        {
            Add(point.X, point.Y);
            foreach (var step in Globe.Islands ? Globe.ChunkCopies(point.X, point.Y) : Globe.Steps) Add(step.ChunkX(point.X, point.Y), step.ChunkZ(point.X, point.Y));
        }
        Smoothness.Add("server sending", System.Diagnostics.Stopwatch.GetTimestamp() - start);
        return result.ToArray();
    }

    public static void IndicesToKeep(ICollection<long> list, int x, int z, int radius, int mapSizeX)
    {
        ShapeUtil.LoadOctagonIndices(list, x, z, radius, mapSizeX);
        if (!Globe.Enabled) return;
        if (Globe.Islands)
        {
            // Close to a corner of a lid, land next to each other can have its copies in very different places
            if (Globe.DistanceToSeam(x * 32 + 16, z * 32 + 16) > radius * 32 + 64) return;
            for (int ring = 0; ring <= radius; ring++)
            {
                foreach (var point in ShapeUtil.GetOctagonPoints(x, z, ring))
                {
                    foreach (var step in Globe.ChunkCopies(point.X, point.Y)) list.Add((long)step.ChunkZ(point.X, point.Y) * mapSizeX + step.ChunkX(point.X, point.Y));
                }
            }
            return;
        }
        foreach (var step in Globe.Steps)
        {
            int cx = step.ChunkX(x, z), cz = step.ChunkZ(x, z);
            if (cx < -radius || cx > mapSizeX + radius || cz < -radius || step.Turn && cz > Globe.Length / 32 + radius) continue;
            ShapeUtil.LoadOctagonIndices(list, cx, cz, radius, mapSizeX);
        }
    }

    /// <summary>The game leaves out chunks that others hide. That goes wrong at the seam, and from above the top of the world, where nothing hides anything.</summary>
    public static bool CullingAllowed() => ClientSettings.Occlusionculling && !ClientCrossing.NearSeam && !ClientCrossing.AboveTheWorld;

    static void ChangedXyz(int posX, int posY, int posZ) => MirrorSystem.Instance?.NoteChange(posX, posY, posZ, false);

    static void ChangedPos(BlockPos pos) => MirrorSystem.Instance?.NoteChange(pos.X, pos.InternalY, pos.Z, false);

    static void ChangedDecor(BlockPos pos) => MirrorSystem.Instance?.NoteChange(pos.X, pos.InternalY, pos.Z, true);

    static void ChangedMany(IEnumerable<BlockPos> blockUpdates)
    {
        var mirror = MirrorSystem.Instance;
        if (mirror == null) return;
        foreach (var pos in blockUpdates) mirror.NoteChange(pos.X, pos.InternalY, pos.Z, false);
    }

    static void ChangedDecors(IEnumerable<BlockPos> updatedDecorPositions)
    {
        var mirror = MirrorSystem.Instance;
        if (mirror == null) return;
        foreach (var pos in updatedDecorPositions) mirror.NoteChange(pos.X, pos.InternalY, pos.Z, true);
    }

    static void ChangedBulk(Dictionary<BlockPos, BlockUpdate> updates)
    {
        var mirror = MirrorSystem.Instance;
        if (mirror == null) return;
        foreach (var pos in updates.Keys) mirror.NoteChange(pos.X, pos.InternalY, pos.Z, false);
    }

    static bool NoTreeOnSeam(IBlockAccessor blockAccessor, BlockPos pos) =>
        !Globe.Enabled || blockAccessor is not IWorldGenBlockAccessor || Globe.DistanceToSeam(pos.X + 0.5, pos.Z + 0.5) > 10;

    [ThreadStatic] static bool meshingStrip;
    [ThreadStatic] static Step meshingStep;

    static void MeshStart(int chunkX, int chunkZ)
    {
        meshingStrip = Globe.Enabled && Globe.IsCopyChunk(chunkX, chunkZ);
        if (meshingStrip) meshingStep = Globe.HomeStep(chunkX * 32 + 16, chunkZ * 32 + 16);
    }

    static void MeshEnd() => meshingStrip = false;

    /// <summary>The game also makes hashes of minus the position.</summary>
    static void SameHash(ref int x, ref int z)
    {
        if (!meshingStrip) return;
        // Many hashes leave z out by passing something small. After a quarter turn the real x can't be told then.
        bool withZ = Math.Abs(z) > 31;
        if (!withZ && meshingStep.Turns % 2 == 1) return;
        int realX = meshingStep.BlockX(Math.Abs(x), Math.Abs(z)), realZ = meshingStep.BlockZ(Math.Abs(x), Math.Abs(z));
        x = x < 0 ? -realX : realX;
        if (meshingStep.Turn && withZ) z = z < 0 ? -realZ : realZ;
    }

    static void FollowCrossing(EntityPos pos, Packet_EntityPosition packet, Entity entity)
    {
        if (!Globe.Enabled || packet == null || entity is not EntityPlayer || entity.World?.Side != EnumAppSide.Server || pos != entity.Pos) return;
        var crossed = Globe.CrossingBetween(entity.Pos.X, entity.Pos.Z, CollectibleNet.DeserializeDoublePrecise(packet.X), CollectibleNet.DeserializeDoublePrecise(packet.Z));
        if (crossed.IsNone) return;
        crossed.Apply(entity.Pos);
        // Straight away, or whatever is chasing the player would lose them
        MirrorSystem.Instance?.SortEntities();
    }
}
