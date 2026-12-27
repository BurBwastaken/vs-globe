using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// Caves run on through the seam. Buildings, dungeons and ponds near it are left out, because half of them
/// would be missing. Claimed land counts on both sides.
/// </summary>
public static class RoundWorldGen
{
    static readonly AccessTools.FieldRef<GenPartial, LCGRandom> GameRand = AccessTools.FieldRefAccess<GenPartial, LCGRandom>("chunkRand");
    /// <summary>Optimum, a changed version of the game, has one of these for each thread.</summary>
    static readonly FieldInfo ThreadRand = AccessTools.DeclaredField(typeof(GenPartial), "chunkRandThreadLocal");

    static void InitRand(GenPartial cave, int x, int z)
    {
        GameRand(cave)?.InitPositionSeed(x, z);
        if (ThreadRand?.GetValue(cave) is ThreadLocal<LCGRandom> own) own.Value.InitPositionSeed(x, z);
    }

    static readonly ConditionalWeakTable<WorldGenStructure, object> Sizes = new();

    static bool NewTerrain => Globe.Enabled && Globe.TerrainVersion >= 2;

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(RoundWorldGen), name));
        harmony.Patch(RoundTerrain.ColumnMethod(), transpiler: new HarmonyMethod(typeof(RoundTerrain), nameof(RoundTerrain.ColumnTranspiler)));
        harmony.Patch(Patches.Need(typeof(GenCaves), "GeneratePartial"), prefix: Mine(nameof(CaveStartHere)), transpiler: Mine(nameof(SameCaveTranspiler)), finalizer: Mine(nameof(CaveEnd)));
        harmony.Patch(Patches.Need(typeof(GenCaves), "SetBlocks"), prefix: Mine(nameof(CarveTurned)));
        harmony.Patch(Patches.Need(typeof(GenDeposits), "GeneratePartial"), prefix: Mine(nameof(PatchStartHere)), transpiler: Mine(nameof(SameCaveTranspiler)));
        harmony.Patch(Patches.Need(typeof(GenStoryStructures), "TryAddStoryLocation"), postfix: Mine(nameof(KeepStoryOffSeam)));
        StoryGround.Apply(harmony);
        DryVolcanoes.Patch(harmony);
        BiomeMods.Patch(harmony);
        harmony.Patch(Patches.Need(typeof(GenCaves), "OnMapChunkGen"), postfix: Mine(nameof(SmoothCaveHeights)));
        var building = Patches.Need(typeof(WorldGenStructure), "TryGenerate");
        harmony.Patch(building, prefix: Mine(building.GetParameters().Any(p => p.Name == "startPos") ? nameof(NoHalfBuildings) : nameof(NoHalfBuildingsParcel)));
        harmony.Patch(Patches.Need(typeof(WorldGenVillage), "TryGenerate"), prefix: Mine(nameof(NoHalfVillages)));
        harmony.Patch(Patches.Need(typeof(DungeonGenerator), "TryPregenerateTiledDungeon"), prefix: Mine(nameof(NoDungeonAtTheEdge)), postfix: Mine(nameof(NoHalfDungeons)));
        harmony.Patch(Patches.Need(typeof(GenPonds), "TryPlacePondAt"), prefix: Mine(nameof(NoHalfPonds)));
        harmony.Patch(Patches.Need(typeof(WorldMap), "Get", typeof(BlockPos)), postfix: Mine(nameof(ClaimsOnBothSides)));
        harmony.Patch(Patches.Need(typeof(WorldMap), "GetBlockingLandClaimant"), postfix: Mine(nameof(ClaimantOnBothSides)));
    }

    // ---- Caves and ore ----

    // A cave is drawn by every chunk it might reach, starting from the chunk it begins in. Chunks past the
    // seam begin the same caves as the real ones, so a cave going out on one side comes in on the other.
    // Patches of ore, clay and cracked rock work the same way.

    /// <summary>Nothing goes from the band to a lid under the sea between them: the other copy would not have it.</summary>
    static bool OtherPart(int chunkX, int chunkZ, int dx, int dz)
    {
        if (!Globe.Islands) return false;
        int lid = Globe.LidAt(chunkZ * 32), beginX = (chunkX + dx) * 32 + 16, beginZ = (chunkZ + dz) * 32 + 16;
        return lid == 0 ? beginZ < Globe.North || beginZ >= Globe.South : Globe.LidAt(beginZ) != lid || Globe.FromPole(beginX, beginZ) > 1;
    }

    static bool CaveStartHere(GenPartial __instance, int chunkX, int chunkZ, ref int __3, ref int __4)
    {
        if (OtherPart(chunkX, chunkZ, __3, __4)) return false;
        CaveStart(__instance, chunkX, chunkZ, ref __3, ref __4);
        return true;
    }

    static bool PatchStartHere(GenPartial __instance, int chunkX, int chunkZ, int __3, int __4)
    {
        if (OtherPart(chunkX, chunkZ, __3, __4)) return false;
        SameCave(__instance, chunkX, chunkZ, __3, __4);
        return true;
    }

    static void SameCave(GenPartial __instance, int chunkX, int chunkZ, int __3, int __4)
    {
        if (!NewTerrain) return;
        int real = Globe.LidAt(chunkZ * 32) != 0 ? chunkX + __3 : RealChunk(chunkX + __3);
        if (real != chunkX + __3) InitRand(__instance, real, chunkZ + __4);
    }

    static IEnumerable<CodeInstruction> SameCaveTranspiler(IEnumerable<CodeInstruction> code) => Patches.Swap(code,
        Patches.Need(typeof(LCGRandom), nameof(LCGRandom.InitPositionSeed), typeof(int), typeof(int)),
        Patches.Need(typeof(RoundWorldGen), nameof(InitCave)), "caves");

    public static void InitCave(LCGRandom random, int chunkX, int chunkZ)
    {
        if (turnedCave is { } home) random.InitPositionSeed(home.X, home.Z);
        else random.InitPositionSeed(NewTerrain && Globe.LidAt(chunkZ * 32) == 0 ? RealChunk(chunkX) : chunkX, chunkZ);
    }

    /// <summary>The chunk where the cave that is being drawn really begins, when that is over a pole.</summary>
    [ThreadStatic] static (int X, int Z)? turnedCave;

    // A cave that begins past a pole is one from the other side. It is drawn the way that side sees it, so away
    // from the pole instead of towards it, and every bit that gets dug is turned half around.
    static void CaveStart(GenPartial __instance, int chunkX, int chunkZ, ref int __3, ref int __4)
    {
        int beginZ = (chunkZ + __4) * 32;
        if (!NewTerrain || !Globe.HasPoles || beginZ >= Globe.North && beginZ < Globe.South || chunkZ * 32 < Globe.North || chunkZ * 32 >= Globe.South)
        {
            SameCave(__instance, chunkX, chunkZ, __3, __4);
            return;
        }
        var step = Globe.HomeStep((chunkX + __3) * 32 + 16, beginZ + 16);
        var home = (X: step.ChunkX(chunkX + __3, chunkZ + __4), Z: step.ChunkZ(chunkX + __3, chunkZ + __4));
        turnedCave = home;
        InitRand(__instance, home.X, home.Z);
        (__3, __4) = (-__3, -__4);
    }

    static void CaveEnd() => turnedCave = null;

    static bool CarveTurned(ref double centerX, ref double centerZ, float horRadius, int chunkX, int chunkZ, ref bool __result)
    {
        if (turnedCave != null) (centerX, centerZ) = (31 - centerX, 31 - centerZ);
        // The floor of the sea around a lid stays whole
        if (!Globe.Islands || Globe.DistanceToLids(chunkX * 32 + centerX, chunkZ * 32 + centerZ) > horRadius + 20) return true;
        return __result = false;
    }

    static int RealChunk(int cx)
    {
        int west = Globe.West / 32;
        return west + GameMath.Mod(cx - west, Globe.Period / 32);
    }

    /// <summary>Caves are squeezed up and down by a map that doesn't wrap, so fade that out near the seam.</summary>
    static void SmoothCaveHeights(IMapChunk mapChunk, int chunkX, int chunkZ)
    {
        if (!NewTerrain || mapChunk.CaveHeightDistort == null || Globe.DistanceToSeam(chunkX * 32 + 16, chunkZ * 32 + 16) > 64) return;
        for (int i = 0; i < 1024; i++)
        {
            double t = GameMath.Clamp(Globe.DistanceToSeam(chunkX * 32 + i % 32 + 0.5, chunkZ * 32 + i / 32 + 0.5) / 48, 0, 1);
            mapChunk.CaveHeightDistort[i] = (byte)(127 + (mapChunk.CaveHeightDistort[i] - 127) * t);
        }
    }

    // ---- Things that would be cut in half ----

    static bool NoHalfBuildings(WorldGenStructure __instance, BlockPos startPos, ref bool __result)
    {
        if (!Globe.Enabled || !Globe.TooCloseToSeam(startPos.X, startPos.Z, SizeOf(__instance) + 1)) return true;
        return __result = false;
    }

    static bool NoHalfBuildingsParcel(WorldGenStructure __instance, object __0, ref bool __result) => NoHalfBuildings(__instance, Versions.StartOf(__0), ref __result);

    static int SizeOf(WorldGenStructure structure) => (int)Sizes.GetValue(structure, s =>
    {
        var schematics = (BlockSchematicStructure[][])AccessTools.Field(typeof(WorldGenStructure), "schematicDatas").GetValue(s);
        return schematics.SelectMany(rotations => rotations).Max(one => Math.Max(one.SizeX, one.SizeZ));
    });

    /// <summary>
    /// Story places flatten the land and change the climate far around them, and the game may put them past
    /// the edge. Bring them onto the globe with room to spare, or leave them out if the globe is too small.
    /// </summary>
    static void KeepStoryOffSeam(GenStoryStructures __instance, WorldGenStoryStructure storyStructure, ICoreServerAPI ___api)
    {
        if (!NewTerrain) return;
        var places = __instance.Structures;
        var place = places.Get(storyStructure.Code);
        if (place == null) return;

        int radius = Math.Max(place.LandformRadius, place.GenerationRadius);
        int margin = radius + 400, room = Globe.Period - 2 * margin, first = Globe.West + margin;
        int middle = (Globe.West + Globe.East) / 2;
        int z = place.CenterPos.Z;
        // The same for the poles. Other maps end where the game says they end.
        if (Globe.HasPoles || Globe.Islands)
        {
            int zRoom = Globe.South - Globe.North - 2 * margin;
            if (zRoom > 0) z = Globe.North + margin + GameMath.Mod(z - Globe.North - margin, zRoom);
            else room = 0;
        }
        if (room > 0)
        {
            if (Planet.Current is { } planet && BestPlace(planet) is { } best)
            {
                MoveStory(place, best.X, best.Z);
                return;
            }
            int start = GameMath.Mod(place.CenterPos.X - first, room);
            for (int step = 0; step < room; step += 64)
            {
                int x = first + (start + step) % room;
                if (!Free(x, z, 0)) continue;
                MoveStory(place, x, z);
                return;
            }
        }
        // Far off the map: the game then never builds it
        MoveStory(place, place.CenterPos.X, -100000);

        bool Free(int x, int z, int more)
        {
            bool Overlaps(int otherX, int otherZ, int otherRadius) => Math.Abs(otherX - x) < otherRadius + radius + more && Math.Abs(otherZ - z) < otherRadius + radius + more;
            return !Overlaps(middle, middle, 150) && !places.Any(p => p.Key != storyStructure.Code && Overlaps(p.Value.CenterPos.X, p.Value.CenterPos.Z, Math.Max(p.Value.LandformRadius, p.Value.GenerationRadius)));
        }

        // On a planet with its own heights the game's place can be in the sea or in the mountains. Look for better land around it
        (int X, int Z)? BestPlace(Planet planet)
        {
            int height = ___api.WorldManager.MapSizeY - TerraGenConfig.seaLevel, fromX = first + GameMath.Mod(place.CenterPos.X - first, room);
            int north = Globe.North + margin, south = Globe.South - margin;
            double least = double.MaxValue;
            (int, int)? best = null;
            for (int dz = -15; dz <= 15; dz++)
            {
                for (int dx = -15; dx <= 15; dx++)
                {
                    int x = fromX + dx * 160, z2 = z + dz * 160;
                    double cost = Math.Sqrt(dx * dx + dz * dz) * 0.6;
                    if (cost >= least || x < first || x >= first + room || (Globe.HasPoles || Globe.Islands) && (z2 < north || z2 >= south) || !Free(x, z2, StoryGround.Fade)) continue;
                    cost += StoryGround.Cost(planet, x, z2, radius, height);
                    if (cost < least) (least, best) = (cost, (x, z2));
                }
            }
            return best;
        }
    }

    static void MoveStory(StoryStructureLocation place, int x, int z)
    {
        int dx = x - place.CenterPos.X, dz = z - place.CenterPos.Z;
        place.CenterPos = place.CenterPos.AddCopy(dx, 0, dz);
        place.Location = place.Location.OffsetCopy(dx, 0, dz);
    }

    static bool NoHalfVillages(BlockPos pos, ref bool __result)
    {
        if (!Globe.Enabled || !Globe.TooCloseToSeam(pos.X, pos.Z, 64)) return true;
        return __result = false;
    }

    /// <summary>These would never fit, and the game tries very many times, with a line in the log for each.</summary>
    static bool NoDungeonAtTheEdge(BlockPos startPos, ref DungeonPlaceTask __result, ref Vec3i ___mapsize)
    {
        const int room = 64;
        // The game asks for the size of the map before a new world has its own, so on a big globe it thinks that most of it is outside
        int length = Globe.MapLength(Globe.Width, Globe.Length, Globe.Strip);
        if (Globe.Enabled && (___mapsize.X != Globe.Width || ___mapsize.Z != length)) ___mapsize = new Vec3i(Globe.Width, ___mapsize.Y, length);
        if (!Globe.Enabled || !Globe.TooCloseToSeam(startPos.X, startPos.Z, room) && startPos.X >= room && startPos.Z >= room
            && startPos.X < Globe.Width - room && startPos.Z < Globe.MapLength(Globe.Width, Globe.Length, Globe.Strip) - room) return true;
        __result = null;
        return false;
    }

    static void NoHalfDungeons(ref DungeonPlaceTask __result)
    {
        var area = __result?.DungeonBoundaries;
        if (!Globe.Enabled || area == null) return;
        if (Globe.TooCloseToSeam(area.MinX, area.MinZ, 2) || Globe.TooCloseToSeam(area.MaxX, area.MaxZ, 2)) __result = null;
    }

    static bool NoHalfPonds(int dx, int dz, int chunkX, int chunkZ) => !Globe.Enabled || !Globe.TooCloseToSeam(chunkX * 32 + dx, chunkZ * 32 + dz, 24);

    // ---- Claims ----

    [ThreadStatic] static bool lookingAcross;

    static IEnumerable<BlockPos> OtherSides(BlockPos pos) => !Globe.Enabled || lookingAcross || pos == null
        ? Enumerable.Empty<BlockPos>()
        : Globe.Copies(pos.X, pos.Z).Select(step => step.Block(pos));

    static void ClaimsOnBothSides(WorldMap __instance, BlockPos pos, ref LandClaim[] __result)
    {
        foreach (var other in OtherSides(pos))
        {
            lookingAcross = true;
            try
            {
                var more = __instance.Get(other);
                if (more is { Length: > 0 }) __result = __result == null ? more : __result.Union(more).ToArray();
            }
            finally { lookingAcross = false; }
        }
    }

    static void ClaimantOnBothSides(WorldMap __instance, IPlayer forPlayer, BlockPos pos, EnumBlockAccessFlags accessFlag, ref LandClaim __result)
    {
        foreach (var other in OtherSides(pos))
        {
            if (__result != null) return;
            lookingAcross = true;
            try { __result = __instance.GetBlockingLandClaimant(forPlayer, other, accessFlag); }
            finally { lookingAcross = false; }
        }
    }
}
