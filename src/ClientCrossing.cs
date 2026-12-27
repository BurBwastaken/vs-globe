using System;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// Moves the player to the real land when they have walked past the seam or a pole. It runs before the camera is
/// placed, and moves everything the camera and shaders remember the same way, so that no frame
/// ever shows the move.
/// </summary>
public class ClientCrossing : ModSystem, IRenderer
{
    public static volatile bool NearSeam;
    public static volatile bool AboveTheWorld;

    static readonly AccessTools.FieldRef<PlayerCamera, Vec3d> CameraPrevPos = AccessTools.FieldRefAccess<PlayerCamera, Vec3d>("prevPos");
    static readonly AccessTools.FieldRef<EntityBehaviorControlledPhysics, Vec3d> PhysicsPrevPos = AccessTools.FieldRefAccess<EntityBehaviorControlledPhysics, Vec3d>("prevPos");

    static readonly AccessTools.FieldRef<ClientMain, Vec3f> MountAngles = AccessTools.FieldRefAccess<ClientMain, Vec3f>("prevMountAngles");

    ICoreClientAPI capi;
    bool announce;
    int crossings;
    Step lastOffset;
    int repeats;
    long lastCrossingMs, pausedUntilMs, waitingSince = -10000;

    public double RenderOrder => -0.5;
    public int RenderRange => 0;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        GlobeWeather.StartClient(api);
        SeamEntities.StartClient(api);
        GlobeMap.StartClient(api);
        TimeZones.StartClient(api);
        try { Patches.Acquire(api.Logger, client: true); }
        catch
        {
            Patches.Release();
            // In a world of your own the server says it too
            api.Event.LevelFinalize += () => { if (!MirrorSystem.toldInGame) api.ShowChatMessage(MirrorSystem.NotStarted + "client-main.log, look for \"vsglobe\"."); };
            throw;
        }
        ReadConfig();
        api.Event.BlockTexturesLoaded += ReadConfig;
        api.Event.LevelFinalize += ReadConfig;
        api.Event.RegisterRenderer(this, EnumRenderStage.Before, "vsglobe-crossing");

        api.Event.RegisterGameTickListener(_ => SeamEntities.SortOnClient(), 500);

