using System;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Vintagestory.ServerMods;

namespace VSGlobe;

/// <summary>
/// One hot equator across the middle of the map, and ice at the top and the bottom. The game already works
/// out seasons, sun height and day length from the distance to its equator, so those follow by themselves.
/// Only for worlds made with version 0.1.7 or newer.
/// </summary>
public static class GlobeClimate
{
    static readonly Type ChunkSupply = typeof(ServerMain).Assembly.GetType("Vintagestory.Server.ServerSystemSupplyChunks", true);
    const string SpawnKey = "vsglobeSpawnSet";
    /// <summary>The game counts climate in cells this many blocks wide.</summary>
    static readonly double Cell = TerraGenConfig.climateMapScale * TerraGenConfig.climateMapSubScale;

    /// <summary>From the equator to a pole in blocks, going on as if the band didn't end.</summary>
    static int ToPole => (Globe.South - Globe.North) / 2 * (Globe.Islands ? 3 : 2) / 2;

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(GlobeClimate), name));
        harmony.Patch(Patches.Need(typeof(GenMaps), "getLatitude"), prefix: Mine(nameof(LatitudeOnLids)));
        // This river mod has its own copy of all that
        if (AccessTools.TypeByName("Watersheds.WorldGen.GenMapsReplacement.WatershedsGenMaps") is { } other && AccessTools.DeclaredMethod(other, "GetLatitude", new[] { typeof(double) }) is { } same)
        {
            harmony.Patch(same, prefix: Mine(nameof(LatitudeOnLids)));
        }
        harmony.Patch(typeof(NoiseClimateRealistic).GetConstructors()[0], postfix: Mine(nameof(OneEquator)));
        harmony.Patch(Patches.Need(ChunkSupply, "InitWorldgenAndSpawnChunks"), prefix: Mine(nameof(Starting)), postfix: Mine(nameof(SpawnWhereItSuits)));
        harmony.Patch(Patches.Need(ChunkSupply, "loadChunkAreaBlocking"), prefix: Mine(nameof(NotTheMiddle)));
    }

    /// <summary>For a new world: tell the game how far it is from the equator to the poles.</summary>
    public static void SetUpNewWorld(ITreeAttribute config)
    {
        config.SetString("worldClimate", "realistic");
        config.SetString("polarEquatorDistance", ToPole.ToString());
    }

    /// <summary>Which x the game means when it only asks for the latitude of a z. On a lid that makes a difference.</summary>
    [ThreadStatic] public static double? AskingFor;

    static bool LatitudeOnLids([HarmonyArgument(0)] double posZ, ref double __result)
    {
        if (!Globe.Islands) return true;
        double x = AskingFor ?? TimeZones.PlayerX(posZ) ?? (Globe.LidAt(posZ) != 0 ? Globe.LidWest + Globe.Lid / 2 : Globe.Width / 2);
        __result = Globe.Latitude(x, posZ);
        return false;
    }

    static void OneEquator(NoiseClimateRealistic __instance)
    {
        if (!Globe.HasClimate) return;
        Traverse.Create(__instance).Field("halfRange").SetValue(ToPole / Cell);
        Traverse.Create(__instance).Property("ZOffset").SetValue(-Globe.North / Cell);
    }

    // ---- Where the world starts ----

    /// <summary>The middle of the map is now the hot equator, so start where the chosen climate is.</summary>
    public static BlockPos SpawnPlace(ITreeAttribute config)
    {
        int temperature = config.GetString("startingClimate") switch { "hot" => 30, "warm" => 21, "cool" => -2, "icy" => -12, _ => 10 };
        double warmth = Globe.Islands ? Math.Max(0.2, config.GetString("globalTemperature", "1").ToFloat(1)) : 1;
        double latitude = Globe.OldClimate ? GameMath.Clamp(1 - Climate.DescaleTemperature(temperature) / 255.0 / warmth, 0, 0.9) : Math.Min(GlobeLook.LatitudeOf(temperature, warmth), 0.9);
        int z = (int)Globe.PlaceAt(0.5, Math.Min(latitude, Globe.Islands ? Globe.LidLatitude : 1)).Z;
        if (Planet.Current is { } planet)
        {
            var (around, where) = planet.LandNear(0.5, Math.Min(latitude, 0.55));
            var place = Globe.PlaceAt(around, where);
            return new BlockPos((int)place.X, 0, (int)place.Z, 0);
        }
        // Not in the sea around the pole
        if (Globe.Islands) z = Math.Max(z, Globe.North + (int)PolarSea.Reach + 32);
        return new BlockPos(Globe.Width / 2, 0, z, 0);
    }

    /// <summary>Set while the world starts, for the first piece of land the game asks for.</summary>
    static bool starting;
    /// <summary>Which of the places to try has land, as far as the quick look can tell.</summary>
    static int firstTry;

    static void Starting() => (starting, firstTry) = (true, 0);

    static bool StartIsKnown(SaveGame save) => save.DefaultSpawn != null || save.WorldConfiguration.GetBool(SpawnKey);

    /// <summary>
    /// The game first makes the land in the middle of the map, but on a globe nobody starts there. Making the land around the start
    /// straight away saves half of the wait.
    /// </summary>
    static void NotTheMiddle(object __instance, ref int chunkX1, ref int chunkZ1, ref int chunkX2, ref int chunkZ2, bool isStartupLoad)
    {
        if (!starting || !isStartupLoad) return;
        starting = false;
        var system = MirrorSystem.Instance;
        if (!Globe.HasClimate || system?.Server == null) return;
        try
        {
            int cx, cz;
            if (StartIsKnown(system.SaveData))
            {
                if (system.SaveData.DefaultSpawn is not { } spawn) return;
                (cx, cz) = ((int)spawn.x / 32, (int)spawn.z / 32);
            }
            else
            {
                var pos = SpawnPlace(system.SaveData.WorldConfiguration);
                var handler = (IWorldGenHandler)AccessTools.Field(ChunkSupply, "worldgenHandler").GetValue(__instance);
                if (QuickLand.For((ICoreServerAPI)system.Server.Api, handler) is { } quick)
                {
                    var worker = new QuickLand.Worker(quick);
                    for (int i = 0; i < Tries; i++)
                    {
                        if (Try(pos, i) is not { } place || !HasLand(quick, worker, place.X / 32, place.Z / 32)) continue;
                        firstTry = i;
                        break;
                    }
                }
                var first = Try(pos, firstTry);
                (cx, cz) = (first.X / 32, first.Z / 32);
            }
            int wide = chunkX2 - chunkX1, deep = chunkZ2 - chunkZ1;
            (chunkX1, chunkZ1) = (cx - wide / 2, cz - deep / 2);
            (chunkX2, chunkZ2) = (chunkX1 + wide, chunkZ1 + deep);
        }
        catch (Exception e)
        {
            system.Server.Api.Logger.Warning("[vsglobe] Starting with the middle of the map, like the game does: {0}", e.Message);
        }
    }

    static bool HasLand(QuickLand quick, QuickLand.Worker worker, int cx, int cz)
    {
        const int apart = 8, region = 16;
        var seen = new QuickLand.Surface[32 / apart * (32 / apart)];
        for (int x = cx - 1; x <= cx + 1; x++)
        {
            for (int z = cz - 1; z <= cz + 1; z++)
            {
                worker.Look(quick.At(x / region, z / region), x, z, apart, seen);
                foreach (var here in seen) if (here.Water == 0) return true;
            }
        }
        return false;
    }

    /// <summary>With a lot of water there may be no land right there. Then look further and further to all sides.</summary>
    const int Tries = 40;

    static BlockPos Try(BlockPos pos, int i)
    {
        double angle = i * 2.4, away = 150 * Math.Sqrt(i);
        int x = pos.X + (int)(Math.Cos(angle) * away), z = pos.Z + (int)(Math.Sin(angle) * away);
        return i > 0 && (Globe.LidAt(z) != 0 || Globe.TooCloseToSeam(x, z, Math.Min(200, Globe.Period / 8))) ? null : new BlockPos(x, 0, z, 0);
    }

    static void SpawnWhereItSuits(object __instance)
    {
        starting = false;
        var server = MirrorSystem.Instance?.Server;
        if (!Globe.HasClimate || server == null) return;
        var save = MirrorSystem.Instance.SaveData;
        if (StartIsKnown(save)) return;

        var pos = SpawnPlace(save.WorldConfiguration);
        BlockPos dry = null;
        for (int i = firstTry; i < Tries && dry == null; i++)
        {
            if (Try(pos, i) is not { } place) continue;
            int cx = place.X / 32, cz = place.Z / 32;
            Patches.Need(ChunkSupply, "loadChunkAreaBlocking").Invoke(__instance, new object[] { cx - 3, cz - 3, cx + 3, cz + 3, true, null });
            server.ProcessMainThreadTasks();
            dry = DryPlaceNear(server.World.BlockAccessor, place);
        }
        if (dry == null)
        {
            dry = pos;
            dry.Y = server.World.BlockAccessor.GetRainMapHeightAt(pos) + 1;
        }
        pos = dry;
        save.DefaultSpawn = new PlayerSpawnPos { x = pos.X, y = pos.Y, z = pos.Z };
        save.WorldConfiguration.SetBool(SpawnKey, true);
        server.Api.Logger.Notification("[vsglobe] The world starts at {0}, {1}", pos, Describe(pos.X, pos.Z));
    }

    /// <summary>The closest place with solid ground to stand on and nothing in the way, or null.</summary>
    static BlockPos DryPlaceNear(IBlockAccessor blocks, BlockPos middle)
    {
        BlockPos At(int x, int z)
        {
            var pos = new BlockPos(x, 0, z, 0);
            pos.Y = blocks.GetTerrainMapheightAt(pos) + 1;
            return pos;
        }
        for (int reach = 0; reach <= 80; reach += 4)
        {
            for (int dx = -reach; dx <= reach; dx += 4)
            {
                for (int dz = -reach; dz <= reach; dz += Math.Abs(dx) == reach ? 4 : 2 * reach)
                {
                    var pos = At(middle.X + dx, middle.Z + dz);
                    bool free = pos.Y < blocks.MapSizeY * (Planet.Current?.HasTrueHeights == true ? 0.93 : 0.75);
                    for (int up = 0; up < 2 && free; up++)
                    {
                        var here = pos.UpCopy(up);
                        free = blocks.GetBlock(here).CollisionBoxes is not { Length: > 0 } && !blocks.GetBlock(here, BlockLayersAccess.Fluid).IsLiquid();
                    }
                    if (free && blocks.GetBlock(pos.DownCopy()).SideSolid[BlockFacing.UP.Index]) return pos;
                }
            }
        }
        return null;
    }

    /// <summary>For example "42° north".</summary>
    public static string Describe(double x, double z)
    {
        double degrees = Globe.Latitude(x, z) * 90;
        return Math.Abs(degrees) < 0.5 ? "on the equator" : string.Format("{0:0}° {1}", Math.Abs(degrees), degrees > 0 ? "north" : "south");
    }
}

