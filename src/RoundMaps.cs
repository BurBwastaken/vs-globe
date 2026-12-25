using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// The game first makes coarse maps of climate, forests, kinds of land and rock. These wrap them around the
/// world, so that everything built from them joins up at the seam.
/// </summary>
public class SeamClimate : ModSystem
{
    ICoreServerAPI sapi;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // After GenMaps and GenRockStrata have made their layers
    public override double ExecuteOrder() => 0.9;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        if (Globe.Enabled) api.Event.InitWorldGenerator(WrapMaps, "standard");
    }

    /// <summary>What makes the maps for the land. That is the game, unless a mod does all of it in its own way with the same names.</summary>
    object Maker()
    {
        var game = sapi.ModLoader.GetModSystem<GenMaps>();
        if (game.landformsGen != null) return game;
        foreach (var system in sapi.ModLoader.Systems)
        {
            var field = AccessTools.DeclaredField(system.GetType(), nameof(GenMaps.landformsGen));
            if (field?.GetValue(system) is not MapLayerBase) continue;
            sapi.Logger.Notification("[vsglobe] The maps for the land come from {0}. Joining those up around the globe.", system.GetType().Name);
            return system;
        }
        return game;
    }

    void WrapMaps()
    {
        var maps = Maker();
        MapLayerBase Get(string name) => (MapLayerBase)AccessTools.Field(maps.GetType(), name)?.GetValue(maps);
        void Set(string name, MapLayerBase layer) => AccessTools.Field(maps.GetType(), name)?.SetValue(maps, layer);
        int Size(string name) => (int)AccessTools.Field(maps.GetType(), name).GetValue(maps);
        if (Globe.HasClimate && Get("climateGen") is not (RoundLayer or LatitudeLayer))
        {
            var config = sapi.WorldManager.SaveGame.WorldConfiguration;
            Set("climateGen", new LatitudeLayer(Get("climateGen"), Versions.Seed(sapi),
                config.GetString("globalTemperature", "1").ToFloat(1), config.GetString("globalPrecipitation", "1").ToFloat(1), config.GetString("geologicActivity", "0.05").ToFloat(0.05f)));
        }
        // With islands that layer already gives the right climate for every copy
        if (!Globe.Islands) Set("climateGen", Wrap(Get("climateGen"), TerraGenConfig.climateMapScale, MapBlend.Colors));
        if (Globe.TerrainVersion < 2) return;
        if (Globe.HasClimate)
        {
            var spawn = GlobeClimate.SpawnPlace(sapi.WorldManager.SaveGame.WorldConfiguration);
            AccessTools.DeclaredMethod(maps.GetType(), "ForceRandomLandArea", new[] { typeof(int), typeof(int), typeof(int) })?.Invoke(maps, new object[] { spawn.X, spawn.Z, 128 });
        }

        // The game reads this map with squares as big as those of the climate map, whatever its own setting says.
        // Older worlds keep the land they were made with, which joins up too, but not at every pole.
        Set("upheavelGen", Wrap(Get("upheavelGen"), Globe.TerrainVersion >= 6 ? sapi.WorldManager.RegionSize / Size("noiseSizeUpheavel") : TerraGenConfig.geoUpheavelMapScale, MapBlend.Numbers));
        Set("oceanGen", Wrap(Get("oceanGen"), TerraGenConfig.oceanMapScale, MapBlend.Numbers));
        if (Globe.Islands && Get("oceanGen") != null && !RoundInPlace.Has(Get("oceanGen"), noOceanOnLids: true)) Set("oceanGen", new NoOceanOnLids(Get("oceanGen")));
        if (Planet.Current != null) Set("oceanGen", new PlanetOceans(Planet.Current));
        Set("forestGen", Wrap(Get("forestGen"), TerraGenConfig.forestMapScale, MapBlend.Numbers));
        Set("bushGen", Wrap(Get("bushGen"), TerraGenConfig.shrubMapScale, MapBlend.Numbers));
        Set("flowerGen", Wrap(Get("flowerGen"), TerraGenConfig.forestMapScale, MapBlend.Numbers));
        Set("beachGen", Wrap(Get("beachGen"), TerraGenConfig.beachMapScale, MapBlend.Numbers));
        // These hold which kind it is, so there is no in-between. The game itself smooths the borders.
        Set("geologicprovinceGen", Wrap(Get("geologicprovinceGen"), TerraGenConfig.geoProvMapScale, MapBlend.None));
        Set("landformsGen", Wrap(Get("landformsGen"), TerraGenConfig.landformMapScale, MapBlend.None));

        var strata = (MapLayerCustomPerlin[])AccessTools.Field(typeof(GenRockStrataNew), "strataNoises").GetValue(sapi.ModLoader.GetModSystem<GenRockStrataNew>());
        for (int i = 0; i < strata.Length; i++) strata[i] = RoundStrata.Wrap(strata[i]);

        var deposits = sapi.ModLoader.GetModSystem<GenDeposits>();
        foreach (var name in new[] { "verticalDistortTop", "verticalDistortBottom" })
        {
            var field = AccessTools.Field(typeof(GenDeposits), name);
            field.SetValue(deposits, Wrap((MapLayerBase)field.GetValue(deposits), 2, MapBlend.Numbers));
        }
        foreach (var deposit in deposits.Deposits)
        {
            deposit.OreMapLayer = Wrap(deposit.OreMapLayer, TerraGenConfig.oreMapScale, MapBlend.Colors);
            foreach (var child in deposit.ChildDeposits ?? Array.Empty<DepositVariant>())
            {
                child.OreMapLayer = Wrap(child.OreMapLayer, TerraGenConfig.oreMapScale, MapBlend.Colors);
            }
        }
    }

    static MapLayerBase Wrap(MapLayerBase layer, int scale, MapBlend blend) =>
        layer == null || layer is RoundLayer ? layer : RoundInPlace.FromAnotherMod(layer) ? RoundInPlace.Wrap(layer, scale, blend) : new RoundLayer(layer, scale, blend);
}