        api.ChatCommands.GetOrCreate("globe")
            .WithDescription("Show where you are on the globe")
            .HandleWith(OnCommand)
            .BeginSubCommand("say")
                .WithDescription("Announce each crossing, or stop announcing")
                .HandleWith(args =>
                {
                    announce = !announce;
                    return OnCommand(args);
                })
            .EndSubCommand();
    }

    void ReadConfig()
    {
        // In single player the server has already set this up in the same process
        if (MirrorSystem.Instance != null) return;
        // The server decides. A world without the setting is left alone.
        if (!Globe.ReadConfig(capi.World.Config, capi.World.BlockAccessor?.MapSizeX ?? 0)) Globe.Disable();
    }

    TextCommandResult OnCommand(TextCommandCallingArgs args)
    {
        if (!Globe.Enabled) return TextCommandResult.Success("This world is not a globe. Make a new world that is 1024 blocks wide or more.");
        double x = capi.World.Player.Entity.Pos.X;
        double around = Globe.Around(x, capi.World.Player.Entity.Pos.Z) * Globe.Period;
        return TextCommandResult.Success(string.Format(
            "The world is {0} blocks around. You are {1:0} blocks along, {2:0} from the seam{5}. Crossings so far: {3}. Announcing: {4}.",
            Globe.Period, around, Globe.DistanceToSeam(x, capi.World.Player.Entity.Pos.Z), crossings, announce ? "on" : "off",
            Globe.HasClimate ? ", " + GlobeClimate.Describe(x, capi.World.Player.Entity.Pos.Z) : ""));
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        var entity = capi.World.Player?.Entity;
        if (!Globe.Enabled || entity == null)
        {
            NearSeam = AboveTheWorld = false;
            return;
        }

        NearSeam = Globe.DistanceToSeam(entity.Pos.X, entity.Pos.Z) < 128;
        AboveTheWorld = entity.Pos.Y >= capi.World.BlockAccessor.MapSizeY - 16;
        Sky.Update(capi, deltaTime);

        var offset = Globe.JumpOffset(entity.Pos.X, entity.Pos.Z);
        if (offset.IsNone) return;
        // Wait for the land over there, but not until the end of the copied land
        if (!LandIsReady(entity.Pos, offset) && Globe.Beyond(entity.Pos.X, entity.Pos.Z) < Globe.Strip / 2) return;
        // The clouds need a few frames before they can turn. After a quarter of a second it has to work without
        long now = capi.ElapsedMilliseconds;
        if (offset.Turn && !CloudLayer.ReadyToTurn())
        {
            if (now - waitingSince > 1000) waitingSince = now;
            if (now - waitingSince < 250) return;
        }
        waitingSince = -10000;
        if (IsStuck(offset)) return;
        Shift(entity, offset);
        crossings++;
        if (announce) capi.ShowChatMessage(offset.Turn || offset.Z != 0 ? (Globe.Islands ? "Crossed the sea around the " : "Crossed the ") + (Globe.Latitude(entity.Pos.X, entity.Pos.Z) > 0 ? "north" : "south") + " pole" : offset.X < 0 ? "Crossed the seam going east" : "Crossed the seam going west");
    }

    /// <summary>
    /// Crossing the same way again within a moment is impossible on foot: it means the server put the
    /// player back. Stop trying for a while, so that they can walk away instead of being trapped.
    /// </summary>
    bool IsStuck(Step offset)
    {
        long now = capi.ElapsedMilliseconds;
        if (now < pausedUntilMs) return true;
        repeats = offset == lastOffset && now - lastCrossingMs < 1000 ? repeats + 1 : 0;
        lastOffset = offset;
        lastCrossingMs = now;
        if (repeats < 5) return false;
        repeats = 0;
        pausedUntilMs = now + 15000;
        capi.Logger.Warning("[vsglobe] The server keeps undoing the seam crossing at x={0}. Trying again in 15 seconds.", capi.World.Player.Entity.Pos.X);
        capi.ShowChatMessage("The server is refusing the seam crossing. You can walk back the way you came.");
        return true;
    }

    bool LandIsReady(Vintagestory.API.Common.Entities.EntityPos pos, Step offset)
    {
        var blocks = capi.World.BlockAccessor;
        var (x, z) = offset.To(pos.X, pos.Z);
        int y = GameMath.Clamp((int)pos.Y, 0, blocks.MapSizeY - 1);
        for (int dx = -32; dx <= 32; dx += 32)
        {
            for (int dz = -32; dz <= 32; dz += 32)
            {
                int bz = GameMath.Clamp((int)z + dz, 0, blocks.MapSizeZ - 1);
                if (blocks.GetChunkAtBlockPos(new BlockPos((int)x + dx, y, bz, 0)) == null) return false;
            }
        }
        return true;
    }

    void Shift(EntityPlayer entity, Step offset)
    {
        var game = (ClientMain)capi.World;
        var from = entity.Pos.XYZ;
        GlobeWeather.Cross(game, offset, () =>
        {
            offset.Apply(entity.Pos);
            offset.Apply(entity.CameraPos);
            offset.Apply(CameraPrevPos(game.MainCamera));
        });
        if (offset.Turn)
        {
            // Look the same way over the turned land
            game.mouseYaw += offset.Yaw;
            MountAngles(game).Y += offset.Yaw;
            SeamEntities.TurnYaws(entity, offset.Yaw);
            if (Globe.Islands) Sky.Turned(offset.Yaw);
            else Sky.OverPole(from.X, entity.Pos.X, from.Z < (Globe.North + Globe.South) / 2);
        }
        foreach (var behavior in entity.SidedProperties.Behaviors)
        {
            if (behavior is EntityBehaviorControlledPhysics physics) offset.Apply(PhysicsPrevPos(physics));
        }
        // Brings along whatever is nearby, such as the boat or horse the player is on
        SeamEntities.SortOnClient();
        // Waves, swaying plants and ground colour are worked out from these
        var uniforms = game.shUniforms;
        if (uniforms.playerReferencePos != null) offset.Apply(uniforms.playerReferencePos);
        if (uniforms.playerReferencePosForFoam != null) offset.Apply(uniforms.playerReferencePosForFoam);
    }

    public override void Dispose()
    {
        if (capi == null) return;
        capi.Event.UnregisterRenderer(this, EnumRenderStage.Before);
        capi = null;
        NearSeam = AboveTheWorld = false;
        if (MirrorSystem.Instance == null) Globe.Disable();
        Sky.Reset();
        GlobeWeather.StartClient(null);
        SeamEntities.StartClient(null);
        GlobeMap.Stop();
        TimeZones.Stop();
        Patches.Release();
    }
}
