using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.API.Server;
using Vintagestory.Server;
using Vintagestory.Server.Systems;

namespace VSGlobe;

/// <summary>
/// Makes creatures, items and other players show up across the seam. Every place near the seam exists twice,
/// so a creature can stand in either copy. The server keeps each one in the copy closest to its nearest player,
/// so that hunting, hitting and picking up all work with ordinary distances. Each client then shows everything
/// in the copy closest to its own player.
/// </summary>
public static class SeamEntities
{
    /// <summary>Creatures further than this from every player go back to the real land.</summary>
    const double NearPlayer = 160;
    /// <summary>How much closer the other copy has to be. Stops flipping between two players.</summary>
    const double Hysteresis = 8;

    // ---- Which copy ----

    static Step StepTowards(EntityPos pos, EntityPos place, double hysteresis = 0) => Globe.StepTowards(pos.X, pos.Z, place.X, place.Z, hysteresis);

    /// <summary>The shortest squared distance over the ground, going around the globe or over a pole if that is shorter.</summary>
    public static double Around(double x, double z, double otherX, double otherZ)
    {
        double Squared(double px, double pz) => (px - otherX) * (px - otherX) + (pz - otherZ) * (pz - otherZ);
        double best = Squared(x, z);
        if (!Globe.Enabled) return best;
        foreach (var step in Globe.Islands ? Globe.CopiesOf(x, z) : Globe.Steps) best = Math.Min(best, Squared(step.ToX(x, z), step.ToZ(x, z)));
        return best;
    }

    // ---- Moving something without it noticing ----

    static readonly Dictionary<Type, FieldInfo[]> PlaceFields = new();
    static readonly Type[] PlaceTypes = { typeof(Vec3d), typeof(FastVec3d), typeof(EntityPos), typeof(BlockPos), typeof(List<Vec3d>), typeof(PositionSnapshot), typeof(Queue<PositionSnapshot>) };

    static readonly Dictionary<Type, FieldInfo[]> YawFields = new();

    /// <summary>
    /// Moves an entity to another copy of the same land, along with every place it remembers: where it was last
    /// tick, where it is walking to, its home. Otherwise it would try to walk the whole way around.
    /// </summary>
    public static void Move(Entity entity, Step step)
    {
        double x = entity.Pos.X, y = entity.Pos.Y, z = entity.Pos.Z;
        foreach (var holder in PartsOf(entity))
        {
            MovePlaces(holder, step, x, y, z);
            if (step.Turn) TurnYaws(holder, step.Yaw);
        }
        var saved = entity.Attributes;
        if (saved.HasAttribute("spawnX"))
        {
            double homeX = saved.GetDouble("spawnX"), homeZ = saved.GetDouble("spawnZ", z);
            var (newX, newZ) = step.To(homeX, homeZ);
            if (Math.Abs(homeX - x) < Globe.Period / 2.0 && Math.Abs(homeZ - z) < Globe.Period / 2.0)
            {
                saved.SetDouble("spawnX", newX);
                if (saved.HasAttribute("spawnZ")) saved.SetDouble("spawnZ", newZ);
            }
        }
        step.Apply(entity.Pos);
    }

    static IEnumerable<object> PartsOf(Entity entity)
    {
        yield return entity;
        foreach (var behavior in entity.SidedProperties?.Behaviors ?? new List<EntityBehavior>())
        {
            yield return behavior;
            if (behavior is not EntityBehaviorTaskAI ai) continue;
            if (ai.PathTraverser != null) yield return ai.PathTraverser;
            foreach (var task in ai.TaskManager.AllTasks) yield return task;
        }
        if (entity.World.Side == EnumAppSide.Client && entity.Properties.Client.Renderer is { } renderer) yield return renderer;
    }

    /// <summary>Turns everything that remembers which way an entity faced.</summary>
    public static void TurnYaws(Entity entity, float yaw)
    {
        foreach (var holder in PartsOf(entity)) TurnYaws(holder, yaw);
    }

    static void TurnYaws(object holder, float yaw)
    {
        foreach (var field in YawFieldsOf(holder.GetType())) field.SetValue(holder, (float)field.GetValue(holder) + yaw);
    }