/// <summary>
/// Does the same as RoundLayer for the maps of other mods, but leaves the mod's own object where it is. Such a mod may look for it
/// there later, to ask it for more.
/// </summary>
public static class RoundInPlace
{
    sealed class How
    {
        public int Scale;
        public MapBlend Blend;
        public bool NoOceanOnLids;
    }

    static readonly ConditionalWeakTable<MapLayerBase, How> wrapped = new();
    [ThreadStatic] static bool asking;

    public static bool FromAnotherMod(MapLayerBase layer) => layer.GetType().Assembly is var from && from != typeof(GenMaps).Assembly && from != typeof(RoundInPlace).Assembly;

    public static bool Has(MapLayerBase layer, bool noOceanOnLids)
    {
        if (!wrapped.TryGetValue(layer, out var how)) return false;
        how.NoOceanOnLids = noOceanOnLids;
        return true;
    }

    public static MapLayerBase Wrap(MapLayerBase layer, int scale, MapBlend blend)
    {
        var type = layer.GetType();
        while (AccessTools.DeclaredMethod(type, nameof(MapLayerBase.GenLayer)) == null) type = type.BaseType;
        var method = AccessTools.DeclaredMethod(type, nameof(MapLayerBase.GenLayer));
        if (Harmony.GetPatchInfo(method)?.Owners.Contains(Patches.Id) != true) new Harmony(Patches.Id).Patch(method, prefix: new HarmonyMethod(typeof(RoundInPlace), nameof(Around)));
        wrapped.AddOrUpdate(layer, new How { Scale = scale, Blend = blend });
        return layer;
    }

    static bool Around(MapLayerBase __instance, int __0, int __1, int __2, int __3, ref int[] __result)
    {
        if (asking || !wrapped.TryGetValue(__instance, out var how)) return true;
        asking = true;
        var (input, output) = (RoundLayer.Input(__instance), RoundLayer.Output(__instance));
        try
        {
            MapLayerBase round = new RoundLayer(__instance, how.Scale, how.Blend);
            round.SetInputMap(input, output);
            if (how.NoOceanOnLids) round = new NoOceanOnLids(round);
            __result = round.GenLayer(__0, __1, __2, __3);
            // Some layers remember things about the last place they were asked for, and the mod reads those next
            __instance.SetInputMap(input, output);
            __instance.GenLayer(__0, __1, __2, __3);
        }
        finally { asking = false; }
        return false;
    }
}

/// <summary>The sea around the polar islands is made by PolarSea, so that it has the right shape.</summary>
public class NoOceanOnLids : MapLayerBase
{
    readonly MapLayerBase inner;

    public NoOceanOnLids(MapLayerBase inner) : base(0) => this.inner = inner;

    public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        var result = inner.GenLayer(xCoord, zCoord, sizeX, sizeZ);
        for (int i = 0; i < result.Length; i++)
        {
            if (Globe.LidAt((zCoord + i / sizeX) * TerraGenConfig.oceanMapScale) != 0) result[i] = 0;
        }
        return result;
    }
}

public enum MapBlend { None, Numbers, Colors }

public class RoundLayer : MapLayerBase
{
    /// <summary>In blocks: this far before the seam, the map starts turning into what lies on the other side.</summary>
    public const int Blend = 128;

    internal static readonly AccessTools.FieldRef<MapLayerBase, IntDataMap2D> Input = AccessTools.FieldRefAccess<MapLayerBase, IntDataMap2D>("inputMap");
    internal static readonly AccessTools.FieldRef<MapLayerBase, IntDataMap2D> Output = AccessTools.FieldRefAccess<MapLayerBase, IntDataMap2D>("outputMap");

    readonly MapLayerBase inner;
    readonly int scale;
    readonly MapBlend blend;

    public RoundLayer(MapLayerBase inner, int scale, MapBlend blend) : base(0)
    {
        this.inner = inner;
        this.scale = scale;
        this.blend = blend;
    }

