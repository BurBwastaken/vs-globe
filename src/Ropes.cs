using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// Ropes over a border. The game holds a rope at two places on the map and tears it when they are too far apart. When you cross with
/// an animal on a rope, one end is suddenly on the other side of the map. So a rope always lies on one side, and an end that is
/// tied to something on another side uses the copy of that place next to the rope.
/// </summary>
public static class Ropes
{
    /// <summary>Ropes are at most about ten blocks long, and copies are hundreds of blocks away.</summary>
    const double Near = 64;

    static readonly AccessTools.FieldRef<ClothSystem, ICoreAPI> Api = AccessTools.FieldRefAccess<ClothSystem, ICoreAPI>("api");
    static readonly AccessTools.FieldRef<ClothSystem, List<PointList>> Lines = AccessTools.FieldRefAccess<ClothSystem, List<PointList>>("Points2d");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(Patches.Need(typeof(ClothSystem), nameof(ClothSystem.updateFixedStep)), prefix: Mine(nameof(KeepTogether)));
        harmony.Patch(Patches.Need(typeof(ClothPoint), nameof(ClothPoint.update)), prefix: Mine(nameof(PullFromHere)), postfix: Mine(nameof(HoldHere)));
        harmony.Patch(Patches.Need(typeof(ClothManager), nameof(ClothManager.GetClothSystemAttachedToBlock)), postfix: Mine(nameof(TiedToCopy)));
        harmony.Patch(Patches.Need(typeof(ItemRope), nameof(ItemRope.OnHeldInteractStart)), prefix: Mine(nameof(UntieCopy)));
    }

    static HarmonyMethod Mine(string name) => new(AccessTools.Method(typeof(Ropes), name));

    /// <summary>How to get from a place to its copy closest to another place. None if it is close already, or no copy is.</summary>
    static Step Closest(Vec3d place, double toX, double toZ)
    {
        double Far(double x, double z) => Math.Max(Math.Abs(x - toX), Math.Abs(z - toZ));
        double best = Far(place.X, place.Z);
        var result = Step.None;
        if (best <= Near) return result;
        best -= Near;
        foreach (var step in Globe.CopiesOf(place.X, place.Z))
        {
            double far = Far(step.ToX(place.X, place.Z), step.ToZ(place.X, place.Z));
            if (far >= best) continue;
            (best, result) = (far, step);
        }
        return result;
    }

    /// <summary>A point in the middle, which always is where the rope lies.</summary>
    static ClothPoint Middle(ClothSystem rope, ClothPoint not = null)
    {
        var lines = Lines(rope);
        var points = lines[lines.Count / 2].Points;
        var middle = points[points.Count / 2];
        return middle != not ? middle : points[0] != not ? points[0] : points[^1];
    }

    static void KeepTogether(ClothSystem __instance)
    {
        if (!Globe.Enabled || Lines(__instance) is not { Count: > 0 } lines || lines[0].Points.Count < 2) return;
        var (first, last, middle) = (__instance.FirstPoint, __instance.LastPoint, Middle(__instance));
        var api = Api(__instance);

        // Along with the creature that holds it. Otherwise to the side of the player who looks at it
        var step = Step.None;
        var holder = (first.PinnedToEntity ?? last.PinnedToEntity)?.Pos;
        if (holder != null) step = Closest(holder.XYZ, middle.Pos.X, middle.Pos.Z).Back;
        else if ((api as ICoreClientAPI)?.World.Player?.Entity?.Pos is { } player) step = Closest(middle.Pos, player.X, player.Z);
        if (!step.IsNone) __instance.WalkPoints(point =>
        {
            step.Apply(point.Pos);
            Turn(step, point.Velocity);
            Turn(step, point.Tension);
        });

        foreach (var end in __instance.Ends)
        {
            if (end.PinnedToBlockPos is not { } block) continue;
            // The real land is always there, a copy may not be when somebody comes back later
            var home = api.Side == EnumAppSide.Server ? Globe.HomeStep(block.X + 0.5, block.Z + 0.5) : Step.None;
            if (!home.IsNone) end.PinTo(home.Block(block), end.pinnedToOffset);
            Closest(end.Pos, middle.Pos.X, middle.Pos.Z).Apply(end.Pos);
        }
    }

    static void Turn(Step step, Vec3f way)
    {
        if (!step.Turn) return;
        var (x, z) = step.Direction(way.X, way.Z);
        (way.X, way.Z) = ((float)x, (float)z);
    }

    /// <summary>Whoever holds this end may be on a side that is turned, so pull them the way it is over there.</summary>
    static void PullFromHere(ClothPoint __instance, ClothSystem ___cs, out Step __state)
    {
        __state = Step.None;
        if (!Globe.Enabled || ___cs == null || __instance.PinnedToEntity is not { } holder) return;
        var other = Middle(___cs, __instance);
        __state = Closest(holder.Pos.XYZ, other.Pos.X, other.Pos.Z);
        if (!__state.Turn) return;
        var way = __instance.TensionDirection;
        (way.X, way.Z) = __state.Back.Direction(way.X, way.Z);
    }

    static void HoldHere(ClothPoint __instance, Step __state)
    {
        if (!__state.IsNone && __instance.PinnedToEntity != null) __state.Apply(__instance.Pos);
    }

    // ---- Finding the rope of a post on the other side ----

    [ThreadStatic] static bool looking;

    static void TiedToCopy(ClothManager __instance, BlockPos pos, ref ClothSystem __result)
    {
        if (__result != null || looking || !Globe.Enabled || pos == null) return;
        looking = true;
        try
        {
            foreach (var step in Globe.Copies(pos.X, pos.Z))
            {
                __result = __instance.GetClothSystemAttachedToBlock(step.Block(pos));
                if (__result != null) return;
            }
        }
        finally
        {
            looking = false;
        }
    }

    /// <summary>With the rope in hand you untie it from the post it is tied to, whichever copy of the post you point at.</summary>
    static void UntieCopy(ItemSlot slot, EntityAgent byEntity, ref BlockSelection blockSel)
    {
        int id = slot?.Itemstack?.Attributes.GetInt("clothId") ?? 0;
        if (!Globe.Enabled || id == 0 || blockSel == null) return;
        var rope = byEntity.World.Api.ModLoader.GetModSystem<ClothManager>().GetClothSystem(id);
        if (rope == null) return;
        foreach (var step in Globe.Copies(blockSel.Position.X, blockSel.Position.Z))
        {
            var copy = step.Block(blockSel.Position);
            if (!copy.Equals(rope.FirstPoint.PinnedToBlockPos) && !copy.Equals(rope.LastPoint.PinnedToBlockPos)) continue;
            blockSel = blockSel.Clone();
            blockSel.Position = copy;
            return;
        }
    }
}
