using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace VSGlobe;

/// <summary>The compass, the sextant, the ship's clock and the globe for in your house.</summary>
public class ExplorerTools : ModSystem
{
    InstrumentView view;

    public override void Start(ICoreAPI api)
    {
        api.RegisterItemClass("VsglobeCompass", typeof(ItemCompass));
        api.RegisterItemClass("VsglobeSextant", typeof(ItemSextant));
        api.RegisterItemClass("VsglobeChronometer", typeof(ItemChronometer));
        api.RegisterBlockClass("VsglobePlanetGlobe", typeof(BlockPlanetGlobe));
        api.RegisterBlockEntityClass("VsglobePlanetGlobe", typeof(BlockEntityPlanetGlobe));
    }

    public override void StartClientSide(ICoreClientAPI api)
    {
        view = new InstrumentView(api);
        api.Event.RegisterRenderer(view, EnumRenderStage.Ortho, "vsglobe-instruments");
        PlanetBall.StartClient(api);
    }

    public override void Dispose()
    {
        view?.Dispose();
        view = null;
        PlanetBall.Stop();
    }
}

/// <summary>Something that shows a dial on the screen while you hold it.</summary>
public abstract class Instrument : Item
{
}

public class ItemCompass : Instrument
{
}

public class ItemChronometer : Instrument
{
}

/// <summary>Tells how far north or south you are, from how high the sun or the stars are.</summary>
public class ItemSextant : Instrument
{
    /// <summary>How long it takes to measure, in seconds.</summary>
    public const float Takes = 1.6f;
    /// <summary>How well you have to aim at the sun: the cosine of about 14 degrees.</summary>
    const double Aimed = 0.97;

    public override void OnHeldInteractStart(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, bool firstEvent, ref EnumHandHandling handling)
    {
        base.OnHeldInteractStart(slot, byEntity, blockSel, entitySel, firstEvent, ref handling);
        // With shift you can put it down, like other things
        if (handling != EnumHandHandling.NotHandled || !firstEvent || byEntity.Controls.ShiftKey) return;
        handling = EnumHandHandling.PreventDefault;
        if (api is ICoreClientAPI capi && IsMe(capi, byEntity) && Problem(capi, byEntity) is { } problem) capi.TriggerIngameError(this, "vsglobe-sextant", problem);
    }

    public override bool OnHeldInteractStep(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel)
    {
        if (api is not ICoreClientAPI capi || !IsMe(capi, byEntity)) return true;
        if (Problem(capi, byEntity) != null)
        {
            InstrumentView.Measuring = 0;
            return false;
        }
        InstrumentView.Measuring = Math.Min(1, secondsUsed / Takes);
        return secondsUsed < Takes;
    }

    public override void OnHeldInteractStop(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel)
    {
        if (api is not ICoreClientAPI capi || !IsMe(capi, byEntity)) return;
        InstrumentView.Measuring = 0;
        if (secondsUsed >= Takes - 0.05f && Problem(capi, byEntity) == null) InstrumentView.Measured = Navigation.Latitude(capi, byEntity.Pos.X, byEntity.Pos.Z);
    }

    public override bool OnHeldInteractCancel(float secondsUsed, ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, EntitySelection entitySel, EnumItemUseCancelReason cancelReason)
    {
        if (api is ICoreClientAPI capi && IsMe(capi, byEntity)) InstrumentView.Measuring = 0;
        return true;
    }

    static bool IsMe(ICoreClientAPI capi, EntityAgent entity) => capi.World.Player?.Entity == entity;

    /// <summary>Why you can't measure now, or null when you can.</summary>
    static string Problem(ICoreClientAPI capi, EntityAgent entity)
    {
        var pos = entity.Pos.AsBlockPos;
        if (capi.World.BlockAccessor.GetRainMapHeightAt(pos.X, pos.Z) > entity.Pos.Y + entity.LocalEyePos.Y) return "You need to see the sky for this";
        return Aim(capi.World.Calendar.SunPositionNormalized, entity.Pos.GetViewVector());
    }

    /// <summary>What to look at instead, or null when it is right.</summary>
    internal static string Aim(Vec3f sun, Vec3f look)
    {
        if (sun.Y > -0.03f) return sun.X * look.X + sun.Y * look.Y + sun.Z * look.Z >= Aimed ? null : "Look straight at the sun";
        return look.Y > 0.3f ? null : "Look up at the stars";
    }

    public override WorldInteraction[] GetHeldInteractionHelp(ItemSlot inSlot) => new[]
    {
        new WorldInteraction { ActionLangCode = "vsglobe:heldhelp-measure", MouseButton = EnumMouseButton.Right }
    }.Append(base.GetHeldInteractionHelp(inSlot));
}

/// <summary>What the instruments show for a place.</summary>
public static class Navigation
{
    /// <summary>Which way north is on the map, as (x, z) with length 1. On a polar island every place has its own north.</summary>
    public static (double X, double Z) North(double x, double z)
    {
        if (!Globe.Enabled) return (0, -1);
        var home = Globe.HomeStep(x, z);
        var (homeX, homeZ) = home.To(x, z);
        int lid = Globe.LidAt(homeZ);
        double northX = 0, northZ = -1;
        if (lid != 0)
        {
            var (fromX, fromZ) = Globe.PoleOffset(homeX, homeZ);
            double far = Math.Sqrt(fromX * fromX + fromZ * fromZ);
            // The north pole itself has no north
            if (far > 0.01) (northX, northZ) = (-lid * fromX / far, -lid * fromZ / far);
        }
        return home.Back.Direction(northX, northZ);
    }

    /// <summary>How far to the right of where you look north is, from -pi to pi.</summary>
    public static double NorthFrom(double x, double z, double lookX, double lookZ)
    {
        var (northX, northZ) = North(x, z);
        return Math.IEEERemainder(Math.Atan2(northX, -northZ) - Math.Atan2(lookX, -lookZ), 2 * Math.PI);
    }

    /// <summary>In degrees, positive in the north.</summary>
    public static double Latitude(ICoreClientAPI capi, double x, double z) =>
        90 * (Globe.HasClimate ? Globe.Latitude(x, z) : capi.World.Calendar.OnGetLatitude?.Invoke(z) ?? 0);

    /// <summary>In degrees, positive in the east of the middle of the map. That is where the time of the world is kept, and usually where you start.</summary>
    public static double Longitude(double x, double z) => 360 * TimeZones.Ahead(x, z);

    public static string Degrees(double degrees, string more, string less, string none)
    {
        string number = Math.Abs(degrees).ToString("0.0", GlobalConstants.DefaultCultureInfo);
        return number == "0.0" ? none : number + "° " + (degrees > 0 ? more : less);
    }
}
