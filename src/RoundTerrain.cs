using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace VSGlobe;

/// <summary>
/// Makes hills and valleys run on across the seam. Before the east end, the land slowly turns into the land
/// that would naturally lie west of the west end. Towards a pole, it slowly turns into the average of the land
/// on both sides of the pole. Runs straight after the terrain shape and before rock layers.
/// </summary>
public class RoundTerrain : ModSystem
{
    const int Blend = RoundLayer.Blend;

    /// <summary>While the game shapes land for another place: how to get there. A class, so that threads see all of it.</summary>
    static volatile StrongBox<Step> place;

    ICoreServerAPI sapi;
    GenTerra terra;
    PolarSea sea;
    /// <summary>Set when another mod shapes the land.</summary>
    OtherTerrain other;
    GlobalConfig blocks;
    Action<IServerChunk[], int, int, bool> generate;
    Array columns;
    FieldInfo solidField, waterField;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // GenTerra is 0.0, GenRockStrataNew is 0.1
    public override double ExecuteOrder() => 0.05;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (!Globe.Enabled || Globe.TerrainVersion < 2) return;
        api.Event.InitWorldGenerator(() =>
        {
            blocks = GlobalConfig.GetInstance(api);
            if (LookForOthers()) return;
            terra = api.ModLoader.GetModSystem<GenTerra>();
            generate = Patches.Need(typeof(GenTerra), "generate").CreateDelegate<Action<IServerChunk[], int, int, bool>>(terra);
            FindChangedGame();
            columns = (Array)AccessTools.Field(typeof(GenTerra), "columnResults").GetValue(terra);
            var type = columns.GetType().GetElementType();
            solidField = AccessTools.Field(type, "ColumnBlockSolidities");
            waterField = AccessTools.Field(type, "WaterBlockID");
        }, "standard");
        api.Event.ChunkColumnGeneration(OnColumn, EnumWorldGenPass.Terrain, "standard");
    }

    /// <summary>Whether another mod shapes the land.</summary>
    internal bool LookForOthers()
    {
        if (blocks == null) return false;
        other = OtherTerrain.Find(sapi, OnColumn, blocks.waterBlockId);
        TallWorld.UseOwnLand(other == null);
        if (other != null) sapi.Logger.Notification("[vsglobe] The land is shaped by {0}. Joining that up around the globe.", other.Names);
        return other != null;
    }

    static double Smooth(double t) => t <= 0 ? 0 : t >= 1 ? 1 : t * t * (3 - 2 * t);

    void OnColumn(IChunkColumnGenerateRequest request)
    {
        int cx = request.ChunkX, cz = request.ChunkZ, baseX = cx * 32, baseZ = cz * 32;
        if (TallWorld.MakesLand && Planet.Current is { } tall)
        {
            MakeLand(tall, request);
            return;
        }
        if (Globe.IsCopyChunk(cx, cz)) return;
        bool nearNorth = Globe.HasPoles && baseZ < Globe.North + Blend, nearSouth = Globe.HasPoles && baseZ + 32 > Globe.South - Blend;
        bool nearPole = nearNorth || nearSouth, nearEast = Globe.LidAt(baseZ) == 0 && baseX + 32 > Globe.East - Blend, nearSea = PolarSea.Reaches(cx, cz);
        if (nearSea) sea ??= new PolarSea(Versions.Seed(sapi));
        // The other side of the pole can be near the east end while this side is not
        var over = Globe.HomeStep(baseX + 16, nearNorth ? Globe.North - 1 : Globe.South);
        bool otherNearEast = nearPole && over.X - baseX > Globe.East - Blend;
        var planet = Planet.Current;
        if (!nearPole && !nearEast && !nearSea && planet == null) return;

        int height = sapi.WorldManager.MapSizeY, seaLevel = TerraGenConfig.seaLevel;
        var map = request.Chunks[0].MapChunk;
        var here = other?.Read(request.Chunks, seaLevel) ?? ReadColumns();
        var west = nearEast ? ShapeAt(new Step(0, -Globe.Period, 0), request, map, height) : null;
        var overPole = nearPole ? ShapeAt(over, request, map, height) : null;
        var overPoleWest = otherNearEast ? ShapeAt(over with { X = over.X - Globe.Period }, request, map, height) : null;

        bool frozen = false;
        for (int i = 0; i < 1024 && !frozen && planet == null; i++)
        {
            frozen = request.Chunks[(seaLevel - 1) / 32].Data.GetFluid((seaLevel - 1) % 32 * 1024 + i) == blocks.lakeIceBlockId;
        }

        double TowardsEast(double x) => Smooth((x - (Globe.East - Blend)) / Blend);
        var parts = new List<((BitArray Solid, int Water) Column, double Weight)>();
        ushort max = 0;
        for (int column = 0; column < 1024; column++)
        {
            if (!FarSketch.IsSeen(column)) continue;
            double x = baseX + column % 32 + 0.5, z = baseZ + column / 32 + 0.5;
            double wet = !nearSea ? 0 : planet != null ? sea.Narrow(x, z) : sea.At(x, z);
            bool lid = Globe.LidAt(z) != 0;
            double pole = nearPole ? 0.5 * (1 - Smooth(Globe.DistanceToPole(z) / Blend)) : 0;
            double east = nearEast ? TowardsEast(x) : 0, otherEast = otherNearEast ? TowardsEast(over.X - x) : 0;
            if (pole > 0 || east > 0 || wet > 0 || lid || planet != null)
            {
                parts.Clear();
                parts.Add((here[column], (1 - pole) * (1 - east)));
                if (east > 0) parts.Add((west[column], (1 - pole) * east));
                if (pole > 0) parts.Add((overPole[column], pole * (1 - otherEast)));
                if (pole > 0 && otherEast > 0) parts.Add((overPoleWest[column], pole * otherEast));
                if (planet == null) Reshape(request.Chunks, column, parts, height, seaLevel, frozen || wet > 0.4, wet, lid);
                else OnPlanet(planet, x, z, map.MapRegion.ClimateMap, request.Chunks, column, parts, height, seaLevel, wet);
            }
            max = Math.Max(max, map.RainHeightMap[column]);
        }
        map.YMax = max;
    }

    /// <summary>Asks the game for the shape of the land at another place, without putting it anywhere.</summary>
    (BitArray Solid, int Water)[] ShapeAt(Step step, IChunkColumnGenerateRequest request, IMapChunk map, int height)
    {
        if (other != null) return other.ShapeAt(step, request.ChunkX, request.ChunkZ, TerraGenConfig.seaLevel);
        place = new StrongBox<Step>(step);
        try { generate(NowhereChunks(map, height / 32), request.ChunkX, request.ChunkZ, false); }
        finally { place = null; }
        return ReadColumns();
    }

    /// <summary>
    /// Optimum, a changed version of the game, keeps the shaped ground somewhere else: per thread, and as numbers of 64 bits. Null in the
    /// game itself.
    /// </summary>
    Func<(ulong[][] Solid, int[] Water)> changedGame;

    void FindChangedGame()
    {
        changedGame = null;
        if (AccessTools.DeclaredField(typeof(GenTerra), "optimumWorkspaces") is not { } spaces) return;
        var value = AccessTools.PropertyGetter(spaces.FieldType, "Value");
        FieldInfo solid = AccessTools.Field(value.ReturnType, "ColumnBlockSolidities"), water = AccessTools.Field(value.ReturnType, "WaterBlockIds");
        if (solid?.FieldType != typeof(ulong[][]) || water?.FieldType != typeof(int[])) throw new MissingFieldException("vsglobe: this version of Optimum shapes land in a way VS Globe does not know");
        changedGame = () =>
        {
            object space = value.Invoke(spaces.GetValue(terra), null);
            return ((ulong[][])solid.GetValue(space), (int[])water.GetValue(space));
        };
    }

    (BitArray Solid, int Water)[] ReadColumns()
    {
        var result = new (BitArray, int)[1024];
        if (changedGame != null)
        {
            var (solid, water) = changedGame();
            var bits = new int[solid[0].Length * 2];
            for (int i = 0; i < 1024; i++)
            {
                if (!FarSketch.IsSeen(i)) continue;
                Buffer.BlockCopy(solid[i], 0, bits, 0, bits.Length * 4);
                result[i] = (new BitArray(bits), water[i]);
            }
            return result;
        }
        for (int i = 0; i < 1024; i++)
        {
            if (!FarSketch.IsSeen(i)) continue;
            object column = columns.GetValue(i);
            result[i] = (new BitArray((BitArray)solidField.GetValue(column)), (int)waterField.GetValue(column));
        }
        return result;
    }

    static int Top(BitArray solid)
    {
        int y = solid.Length - 1;
        while (y > 1 && !solid[y]) y--;
        return y;
    }

    /// <summary>The height from the picture, with the game's own shape on top of it.</summary>
    void OnPlanet(Planet planet, double x, double z, IntDataMap2D climate, IServerChunk[] chunks, int column, List<((BitArray Solid, int Water) Column, double Weight)> parts, int height, int seaLevel, double wet)
    {
        double usual = 0;
        foreach (var part in parts) usual += Top(part.Column.Solid) * part.Weight;
        double ground = GroundAt(planet, x, z, climate, usual - seaLevel, height - seaLevel, wet, out int water, out bool frozen);
        Reshape(chunks, column, parts, height, seaLevel, frozen, 0, false, seaLevel - 1 + ground, water);
    }

    /// <summary>How high the ground of a planet is above the sea, and what the water on it is.</summary>
    double GroundAt(Planet planet, double x, double z, IntDataMap2D climate, double usual, int room, double wet, out int water, out bool frozen)
    {
        // The hills don't join up at the lids
        double calm = GameMath.Clamp((Globe.DistanceToLids(x, z) - 32) / 128, 0, 1);
        double ground = planet.Ground(x, z, usual, calm, room, out bool salt);
        ground = wet > 0 ? GameMath.Lerp(ground, -PolarSea.Depth, wet) : planet.WaterAt(x, z, room).Shape(ground);
        int size = sapi.WorldManager.RegionSize, warm = climate.GetUnpaddedColorLerped((float)GameMath.Mod(x, size) / size * climate.InnerSize, (float)GameMath.Mod(z, size) / size * climate.InnerSize) >> 16 & 255;
        frozen = Climate.GetScaledAdjustedTemperatureFloat(warm, 0) < TerraGenConfig.WaterFreezingTempOnGen;
        // Ice only lies on fresh water
        water = (salt || wet > 0.4) && !frozen ? blocks.saltWaterBlockId : blocks.waterBlockId;
        return ground;
    }

    /// <summary>
    /// All of the ground of a column, without the game's own shapes. The game looks at every block up to the top of the world for
    /// those, and in a high world that takes most of the time, while on a planet only their small hills are used.
    /// </summary>
    void MakeLand(Planet planet, IChunkColumnGenerateRequest request)
    {
        int cx = request.ChunkX, cz = request.ChunkZ, height = sapi.WorldManager.MapSizeY, seaLevel = TerraGenConfig.seaLevel;
        var chunks = request.Chunks;
        var map = chunks[0].MapChunk;
        bool copy = Globe.IsCopyChunk(cx, cz), nearSea = !copy && PolarSea.Reaches(cx, cz);
        if (nearSea) sea ??= new PolarSea(Versions.Seed(sapi));
        Span<int> top = stackalloc int[1024], water = stackalloc int[1024];
        Span<bool> frozen = stackalloc bool[1024];
        int low = height, max = seaLevel - 1;
        for (int column = 0; column < 1024; column++)
        {
            if (!FarSketch.IsSeen(column)) continue;
            double x = cx * 32 + column % 32 + 0.5, z = cz * 32 + column / 32 + 0.5;
            // What is copied from the other side takes the place of this
            double ground = copy ? 2 : GroundAt(planet, x, z, map.MapRegion.ClimateMap, 0, height - seaLevel, nearSea ? sea.Narrow(x, z) : 0, out water[column], out frozen[column]);
            top[column] = GameMath.Clamp((int)Math.Round(seaLevel - 1 + ground), 1, height - 4);
            low = Math.Min(low, top[column]);
            max = Math.Max(max, top[column]);
        }
        chunks[0].Data.SetBlockBulk(0, 32, 32, blocks.mantleBlockId);
        for (int y = 1; y <= low; y++) chunks[y / 32].Data.SetBlockBulk(y % 32 * 1024, 32, 32, blocks.defaultRockId);
        for (int cy = (low + 1) / 32; cy <= max / 32; cy++)
        {
            var data = chunks[cy].Data;
            int from = Math.Max(cy * 32, low + 1), last = cy * 32 + 31;
            for (int column = 0; column < 1024; column++)
            {
                if (top[column] == 0) continue;
                for (int y = from, end = Math.Min(top[column], last); y <= end; y++) data[y % 32 * 1024 + column] = blocks.defaultRockId;
                for (int y = Math.Max(from, top[column] + 1), end = Math.Min(seaLevel - 1, last); y <= end; y++)
                {
                    data.SetFluid(y % 32 * 1024 + column, y == seaLevel - 1 && frozen[column] && water[column] != blocks.saltWaterBlockId ? blocks.lakeIceBlockId : water[column]);
                }
            }
        }
        for (int column = 0; column < 1024; column++)
        {
            if (top[column] == 0) continue;
            map.WorldGenTerrainHeightMap[column] = (ushort)top[column];
            map.RainHeightMap[column] = (ushort)Math.Max(top[column], seaLevel - 1);
        }
        map.YMax = (ushort)max;
    }

    /// <summary>A height in between, with the overhangs of whichever counts most.</summary>
    void Reshape(IServerChunk[] chunks, int column, List<((BitArray Solid, int Water) Column, double Weight)> parts, int height, int seaLevel, bool frozen, double wet, bool lid, double? wanted = null, int water = 0)
    {
        int hereTop = Top(parts[0].Column.Solid);
        double sum = 0;
        var most = parts[0];
        foreach (var part in parts)
        {
            sum += Top(part.Column.Solid) * part.Weight;
            if (part.Weight > most.Weight) most = part;
        }
        var shape = most.Column;
        if (lid) sum = Math.Max(sum, seaLevel + 3);
        sum += (seaLevel - PolarSea.Depth - sum) * wet;
        // Ice only lies on fresh water
        if (wet > 0.4) shape.Water = blocks.waterBlockId;
        if (wanted != null) (sum, shape.Water) = (wanted.Value, water);
        int target = Math.Min(height - 4, (int)Math.Round(sum)), moved = target - Top(shape.Solid);
        int ground = 1;
        for (int y = 1; y <= Math.Max(Math.Max(hereTop, target), seaLevel); y++)
        {
            int from = y - moved;
            bool solid = y < height - 1 && (from < 1 || from < height && shape.Solid[from]);
            var data = chunks[y / 32].Data;
            int index = y % 32 * 1024 + column;
            if (solid)
            {
                data[index] = blocks.defaultRockId;
                data.SetFluid(index, 0);
                ground = y;
                continue;
            }
            data[index] = 0;
            data.SetFluid(index, y >= seaLevel ? 0 : y == seaLevel - 1 && frozen && shape.Water != blocks.saltWaterBlockId ? blocks.lakeIceBlockId : shape.Water);
        }
        var map = chunks[0].MapChunk;
        map.WorldGenTerrainHeightMap[column] = (ushort)ground;
        map.RainHeightMap[column] = (ushort)Math.Max(ground, seaLevel - 1);
    }

    // ---- Chunks that throw away what is put in them ----

    static IServerChunk[] NowhereChunks(IMapChunk map, int count)
    {
        var mapChunk = DispatchProxy.Create<IMapChunk, NowhereMap>();
        ((NowhereMap)(object)mapChunk).Region = map.MapRegion;
        var chunk = DispatchProxy.Create<IServerChunk, NowhereChunk>();
        ((NowhereChunk)(object)chunk).Map = mapChunk;
        return Enumerable.Repeat(chunk, count).ToArray();
    }

    public class NowhereMap : DispatchProxy
    {
        public IMapRegion Region;
        readonly ushort[] rain = new ushort[1024], ground = new ushort[1024];

        protected override object Invoke(MethodInfo method, object[] args) => method.Name switch
        {
            "get_MapRegion" => Region,
            "get_RainHeightMap" => rain,
            "get_WorldGenTerrainHeightMap" => ground,
            "set_YMax" => null,
            _ => throw new NotSupportedException("vsglobe: terrain asked for " + method.Name),
        };
    }

    public class NowhereChunk : DispatchProxy
    {
        public IMapChunk Map;
        readonly NowhereBlocks blocks = new();

        protected override object Invoke(MethodInfo method, object[] args) => method.Name switch
        {
            "get_MapChunk" => Map,
            "get_Data" => blocks,
            _ => throw new NotSupportedException("vsglobe: terrain asked for " + method.Name),
        };
    }

    class NowhereBlocks : IChunkBlocks
    {
        public int this[int index3d] { get => 0; set { } }
        public int Length => 32768;
        public void ClearBlocks() { }
        public void ClearBlocksAndPrepare() { }
        public void SetBlockBulk(int index3d, int lenX, int lenZ, int value) { }
        public void SetBlockUnsafe(int index3d, int value) { }
        public void SetBlockAir(int index3d) { }
        public void SetFluid(int index3d, int value) { }
        public int GetBlockId(int index3d, int layer) => 0;
        public int GetFluid(int index3d) => 0;
        public int GetBlockIdUnsafe(int index3d) => 0;
        public void TakeBulkReadLock() { }
        public void ReleaseBulkReadLock() { }
        public bool ContainsBlock(int blockId) => false;
        public void FuzzyListBlockIds(List<int> reusableList) { }
    }

    // ---- Change to the game: shape land for another place ----

    // Only used for ways around the globe and over a folded pole, where x and z don't trade places
    public static int PlaceX(int x) => place is { } there ? there.Value.BlockX(x, 0) : x;
    public static int PlaceZ(int z) => place is { } there ? there.Value.BlockZ(0, z) : z;

    /// <summary>In the part that shapes one column, "chunkX * 32 + x" and "chunkZ * 32 + z" are the place.</summary>
    public static IEnumerable<CodeInstruction> ColumnTranspiler(IEnumerable<CodeInstruction> code)
    {
        var list = code.ToList();
        foreach (var (field, method) in new[] { ("chunkX", nameof(PlaceX)), ("chunkZ", nameof(PlaceZ)) })
        {
            int at = list.FindIndex(i => i.opcode == OpCodes.Ldfld && i.operand is FieldInfo info && info.Name == field);
            if (at < 0 || list[at + 2].opcode != OpCodes.Mul || list[at + 4].opcode != OpCodes.Add)
            {
                throw new InvalidOperationException("vsglobe: terrain shaping looks different, game version not supported");
            }
            list.Insert(at + 5, new CodeInstruction(OpCodes.Call, Patches.Need(typeof(RoundTerrain), method)));
        }
        return list;
    }

    public static MethodInfo ColumnMethod() => typeof(GenTerra).GetNestedTypes(BindingFlags.NonPublic)
        .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        .FirstOrDefault(m => m.Name.StartsWith("<generate>") && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(int)) ?? throw new MissingMethodException("vsglobe: GenTerra.generate column");
}

/// <summary>
/// River Atlas changes how the game shapes land only when all world generators get ready, after RoundTerrain has looked for such mods.
/// So look again. Only with that mod: with others it could change the land of worlds that already exist.
/// </summary>
public class LateTerrain : ModSystem
{
    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // River Atlas is 0.99
    public override double ExecuteOrder() => 2;

    public override void StartServerSide(ICoreServerAPI api)
    {
        if (!Globe.Enabled || !api.ModLoader.IsModEnabled("riveratlas")) return;
        api.Event.InitWorldGenerator(() => api.ModLoader.GetModSystem<RoundTerrain>().LookForOthers(), "standard");
    }
}
