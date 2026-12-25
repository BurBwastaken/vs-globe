using System;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;

namespace VSGlobe;

/// <summary>The ball of the globes in houses: small cubes in the colours of the planet that you are on. All globes share it.</summary>
public static class PlanetBall
{
    /// <summary>How many cubes there are from one side to the other.</summary>
    const int Cubes = 32;
    /// <summary>How big it is, in blocks, and where its middle is in the block. The metal bow of the stand fits around that.</summary>
    public const float Size = 0.64f, MiddleY = 9.4f / 16;
    /// <summary>The axis leans over like that of the Earth.</summary>
    public const float Lean = 23.5f * GameMath.DEG2RAD;

    static ICoreClientAPI capi;
    static LandPicture land;
    static bool asked;
    static long askedAt;
    static MeshRef ball, pin;
    static MultiTextureMeshRef inHand;

    /// <summary>False in worlds without a planet, and for a moment after the first globe shows up. Then it is an empty one.</summary>
    public static bool Known => land != null;

    public static void StartClient(ICoreClientAPI api)
    {
        Stop();
        capi = api;
        api.Event.LeaveWorld += Forget;
    }

    public static void Stop()
    {
        Forget();
        capi = null;
        land = null;
        asked = broken = false;
    }

    static void Forget()
    {
        ball?.Dispose();
        pin?.Dispose();
        inHand?.Dispose();
        ball = pin = null;
        inHand = null;
    }

    /// <summary>The server has told what the planet looks like.</summary>
    internal static void Use(LandPicture picture)
    {
        land = picture;
        Forget();
    }

    static TextureAtlasPosition White(Block block) => capi.BlockTextureAtlas.Positions[block.Textures["white"].Baked.TextureSubId];

    /// <summary>What the planet looks like, or null when that isn't known yet. Then the server is asked for it.</summary>
    internal static LandPicture Land()
    {
        Ask();
        return land;
    }

    static void Ask()
    {
        // Once more after a while, in case the answer got lost
        if (land != null || !Globe.Enabled || asked && Environment.TickCount64 - askedAt < 20000) return;
        (asked, askedAt) = (true, Environment.TickCount64);
        DiscoveredMap.AskForGlobe();
    }

    /// <summary>Something is wrong with the drawing here: better no ball than no game.</summary>
    static bool broken;

    static void Broken(Exception e)
    {
        broken = true;
        capi.Logger.Warning("[vsglobe] Globes on a stand can't be drawn: {0}", e);
    }

    /// <summary>The ball around (0, 0, 0), and the pin that shows where the globe itself stands.</summary>
    internal static (MeshRef Ball, MeshRef Pin, int Texture) ForWorld(Block block)
    {
        if (broken) return default;
        Ask();
        try
        {
            var white = White(block);
            ball ??= capi.Render.UploadMesh(Make(land, white));
            if (pin == null)
            {
                var cube = Empty(1);
                const float half = Size / Cubes * 0.8f;
                for (int side = 0; side < 6; side++) AddSide(cube, side, 0, 0, 0, half, GlobePicture.Rgb(200, 30, 24), white);
                pin = capi.Render.UploadMesh(cube);
            }
            return (ball, pin, white.atlasTextureId);
        }
        catch (Exception e)
        {
            Broken(e);
            return default;
        }
    }

    /// <summary>With the stand, for in your hand and in the inventory.</summary>
    internal static MultiTextureMeshRef ForHand(Block block)
    {
        if (broken) return null;
        Ask();
        if (inHand != null) return inHand;
        try
        {
            capi.Tesselator.TesselateBlock(block, out var stand);
            var mesh = stand.Clone();
            // The start of the world is in front, on the side that you see in the inventory
            var round = Make(land, White(block));
            round.Rotate(new Vec3f(), 0, GameMath.PI, 0);
            round.Rotate(new Vec3f(), 0, 0, -Lean);
            round.Translate(0.5f, MiddleY, 0.5f);
            mesh.AddMeshData(round);
            return inHand = capi.Render.UploadMultiTextureMesh(mesh);
        }
        catch (Exception e)
        {
            Broken(e);
            return null;
        }
    }

    static MeshData Empty(int cubes) => new MeshData(cubes * 24, cubes * 36, false, true, true, true).WithXyzFaces().WithRenderpasses().WithColorMaps();

