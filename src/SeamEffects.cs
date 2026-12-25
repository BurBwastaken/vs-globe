using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Vintagestory.Server;

namespace VSGlobe;

/// <summary>
/// Sounds and particles from the other side of the seam. The server makes them in one copy of the land only, so
/// players who are closer to another copy get them there. Also lets temporal stability go around the globe.
/// </summary>
public static class SeamEffects
{
    const double ParticleRange = 128;
    const int StabilityBlend = 128;

    static readonly Dictionary<Type, FieldInfo[]> PlaceFields = new();
    static readonly Action<ServerMain, IParticlePropertiesProvider, IPlayer> Spawn = AccessTools.MethodDelegate<Action<ServerMain, IParticlePropertiesProvider, IPlayer>>(SpawnMethod);

    [ThreadStatic] static bool repeating, plainStability;

    static MethodInfo SpawnMethod => Patches.Need(typeof(ServerMain), "SpawnParticles", typeof(IParticlePropertiesProvider), typeof(IPlayer));

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(SeamEffects), name));
        harmony.Patch(Patches.Need(typeof(ServerMain), "PlaySoundAtExceptPlayer"), postfix: Mine(nameof(SoundAcross)));
        harmony.Patch(SpawnMethod, postfix: Mine(nameof(ParticlesAcross)));
        harmony.Patch(Patches.Need(typeof(SystemTemporalStability), "GetTemporalStability", typeof(double), typeof(double), typeof(double)), prefix: Mine(nameof(StabilityAround)));
    }

    static IEnumerable<ConnectedClient> Players(ServerMain server) =>
        server.Clients.Values.Where(client => client.IsPlayingClient && client.Entityplayer != null);

    static void SoundAcross(ServerMain __instance, AssetLocation location, double posx, double posy, double posz, int? clientId, float pitch, float range, float volume, EnumSoundType soundType)
    {
        if (!Globe.Enabled || location == null) return;
        foreach (var client in Players(__instance))
        {
            if (client.Id == clientId) continue;
            var place = client.Entityplayer.Pos;
            // The game has already played it for those who can hear it without going around
            if (place.InRangeOf(posx, posy, posz, range * range)) continue;
            var step = Globe.StepTowards(posx, posz, place.X, place.Z);
            var (x, z) = step.To(posx, posz);
            if (step.IsNone || !place.InRangeOf(x, posy, z, range * range)) continue;
            __instance.SendSound(client.Player, location, x, posy, z, pitch, range, volume, soundType);
        }
    }

    static void ParticlesAcross(ServerMain __instance, IParticlePropertiesProvider provider, IPlayer dualCallByPlayer)
    {
        if (!Globe.Enabled || repeating) return;
        // Many give the same object every time, with a new random place in it
        var pos = provider.Pos?.Clone();
        if (pos == null) return;
        var steps = new HashSet<Step>();
        foreach (var client in Players(__instance))
        {
            if (client.Player == dualCallByPlayer) continue;
            var place = client.Entityplayer.Pos;
            var step = Globe.StepTowards(pos.X, pos.Z, place.X, place.Z);
            if (!step.IsNone && place.InRangeOf(step.ToX(pos.X, pos.Z), pos.Y, step.ToZ(pos.X, pos.Z), (float)(ParticleRange * ParticleRange))) steps.Add(step);
        }
        foreach (var step in steps)
        {
            var before = MoveTo(provider, step, pos.X, pos.Z);
            repeating = true;
            try
            {
                Spawn(__instance, provider, dualCallByPlayer);
            }
            finally
            {
                repeating = false;
                foreach (var (field, value) in before) field.SetValue(provider, value);
            }
        }
    }

    /// <summary>Moves the place the particles come from. Returns what to put back, because some are used again and again.</summary>
    static List<(FieldInfo Field, object Value)> MoveTo(IParticlePropertiesProvider provider, Step step, double x, double z)
    {
        var before = new List<(FieldInfo, object)>();
        // Leaves out sizes and directions, those are small numbers
        bool Here(double px, double pz) => Math.Abs(px - x) < 64 && Math.Abs(pz - z) < 64 && px + pz > 64;
        // Some start in a box, given by its lowest corner. After a turn that is another corner.
        var box = step.Turn ? (provider as SimpleParticleProperties)?.AddPos : null;
        var turnedBox = step.Direction(box?.X ?? 0, box?.Z ?? 0);

        foreach (var field in FieldsOf(provider.GetType()))
        {
            object value = field.GetValue(provider), moved = value switch
            {
                Vec3d v when Here(v.X, v.Z) => new Vec3d(step.ToX(v.X, v.Z) + Math.Min(0, turnedBox.X), v.Y, step.ToZ(v.X, v.Z) + Math.Min(0, turnedBox.Z)),
                Vec3d v when ReferenceEquals(v, box) => new Vec3d(Math.Abs(turnedBox.X), v.Y, Math.Abs(turnedBox.Z)),
                BlockPos v when Here(v.X, v.Z) => step.Block(v),
                _ => null,
            };
            if (moved == null) continue;
            before.Add((field, value));
            field.SetValue(provider, moved);
        }
        return before;
    }

    static FieldInfo[] FieldsOf(Type type)
    {
        lock (PlaceFields)
        {
            if (PlaceFields.TryGetValue(type, out var known)) return known;
            var fields = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                fields.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(field => field.FieldType == typeof(Vec3d) || field.FieldType == typeof(BlockPos)));
            }
            return PlaceFields[type] = fields.ToArray();
        }
    }

    static bool StabilityAround(SystemTemporalStability __instance, double x, double y, double z, ref float __result)
    {
        if (!Globe.Enabled || plainStability) return true;
        plainStability = true;
        try
        {
            __result = GlobeWeather.Blended(x, z, StabilityBlend, (px, pz) => __instance.GetTemporalStability(px, y, pz));
        }
        finally
        {
            plainStability = false;
        }
        return false;
    }
}