/// <summary>
/// Sets the temperature of the game's climate map by how far each place is from the equator. On small globes
/// the game would only fit one or two kinds of rainfall, so there it also makes a finer rain map.
/// </summary>
public class LatitudeLayer : MapLayerBase
{
    readonly MapLayerBase inner;
    readonly NormalizedSimplexNoise warmth, rain;
    readonly float warmthFactor, rainFactor, heatBelow;
    readonly long seed;
    readonly double radius;

    /// <summary>The one of the world that is running.</summary>
    public static LatitudeLayer Current { get; private set; }
    /// <summary>The climate of one place, the way the game's map has it. Only with islands.</summary>
    public int At(double x, double z) => OnIslands(x, z);

    public LatitudeLayer(MapLayerBase inner, long seed, float warmthFactor, float rainFactor, float heatBelow) : base(seed)
    {
        Current = this;
        this.seed = seed + 74;
        this.heatBelow = heatBelow;
        this.inner = inner;
        this.warmthFactor = warmthFactor;
        this.rainFactor = rainFactor;
        radius = Globe.Period / (2 * Math.PI);
        warmth = Patches(seed + 71, Globe.Period);
        if (Globe.Period < 4096 || Globe.Islands) rain = Patches(seed + 72, Globe.Period);
    }

    public static NormalizedSimplexNoise Patches(long seed, int around) =>
        NormalizedSimplexNoise.FromDefaultOctaves(2, 1 / GameMath.Clamp(around / 4.0, 160, 1000), 0.5, seed);