    /// <summary>
    /// The cubes on the outside. Longitude 0 (the west end of the map) is at positive z and the east is to the right of it, at positive x.
    /// Land sticks out a little above the sea.
    /// </summary>
    public static MeshData Make(LandPicture land, TextureAtlasPosition white)
    {
        const int half = Cubes / 2;
        var color = new int[Cubes, Cubes, Cubes];
        for (int x = 0; x < Cubes; x++)
        {
            for (int y = 0; y < Cubes; y++)
            {
                for (int z = 0; z < Cubes; z++)
                {
                    double dx = x + 0.5 - half, dy = y + 0.5 - half, dz = z + 0.5 - half, far = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (far > half) continue;
                    // Inside it is only filled
                    if (far < half - 3)
                    {
                        color[x, y, z] = 1;
                        continue;
                    }
                    double longitude = Math.Atan2(dx, dz), latitude = Math.Asin(dy / far);
                    if (land == null)
                    {
                        if (far <= half - 0.8) color[x, y, z] = Blank(longitude, latitude);
                        continue;
                    }
                    int here = land.Around(longitude, latitude, Math.PI / Cubes * 0.7, out bool water);
                    if (!water || far <= half - 1) color[x, y, z] = here;
                }
            }
        }
        var mesh = Empty(6000);
        const float cube = Size / Cubes;
        for (int x = 0; x < Cubes; x++)
        {
            for (int y = 0; y < Cubes; y++)
            {
                for (int z = 0; z < Cubes; z++)
                {
                    if (color[x, y, z] == 0) continue;
                    for (int side = 0; side < 6; side++)
                    {
                        var to = BlockFacing.ALLFACES[side].Normali;
                        int nx = x + to.X, ny = y + to.Y, nz = z + to.Z;
                        if (nx >= 0 && ny >= 0 && nz >= 0 && nx < Cubes && ny < Cubes && nz < Cubes && color[nx, ny, nz] != 0) continue;
                        AddSide(mesh, side, (x + 0.5f - half) * cube, (y + 0.5f - half) * cube, (z + 0.5f - half) * cube, cube / 2, color[x, y, z], white);
                    }
                }
            }
        }
        return mesh;
    }

    /// <summary>Old paper with a few lines on it.</summary>
    static int Blank(double longitude, double latitude)
    {
        const double grid = Math.PI / 6;
        bool line = Math.Abs(Math.IEEERemainder(latitude, grid)) < 0.035 || Math.Abs(Math.IEEERemainder(longitude, grid)) * Math.Cos(latitude) < 0.035;
        return line ? GlobePicture.Rgb(150, 122, 82) : GlobePicture.Rgb(205, 182, 136);
    }

    static void AddSide(MeshData mesh, int side, float x, float y, float z, float half, int color, TextureAtlasPosition white)
    {
        var facing = BlockFacing.ALLFACES[side];
        var normal = facing.Normalf;
        // Two directions along the side, so that the corners go around it the right way
        var up = facing.IsVertical ? new Vec3f(0, 0, 1) : new Vec3f(0, 1, 0);
        var along = up.Cross(normal);
        int first = mesh.VerticesCount;
        float u = (white.x1 + white.x2) / 2, v = (white.y1 + white.y2) / 2;
        for (int corner = 0; corner < 4; corner++)
        {
            float a = corner is 1 or 2 ? half : -half, b = corner >= 2 ? half : -half;
            mesh.AddVertexWithFlags(x + normal.X * half + along.X * a + up.X * b, y + normal.Y * half + along.Y * a + up.Y * b, z + normal.Z * half + along.Z * a + up.Z * b,
                u, v, color, facing.NormalPackedFlags);
        }
        mesh.AddIndices(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
        mesh.AddXyzFace(facing.MeshDataIndex);
        mesh.AddTextureId(white.atlasTextureId);
        mesh.AddRenderPass(-1);
        mesh.AddColorMapIndex(0, 0);
    }
}

/// <summary>A globe on a stand. It shows the planet that it is on, with a red pin where it stands. A push makes it turn.</summary>
public class BlockPlanetGlobe : Block
{
    public override void OnBeforeRender(ICoreClientAPI capi, ItemStack itemstack, EnumItemRenderTarget target, ref ItemRenderInfo renderinfo)
    {
        base.OnBeforeRender(capi, itemstack, target, ref renderinfo);
        if (PlanetBall.ForHand(this) is not { } model) return;
        renderinfo.ModelRef = model;
        // The colours are in the corners of the cubes and not in a texture
        renderinfo.ApplyColor = true;
    }

    public override bool DoPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ItemStack byItemStack)
    {
        if (!base.DoPlaceBlock(world, byPlayer, blockSel, byItemStack)) return false;
        if (byPlayer?.Entity != null && world.BlockAccessor.GetBlockEntity(blockSel.Position) is BlockEntityPlanetGlobe globe)
        {
            var pos = byPlayer.Entity.Pos;
            globe.Face((float)Math.Atan2(pos.X - blockSel.Position.X - 0.5, pos.Z - blockSel.Position.Z - 0.5));
        }
        return true;
    }

    public override bool OnBlockInteractStart(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel)
    {
        if (world.BlockAccessor.GetBlockEntity(blockSel.Position) is not BlockEntityPlanetGlobe globe) return base.OnBlockInteractStart(world, byPlayer, blockSel);
        globe.Push();
        return true;
    }