    static FieldInfo[] YawFieldsOf(Type type)
    {
        lock (YawFields)
        {
            if (YawFields.TryGetValue(type, out var known)) return known;
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                fields.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(field => field.FieldType == typeof(float) && !field.IsInitOnly
                        && (field.Name.EndsWith("yaw", StringComparison.OrdinalIgnoreCase) || field.Name.Contains("Yaw>") || field.Name.EndsWith("YawServer") || field.Name == "bodyYawLerped")));
            }
            return YawFields[type] = fields.ToArray();
        }
    }

    static void MovePlaces(object holder, Step step, double x, double y, double z)
    {
        // Leaves directions and sizes alone, those are small numbers
        bool Here(double px, double py, double pz) =>
            Math.Abs(px - x) < 128 && Math.Abs(pz - z) < 128 && Math.Abs(py - y) < 128 && Math.Abs(px) + Math.Abs(py) + Math.Abs(pz) > 16;

        PositionSnapshot Snapshot(PositionSnapshot s)
        {
            if (Here(s.x, s.y, s.z)) (s.x, s.z) = step.To(s.x, s.z);
            return s;
        }

        foreach (var field in FieldsOf(holder.GetType()))
        {
            switch (field.GetValue(holder))
            {
                case Vec3d v when Here(v.X, v.Y, v.Z):
                    field.SetValue(holder, new Vec3d(step.ToX(v.X, v.Z), v.Y, step.ToZ(v.X, v.Z)));
                    break;
                case FastVec3d v when Here(v.X, v.Y, v.Z):
                    field.SetValue(holder, new FastVec3d(step.ToX(v.X, v.Z), v.Y, step.ToZ(v.X, v.Z)));
                    break;
                case BlockPos v when Here(v.X, v.Y, v.Z):
                    field.SetValue(holder, step.Block(v));
                    break;
                case EntityPos v when Here(v.X, v.Y, v.Z):
                    step.Apply(v);
                    break;
                case List<Vec3d> list:
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] is { } v && Here(v.X, v.Y, v.Z)) list[i] = new Vec3d(step.ToX(v.X, v.Z), v.Y, step.ToZ(v.X, v.Z));
                    }
                    break;
                case PositionSnapshot s:
                    field.SetValue(holder, Snapshot(s));
                    break;
                case Queue<PositionSnapshot> queue:
                    for (int i = queue.Count; i > 0; i--) queue.Enqueue(Snapshot(queue.Dequeue()));
                    break;
            }
        }
    }

    static FieldInfo[] FieldsOf(Type type)
    {
        lock (PlaceFields)
        {
            if (PlaceFields.TryGetValue(type, out var known)) return known;
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    // The position itself is moved last, everything else is compared with it
                    if (PlaceTypes.Contains(field.FieldType) && !(t == typeof(Entity) && field.Name.Contains("<Pos>"))) fields.Add(field);
                }
            }
            return PlaceFields[type] = fields.ToArray();
        }
    }

    // ---- Server ----

    /// <summary>Puts every creature and item in the copy closest to its nearest player.</summary>
    public static void Sort(ServerMain server, MirrorSystem mirror)
    {
        if (!Globe.Enabled) return;
        var players = new List<EntityPos>();
        foreach (var client in server.Clients.Values)
        {
            if (client.IsPlayingClient && client.Entityplayer != null) players.Add(client.Entityplayer.Pos);
        }
        foreach (var entity in ((IServerWorldAccessor)server).LoadedEntities.Values)
        {
            if (entity is EntityPlayer) continue;
            var step = BetterCopy(entity.Pos, players);
            if (!step.IsNone) MoveOnServer(server, mirror, entity, step);
        }
    }

    public static Step BetterCopy(EntityPos pos, List<EntityPos> players)
    {
        double Nearest(double x, double z)
        {
            double nearest = double.MaxValue;
            foreach (var player in players)
            {
                double dx = x - player.X, dy = pos.Y - player.Y, dz = z - player.Z;
                nearest = Math.Min(nearest, dx * dx + dy * dy + dz * dz);
            }
            return Math.Sqrt(nearest);
        }

        double here = Nearest(pos.X, pos.Z), best = here;
        var result = Step.None;
        foreach (var step in Globe.CopiesOf(pos.X, pos.Z))
        {
            double distance = Nearest(step.ToX(pos.X, pos.Z), step.ToZ(pos.X, pos.Z));
            if (distance >= best) continue;
            best = distance;
            result = step;
        }
        if (best > NearPlayer) return Globe.JumpOffset(pos.X, pos.Z);
        return best + Hysteresis < here ? result : Step.None;
    }

    static void MoveOnServer(ServerMain server, MirrorSystem mirror, Entity entity, Step step)
    {
        int cx = (int)entity.Pos.X / 32, cz = (int)entity.Pos.Z / 32;
        if (!mirror.BothCopiesReady(cx, cz, step)) return;
        Move(entity, step);
        server.UpdateEntityChunk(entity, server.WorldMap.ChunkIndex3D(entity.Pos));
    }

    // ---- Client ----

    static ICoreClientAPI capi;

    public static void StartClient(ICoreClientAPI api) => capi = api;

    /// <summary>Puts everything in the copy closest to this player.</summary>
    public static void SortOnClient()
    {
        var game = capi?.World as ClientMain;
        var self = game?.EntityPlayer;
        if (!Globe.Enabled || self == null) return;
        foreach (var entity in game.LoadedEntities.Values)
        {
            if (entity == self) continue;
            var step = StepTowards(entity.Pos, self.Pos, 2);
            if (step.IsNone) continue;
            Move(entity, step);
            game.UpdateEntityChunk(entity, game.WorldMap.ChunkIndex3D(entity.Pos));
        }
    }

    static void ShowNearest(Entity entity)
    {
        var self = capi?.World?.Player?.Entity;
        if (!Globe.Enabled || self == null || entity.EntityId == self.EntityId) return;
        var step = StepTowards(entity.Pos, self.Pos, 2);
        if (step.IsNone) return;
        step.Apply(entity.Pos);
        if (step.Turn && entity is EntityAgent agent) agent.BodyYawServer += step.Yaw;
    }

    // ---- Changes to the game ----

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(SeamEntities), name));
        var physics = typeof(PhysicsManager);
        harmony.Patch(Patches.Need(physics, "UpdateTrackedEntityState"), transpiler: Mine(nameof(TrackTranspiler)));
        harmony.Patch(Patches.Need(physics, "PrepareEntitySpawns"), transpiler: Mine(nameof(SpawnTranspiler)));
        harmony.Patch(Patches.Need(physics, "SendPrioritySpawn"), transpiler: Mine(nameof(PrioritySpawnTranspiler)));
        harmony.Patch(Patches.Need(typeof(ServerSystemEntitySimulation), "HandleEntityInteraction"), prefix: Mine(nameof(StepCloser)), finalizer: Mine(nameof(StepBack)));
        harmony.Patch(Patches.Need(typeof(ServerUdpNetwork), "HandleMountPosition"), prefix: Mine(nameof(MountCrossing)));

        harmony.Patch(Patches.Need(typeof(SystemNetworkProcess), "HandleSinglePacket"), transpiler: Mine(nameof(ReceiveTranspiler)));
        harmony.Patch(Patches.Need(typeof(Entity), "FromBytes", typeof(BinaryReader), typeof(bool)), postfix: Mine(nameof(AfterFromBytes)));
    }

    /// <summary>"Is this player close enough to be told about it" becomes the distance around the globe.</summary>
    static IEnumerable<CodeInstruction> TrackTranspiler(IEnumerable<CodeInstruction> code)
    {
        // The game adds up dx * dx + dz * dz + dy * dy. The first of those additions becomes the way around.
        var list = code.ToList();
        var shape = new[] { OpCodes.Dup, OpCodes.Mul, OpCodes.Ldloc_S, OpCodes.Ldloc_S, OpCodes.Mul, OpCodes.Add };
        int start = Enumerable.Range(0, list.Count - shape.Length).FirstOrDefault(i => shape.Select((op, k) => list[i + k].opcode == op).All(same => same), -1);
        if (start < 0) throw new InvalidOperationException("vsglobe: creature tracking looks different, game version not supported");
        var dz = list[start + 2];
        list.RemoveRange(start, shape.Length);
        // dx is on the stack already
        list.InsertRange(start, new[]
        {
            dz, new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Call, Patches.Need(typeof(SeamEntities), nameof(TrackDistance))),
        });
        return list;
    }

    /// <summary>Squared, from the plain differences between an entity and a player.</summary>
    public static double TrackDistance(double dx, double dz, Entity entity) =>
        Around(entity.Pos.X, entity.Pos.Z, entity.Pos.X - dx, entity.Pos.Z - dz);

    static IEnumerable<CodeInstruction> SpawnTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        Patches.Need(typeof(EntityPos), nameof(EntityPos.InRangeOf), typeof(double), typeof(double), typeof(double), typeof(float)),
        Patches.Need(typeof(SeamEntities), nameof(InRangeAround)), "creature spawning");

    static IEnumerable<CodeInstruction> PrioritySpawnTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        Patches.Need(typeof(EntityPos), nameof(EntityPos.InRangeOf), typeof(EntityPos), typeof(int)),
        Patches.Need(typeof(SeamEntities), nameof(InRangeAroundPos)), "item spawning");

    static IEnumerable<CodeInstruction> ReceiveTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        Patches.Need(typeof(Entity), nameof(Entity.OnReceivedServerPos)), Patches.Need(typeof(SeamEntities), nameof(Receive)), "creature positions");

    public static bool InRangeAround(EntityPos pos, double x, double y, double z, float squareDistance) =>
        Around(pos.X, pos.Z, x, z) + (pos.InternalY - y) * (pos.InternalY - y) <= squareDistance;

    public static bool InRangeAroundPos(EntityPos pos, EntityPos other, int squareDistance) =>
        InRangeAround(pos, other.X, other.InternalY, other.Z, squareDistance);

    public static void Receive(Entity entity, bool isTeleport)
    {
        ShowNearest(entity);
        entity.OnReceivedServerPos(isTeleport);
    }

    static void AfterFromBytes(Entity __instance, bool isSync)
    {
        if (isSync && __instance.Api is ICoreClientAPI) ShowNearest(__instance);
    }

    /// <summary>
    /// Hitting or using someone who stands in the other copy: put the player next to them while the game
    /// works out reach and direction, then back.
    /// </summary>
    static void StepCloser(Packet_Client packet, ConnectedClient client, ref Step __state)
    {
        var player = client?.Entityplayer;
        if (!Globe.Enabled || player == null || packet?.EntityInteraction == null) return;
        if (!((IServerWorldAccessor)player.World).LoadedEntities.TryGetValue(packet.EntityInteraction.EntityId, out var target)) return;
        __state = StepTowards(player.Pos, target.Pos);
        if (!__state.IsNone) __state.Apply(player.Pos);
    }

    /// <summary>The rider's game decides where a boat or horse is, so follow it over the seam.</summary>
    static void MountCrossing(Packet_EntityPosition packet, ServerPlayer player)
    {
        var mirror = MirrorSystem.Instance;
        if (mirror == null || packet == null || player?.Entity == null) return;
        var mount = player.Entity.World.GetEntityById(packet.EntityId);
        if (mount?.GetInterface<IMountable>()?.IsMountedBy(player.Entity) != true) return;
        if (packet.PositionVersion < mount.WatchedAttributes.GetInt("positionVersionNumber")) return;
        var step = Globe.CrossingBetween(mount.Pos.X, mount.Pos.Z, CollectibleNet.DeserializeDoublePrecise(packet.X), CollectibleNet.DeserializeDoublePrecise(packet.Z));
        if (!step.IsNone) MoveOnServer((ServerMain)player.Entity.World, mirror, mount, step);
    }

    static void StepBack(ConnectedClient client, Step __state)
    {
        if (!__state.IsNone) __state.Back.Apply(client.Entityplayer.Pos);
    }
}
