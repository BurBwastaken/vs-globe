using System;
using System.Linq;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace VSGlobe;

[ProtoContract]
public class TeleportRequest
{
    [ProtoMember(1)] public double X;
    [ProtoMember(2)] public double Z;
}

/// <summary>Right click on the globe or the flat map to go there, for players in creative mode and those who may use /tp.</summary>
public class MapTeleport : ModSystem
{
    const string Channel = "vsglobe-map";
    static ICoreClientAPI capi;
    static IClientNetworkChannel toServer;
    static bool addingWaypoint;
    ICoreServerAPI sapi;

    public static void ApplyClient(Harmony harmony) =>
        harmony.Patch(Patches.Need(typeof(GuiDialogAddWayPoint), "TryOpen"), prefix: new HarmonyMethod(typeof(MapTeleport), nameof(AskFirst)));

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        addingWaypoint = false;
        toServer = api.Network.RegisterChannel(Channel).RegisterMessageType<TeleportRequest>();
    }

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        api.Network.RegisterChannel(Channel).RegisterMessageType<TeleportRequest>().SetMessageHandler<TeleportRequest>((player, place) => Go(player, place.X, place.Z));
    }

    public override void Dispose()
    {
        if (sapi != null) return;
        capi = null;
        toServer = null;
    }

    // ---- Server ----

    static bool May(IPlayer player, string[] privileges) =>
        player.WorldData.CurrentGameMode == EnumGameMode.Creative || privileges?.Contains(Privilege.tp) == true;

    /// <summary>Whether that is allowed. The land may have to be made first.</summary>
    public bool Go(IServerPlayer player, double x, double z)
    {
        if (!Globe.Enabled || !May(player, player.Privileges) || !(x >= 0 && z >= 0 && x < sapi.WorldManager.MapSizeX && z < sapi.WorldManager.MapSizeZ)) return false;
        // From the middle of the block, or a turn on the very edge ends one block outside
        x = Math.Floor(x) + 0.5;
        z = Math.Floor(z) + 0.5;
        (x, z) = Globe.HomeStep(x, z).To(x, z);
        int blockX = (int)x, blockZ = (int)z;
        sapi.WorldManager.LoadChunkColumnPriority(blockX / 32, blockZ / 32, new ChunkLoadOptions
        {
            OnLoaded = () =>
            {
                if (player.ConnectionState != EnumClientState.Playing || player.Entity == null) return;
                double y = sapi.World.BlockAccessor.GetRainMapHeightAt(blockX, blockZ) + 1.1;
                // Someone who is flying stays up there
                if (player.WorldData.FreeMove) y = Math.Max(y, player.Entity.Pos.Y);
                player.Entity.TeleportToDouble(blockX + 0.5, y, blockZ + 0.5);
            }
        });
        return true;
    }

    // ---- Client ----

    /// <summary>The game opens the window for a new waypoint on a right click. This asks first what to do.</summary>
    static bool AskFirst(GuiDialogAddWayPoint __instance, ref bool __result)
    {
        var player = capi?.World?.Player;
        if (addingWaypoint || !Globe.Enabled || __instance.WorldPos == null || player == null || !May(player, player.Privileges) || toServer?.Connected != true) return true;
        new Menu(capi, __instance).TryOpen();
        __result = true;
        return false;
    }

    sealed class Menu : GuiDialog
    {
        readonly GuiDialogAddWayPoint waypoint;

        public override string ToggleKeyCombinationCode => null;
        public override EnumDialogType DialogType => EnumDialogType.Dialog;
        public override double DrawOrder => 0.21;
        public override bool PrefersUngrabbedMouse => true;

        public Menu(ICoreClientAPI api, GuiDialogAddWayPoint waypoint) : base(api)
        {
            this.waypoint = waypoint;
            var back = ElementBounds.Fill.WithFixedPadding(8);
            back.BothSizing = ElementSizing.FitToChildren;
            var first = ElementBounds.Fixed(0, 0, 170, 26);
            var second = first.BelowCopy(0, 8);
            var third = second.BelowCopy(0, 8);
            back.WithChildren(first, second, third);
            double scale = RuntimeEnv.GUIScale;
            double left = Math.Min(api.Input.MouseX / scale, api.Render.FrameWidth / scale - 200), top = Math.Min(api.Input.MouseY / scale, api.Render.FrameHeight / scale - 130);
            var window = ElementBounds.Fixed(EnumDialogArea.LeftTop, left, top, 10, 10).WithSizing(ElementSizing.FitToChildren);
            SingleComposer = api.Gui.CreateCompo("vsglobe-mapmenu", window)
                .AddShadedDialogBG(back, false)
                .BeginChildElements(back)
                .AddSmallButton("Teleport here", () => Pick(true), first)
                .AddSmallButton("Add waypoint", () => Pick(false), second)
                .AddSmallButton("Cancel", TryClose, third)
                .EndChildElements()
                .Compose();
        }

        bool Pick(bool teleport)
        {
            TryClose();
            if (teleport)
            {
                toServer.SendPacket(new TeleportRequest { X = waypoint.WorldPos.X, Z = waypoint.WorldPos.Z });
                return true;
            }
            addingWaypoint = true;
            try { waypoint.TryOpen(); }
            finally { addingWaypoint = false; }
            return true;
        }

        /// <summary>A click next to it closes it, and doesn't do anything to the map.</summary>
        public override void OnMouseDown(MouseEvent args)
        {
            base.OnMouseDown(args);
            if (!args.Handled && !SingleComposer.Bounds.PointInside(args.X, args.Y)) TryClose();
            args.Handled = true;
        }

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            capi.Event.EnqueueMainThreadTask(Dispose, "vsglobe-mapmenu");
        }
    }
}