    /// <summary>Stretched, because the noise itself rarely gets near 0 or 1.</summary>
    public static double Spread(NormalizedSimplexNoise noise, double x, double y, double z) => GameMath.Clamp((noise.Noise(x, y, z) - 0.5) * 2 + 0.5, 0, 1);

    public static double CalmEdge(int lid) => Math.Min(lid / 4.0, 512);

    /// <summary>Works for every copy, because it looks at the real place. Close to the edge of a lid the noise fades, as it can't go on in the corners.</summary>
    int OnIslands(double blockX, double blockZ)
    {
        var (homeX, homeZ) = Globe.HomeStep(blockX, blockZ).To(blockX, blockZ);
        double x, y, z = homeZ, calm = Math.Min(1, Globe.DistanceToLids(homeX, homeZ) / CalmEdge(Globe.Lid));
        if (Globe.LidAt(homeZ) == 0)
        {
            double angle = homeX / radius;
            (x, y) = (Math.Cos(angle) * radius, Math.Sin(angle) * radius);
        }
        else (x, y) = (homeX, 3 * radius);
        double Fading(NormalizedSimplexNoise noise) => 0.5 + (Spread(noise, x, y, z) - 0.5) * calm;

        // The edge of a lid is a square, but the snow on the island doesn't have to be
        double latitude = Math.Abs(Globe.Latitude(homeX, homeZ));
        if (Globe.LidAt(homeZ) != 0)
        {
            var (dx, dz) = Globe.PoleOffset(homeX, homeZ);
            double square = Math.Min(1, Globe.FromPole(homeX, homeZ)), round = Math.Min(1, Math.Sqrt(dx * dx + dz * dz) * 2 / Globe.Lid);
            latitude = RoundLatitude(square, round);
        }
        double warm = Planet.Current is { IsEarth: true }
            ? (EarthClimate.Temperature(Globe.Around(homeX, homeZ), Globe.Latitude(homeX, homeZ), Fading(warmth)) + 20) * 4.25
            : GlobeLook.Scaled(latitude, Fading(warmth), Globe.OldClimate);
        int temperature = GameMath.Clamp((int)(warm * warmthFactor), 0, 255);
        // Older worlds took the wind of the northern half for the southern half too
        bool south = !Globe.OldClimate && Globe.Latitude(homeX, homeZ) < 0;
        double wet = Planet.Current == null ? Fading(rain) : Planet.Current.RainAtPlace(Globe.Around(homeX, homeZ), Planet.Current.IsEarth ? Globe.Latitude(homeX, homeZ) : south ? -latitude : latitude, Fading(rain));
        Planet.Current?.ClimateOnTheGround(homeX, homeZ, ref temperature, ref wet);
        return (temperature << 16) + (GameMath.Clamp((int)(255 * wet * rainFactor), 0, 255) << 8)
            + (int)(255 * Math.Max(calm * HeatBelow(homeX, homeZ), Planet.Current?.HeatAt(homeX, homeZ) ?? 0));
    }

