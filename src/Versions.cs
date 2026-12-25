using System;
using System.Collections;
using System.Linq;
using System.Linq.Expressions;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.Server;

namespace VSGlobe;

/// <summary>What is not the same in every version of the game this mod works with, so that one download fits them all.</summary>
public static class Versions
{
    static readonly System.Func<WorldChunk, IDictionary> InChunk = MakeInChunk();
    /// <summary>Since 1.23 the game finds the block entities of a chunk by number, before that by place.</summary>
    static readonly bool ByNumber = typeof(IWorldChunk).GetProperty(nameof(IWorldChunk.BlockEntities)).PropertyType.GetGenericArguments()[0] == typeof(int);

    static System.Func<WorldChunk, IDictionary> MakeInChunk()
    {
        var chunk = Expression.Parameter(typeof(WorldChunk));
        return Expression.Lambda<System.Func<WorldChunk, IDictionary>>(Expression.Convert(
            Expression.PropertyOrField(chunk, nameof(WorldChunk.BlockEntities)), typeof(IDictionary)), chunk).Compile();
    }

    static object Key(BlockPos pos) => ByNumber ? (pos.Y % 32 * 32 + pos.Z % 32) * 32 + pos.X % 32 : pos;

    public static int CountEntities(WorldChunk chunk) => InChunk(chunk).Count;
    public static BlockEntity[] AllEntities(WorldChunk chunk) => InChunk(chunk).Values.Cast<BlockEntity>().ToArray();
    public static BlockEntity EntityAt(WorldChunk chunk, BlockPos pos) => InChunk(chunk)[Key(pos)] as BlockEntity;
    public static void SetEntity(WorldChunk chunk, BlockEntity entity) => InChunk(chunk)[Key(entity.Pos)] = entity;
    public static void ClearEntities(WorldChunk chunk) => InChunk(chunk).Clear();

    public static void SetText(GuiElementEditableTextBase input, string text) =>
        AccessTools.Method(typeof(GuiElementEditableTextBase), "SetValue", new[] { typeof(string), typeof(bool) }).Invoke(input, new object[] { text, true });

    // Since 1.23 the land has a seed of its own, which players are not told
    static readonly System.Reflection.PropertyInfo LandSeed = AccessTools.Property(typeof(Vintagestory.API.Server.IWorldManagerAPI), "SeedWorldgen");
    static readonly System.Reflection.FieldInfo SavedLandSeed = AccessTools.Field(typeof(SaveGame), "SeedWorldgen");

    /// <summary>The seed the land is made from.</summary>
    public static int Seed(Vintagestory.API.Server.ICoreServerAPI api) => LandSeed == null ? api.WorldManager.Seed : (int)LandSeed.GetValue(api.WorldManager);

    /// <summary>Makes the land from another seed. True if the weather uses the same one.</summary>
    public static bool SetSeed(SaveGame save, int seed)
    {
        if (SavedLandSeed == null) save.Seed = seed;
        else SavedLandSeed.SetValue(save, seed);
        return SavedLandSeed == null;
    }

    /// <summary>The game's own way to make a map region. Since 1.23 it also says whether it was loaded, which nobody here asks.</summary>
    public static System.Func<int, int, long, ITreeAttribute, bool, ServerMapRegion> RegionMaker(object supply)
    {
        var make = Patches.Need(supply.GetType(), "GetOrCreateMapRegionNoStore");
        if (make.GetParameters().Length == 5) return make.CreateDelegate<System.Func<int, int, long, ITreeAttribute, bool, ServerMapRegion>>(supply);
        var asked = new[] { typeof(int), typeof(int), typeof(long), typeof(ITreeAttribute), typeof(bool) }.Select(Expression.Parameter).ToArray();
        var loaded = Expression.Variable(typeof(bool));
        var call = Expression.Call(Expression.Constant(supply), make, asked.Append(loaded));
        return Expression.Lambda<System.Func<int, int, long, ITreeAttribute, bool, ServerMapRegion>>(Expression.Block(new[] { loaded }, call), asked).Compile();
    }

    /// <summary>Since 1.23 the place where a building goes comes in one parcel with other things.</summary>
    public static BlockPos StartOf(object placement) => (BlockPos)(startOf ??= AccessTools.Field(placement.GetType(), "StartPos") is { } field
        ? field.GetValue : AccessTools.Property(placement.GetType(), "StartPos").GetValue)(placement);
    static System.Func<object, object> startOf;

    /// <summary>Opens a folder or page with whatever the computer uses for it.</summary>
    public static void Open(string what) => AccessTools.Method(typeof(NetUtil), "OpenUrlInBrowser", new[] { typeof(string) }).Invoke(null, new object[] { what });
}