    public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        var input = Input(this);
        var turnedInput = new System.Lazy<IntDataMap2D>(() => Turned(input));
        return Round((x, z, width, length, turned) =>
        {
            // Forests look at the climate map of the area being made. For a turned area that has to be turned too.
            inner.SetInputMap(turned ? turnedInput.Value : input, Output(this));
            return inner.GenLayer(x, z, width, length);
        }, scale, blend, xCoord, zCoord, sizeX, sizeZ);
    }

    static IntDataMap2D Turned(IntDataMap2D map)
    {
        if (map?.Data == null) return map;
        var data = (int[])map.Data.Clone();
        Array.Reverse(data);
        return new IntDataMap2D { Data = data, Size = map.Size, TopLeftPadding = map.BottomRightPadding, BottomRightPadding = map.TopLeftPadding };
    }

    /// <summary>
    /// Makes the map where it is and at every other place that shows the same land, and takes each point from the
    /// real place. The last bit before the seam fades into what lies just west of the start. At a pole each
    /// place becomes the average of itself and the place half a turn away, and that fades out further from it.
    /// </summary>
    public static int[] Round(System.Func<int, int, int, int, bool, int[]> make, int scale, MapBlend blend, int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        int west = Globe.West / scale, east = Globe.East / scale, period = Globe.Period / scale, width = Globe.HasPoles ? Globe.HomeStep(Globe.West, Globe.North - 1).X / scale : 0;
        int north = Globe.North / scale, south = Globe.South / scale, steps = Math.Max(1, Blend / scale);
        bool poles = Globe.HasPoles;
        // Kinds of land are squares with a size, numbers are points on the corners of those squares
        int corner = blend == MapBlend.None ? 1 : 0;

        var made = new Dictionary<(int, int, bool), int[]>();
        int Read(int mapX, int mapZ, bool turned, int x, int z)
        {
            int startX = mapX - (turned ? sizeX - 1 - x : x), startZ = mapZ - (turned ? sizeZ - 1 - z : z);
            if (!made.TryGetValue((startX, startZ, turned), out var map)) made[(startX, startZ, turned)] = map = make(startX, startZ, sizeX, sizeZ, turned);
            return map[(mapZ - startZ) * sizeX + mapX - startX];
        }
        int Mix(int a, int b, float t) => t <= 0 ? a : blend == MapBlend.Colors ? MixColors(a, b, t) : (int)Math.Round(a + (b - a) * t);

        // Without looking at the poles
        int Around(int mapX, int mapZ, bool turned, int x, int z)
        {
            int real = west + GameMath.Mod(mapX - west, period);
            int step = blend == MapBlend.None ? 0 : real - (east - steps);
            int here = Read(real, mapZ, turned, x, z);
            return step > 0 ? Mix(here, Read(real - period, mapZ, turned, x, z), step / (float)steps) : here;
        }

        var result = new int[sizeX * sizeZ];
        for (int z = 0; z < sizeZ; z++)
        {
            int mapZ = zCoord + z;
            bool turned = false;
            int pole = 0;
            if (poles)
            {
                pole = mapZ < (north + south) / 2 ? north : south;
                turned = mapZ < north || mapZ > south - corner;
                if (turned) mapZ = 2 * pole - corner - mapZ;
            }
            int away = Math.Abs(mapZ - pole);
            bool onLid = Globe.LidAt(mapZ * scale) != 0;
            for (int x = 0; x < sizeX; x++)
            {
                int mapX = turned ? width - corner - (xCoord + x) : xCoord + x;
                int value = onLid ? Read(mapX, mapZ, false, x, z) : Around(mapX, mapZ, turned, x, z);
                if (poles && blend != MapBlend.None && away < steps)
                {
                    value = Mix(value, Around(width - mapX, 2 * pole - mapZ, !turned, x, z), 0.5f * (1 - away / (float)steps));
                }
                result[z * sizeX + x] = value;
            }
        }
        return result;
    }

    static int MixColors(int a, int b, float t)
    {
        int result = 0;
        for (int shift = 0; shift < 24; shift += 8)
        {
            int va = (a >> shift) & 255, vb = (b >> shift) & 255;
            result |= GameMath.Clamp((int)Math.Round(va + (vb - va) * t), 0, 255) << shift;
        }
        return result;
    }
}

/// <summary>The same for how thick the rock layers are. The game wants exactly this type.</summary>
public class RoundStrata : MapLayerCustomPerlin
{
    MapLayerCustomPerlin inner;

    RoundStrata() : base(0, Array.Empty<double>(), Array.Empty<double>(), Array.Empty<double>()) { }

    public static MapLayerCustomPerlin Wrap(MapLayerCustomPerlin layer) => layer is RoundStrata ? layer : new RoundStrata { inner = layer };

    public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ) =>
        RoundLayer.Round((x, z, width, length, _) => inner.GenLayer(x, z, width, length), TerraGenConfig.rockStrataScale, MapBlend.Numbers, xCoord, zCoord, sizeX, sizeZ);
}