    public override WorldInteraction[] GetPlacedBlockInteractionHelp(IWorldAccessor world, BlockSelection selection, IPlayer forPlayer) => new[]
    {
        new WorldInteraction { ActionLangCode = "vsglobe:blockhelp-push", MouseButton = EnumMouseButton.Right }
    }.Append(base.GetPlacedBlockInteractionHelp(world, selection, forPlayer));
}

public class BlockEntityPlanetGlobe : BlockEntity, IRenderer
{
    /// <summary>Which way the pin points when it stands still.</summary>
    float front;
    int pushes;
    /// <summary>How far it has turned since, and how fast.</summary>
    float turned, speed;
    bool loaded;
    ICoreClientAPI capi;
    readonly Matrixf matrix = new();

    public double RenderOrder => 0.5;
    public int RenderRange => 64;

    public override void Initialize(ICoreAPI api)
    {
        base.Initialize(api);
        loaded = true;
        capi = api as ICoreClientAPI;
        capi?.Event.RegisterRenderer(this, EnumRenderStage.Opaque, "vsglobe-planetglobe");
    }

    public void Face(float angle)
    {
        front = angle;
        MarkDirty();
    }

    /// <summary>The server counts, so that everybody sees it turn.</summary>
    public void Push()
    {
        if (Api.Side == EnumAppSide.Client) return;
        pushes++;
        MarkDirty();
        Api.World.PlaySoundAt(new AssetLocation("game:sounds/block/loosestick"), Pos, 0, null, true, 12, 0.4f);
    }

    public override void ToTreeAttributes(ITreeAttribute tree)
    {
        base.ToTreeAttributes(tree);
        tree.SetFloat("front", front);
        tree.SetInt("pushes", pushes);
    }

    public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldAccessForResolve)
    {
        base.FromTreeAttributes(tree, worldAccessForResolve);
        front = tree.GetFloat("front");
        int before = pushes;
        pushes = tree.GetInt("pushes");
        if (loaded && pushes > before) speed = Math.Min(speed + 5, 14);
    }

    public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
    {
        base.GetBlockInfo(forPlayer, dsc);
        if (!Globe.Enabled) dsc.AppendLine("Nothing is drawn on it: this world is flat");
        else if (PlanetBall.Known) dsc.AppendLine($"{Globe.Period:N0} blocks around. The pin is where you are now");
    }

    /// <summary>The way the stand is turned, in radians.</summary>
    float StandTurn => (Block?.Shape?.rotateY ?? 0) * GameMath.DEG2RAD;

    /// <summary>Where on the ball a place is: the turn around the axis from the front, and the height, both in radians.</summary>
    internal static (float Longitude, float Latitude) Spot(BlockPos pos) =>
        ((float)(Globe.Around(pos.X + 0.5, pos.Z + 0.5) * 2 * Math.PI), (float)(Globe.Latitude(pos.X + 0.5, pos.Z + 0.5) * Math.PI / 2));

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        if (capi == null || Block is not BlockPlanetGlobe) return;
        speed *= MathF.Exp(-deltaTime * 0.7f);
        if (speed < 0.05f) speed = 0;
        turned = (turned + speed * deltaTime) % GameMath.TWOPI;
        var render = capi.Render;
        var camera = capi.World.Player.Entity.CameraPos;
        if (Pos.DistanceSqTo(camera.X, camera.Y, camera.Z) > RenderRange * RenderRange) return;
        var (ball, pin, texture) = PlanetBall.ForWorld(Block);
        if (ball == null) return;
        bool onPlanet = Globe.Enabled && PlanetBall.Known;
        var (longitude, latitude) = onPlanet ? Spot(Pos) : (0f, 0f);

        render.GlToggleBlend(true);
        var program = render.PreparedStandardShader(Pos.X, Pos.Y, Pos.Z);
        program.Tex2D = texture;
        program.NormalShaded = 1;
        program.ViewMatrix = render.CameraMatrixOriginf;
        program.ProjectionMatrix = render.CurrentProjectionMatrix;
        matrix.Identity().Translate(Pos.X - camera.X + 0.5, Pos.InternalY - camera.Y + PlanetBall.MiddleY, Pos.Z - camera.Z + 0.5)
            .RotateY(StandTurn).RotateZ(-PlanetBall.Lean).RotateY(front - StandTurn - longitude + turned);
        program.ModelMatrix = matrix.Values;
        render.RenderMesh(ball);
        if (onPlanet)
        {
            program.ModelMatrix = matrix.RotateY(longitude).RotateX(-latitude).Translate(0, 0, PlanetBall.Size / 2 + 0.005f).Values;
            render.RenderMesh(pin);
        }
        program.NormalShaded = 0;
        program.Stop();
    }

    public override void OnBlockRemoved()
    {
        base.OnBlockRemoved();
        Dispose();
    }

    public override void OnBlockUnloaded()
    {
        base.OnBlockUnloaded();
        Dispose();
    }

    public void Dispose()
    {
        capi?.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
        capi = null;
    }
}