    /// <summary>
    /// How volcanic it is, for lava and hot springs. As rare as in the game: it draws a number for every 512 blocks, of which only
    /// the highest count.
    /// </summary>
    double HeatBelow(double x, double z)
    {
        const int cell = 512;
        int around = Globe.LidAt(z) == 0 ? Globe.Period / cell : int.MaxValue;
        double cellX = (x - Globe.West) / cell, cellZ = z / cell;
        int firstX = (int)Math.Floor(cellX), firstZ = (int)Math.Floor(cellZ);
        double Drawn(int dx, int dz)
        {
            int number = GameMath.MurmurHash3Mod(GameMath.Mod(firstX + dx, around), (int)seed, firstZ + dz, 256);
            return heatBelow <= 0 ? 0 : Math.Pow(number / 255.0, 1 / heatBelow);
        }
        double Soft(double t) => t * t * (3 - 2 * t);
        double tx = Soft(cellX - firstX), tz = Soft(cellZ - firstZ);
        return GameMath.Lerp(GameMath.Lerp(Drawn(0, 0), Drawn(1, 0), tx), GameMath.Lerp(Drawn(0, 1), Drawn(1, 1), tx), tz);
    }

    /// <summary>How cold it is on a lid. Both numbers go from 0 at the pole to 1 at the edge.</summary>
    public static double RoundLatitude(double square, double round) => 1 - (1 - Globe.LidLatitude) * GameMath.Lerp(round, square, square);

    public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        var result = Globe.Islands ? new int[sizeX * sizeZ] : inner.GenLayer(xCoord, zCoord, sizeX, sizeZ);
        int scale = TerraGenConfig.climateMapScale;
        for (int i = 0; i < result.Length; i++)
        {
            double blockX = (xCoord + i % sizeX) * scale, z = (zCoord + i / sizeX) * scale;
            if (Globe.Islands)
            {
                result[i] = OnIslands(blockX, z);
                continue;
            }
            // Around a circle, so that it meets itself at the seam
            double angle = (xCoord + i % sizeX) * scale / radius;
            double x = Math.Cos(angle) * radius, y = Math.Sin(angle) * radius;

            double warm = GlobeLook.Scaled(Globe.Latitude(z), Spread(warmth, x, y, z), Globe.OldClimate);
            int temperature = GameMath.Clamp((int)(warm * warmthFactor), 0, 255);
            int wet = rain == null ? (result[i] >> 8) & 255 : GameMath.Clamp((int)(255 * Spread(rain, x, y, z) * rainFactor), 0, 255);
            result[i] = (temperature << 16) + (wet << 8) + (result[i] & 255);
        }
        return result;
    }
}
