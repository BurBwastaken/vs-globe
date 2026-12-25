using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace VSGlobe;

/// <summary>
/// The world map as a globe. Drag to turn it, scroll to zoom. Zoomed in far enough it unwraps into the game's own flat
/// map, and zooming out there brings the globe back. The minimap stays flat.
/// </summary>
public static class GlobeMap
{
    static ICoreClientAPI capi;
    static GlobeTiles tiles;

    public static void StartClient(ICoreClientAPI api)
    {
        capi = api;
        tiles = null;
        Forget();
        view = null;
        showing = true;
        scale = 0;
    }

    public static void Stop()
    {
        texture?.Dispose();
        texture = null;
        foreach (var under in unders) under.Texture?.Dispose();
        unders.Clear();
        brownFrom = brown = null;
        (shown, next, drawing, drawn, wait) = (new(), new(), null, default, true);
        capi = null;
        tiles = null;
        view = null;
    }

    public static void ApplyClient(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(AccessTools.DeclaredMethod(typeof(GlobeMap), name));
        var map = typeof(GuiElementMap);
        harmony.Patch(Patches.Need(map, "ComposeElements"), postfix: Mine(nameof(Opened)));
        harmony.Patch(Patches.Need(map, "RenderInteractiveElements"), prefix: Mine(nameof(Render)));
        harmony.Patch(Patches.Need(map, "PostRenderInteractiveElements"), prefix: Mine(nameof(Keys)), postfix: Mine(nameof(KeepOnGlobe)));
        harmony.Patch(Patches.Need(map, "OnMouseMove"), prefix: Mine(nameof(Turn)));
        harmony.Patch(Patches.Need(map, "OnMouseWheel"), prefix: Mine(nameof(Wheel)));
        harmony.Patch(Patches.Need(map, "ZoomAdd"), prefix: Mine(nameof(ZoomKeys)));
        harmony.Patch(Patches.Need(map, "CenterMapTo"), prefix: Mine(nameof(LookAtBlock)));
        harmony.Patch(Patches.Need(map, "TranslateWorldPosToViewPos"), prefix: Mine(nameof(WorldToView)));
        harmony.Patch(Patches.Need(map, "TranslateViewPosToWorldPos"), prefix: Mine(nameof(ViewToWorld)), postfix: Mine(nameof(RealPlace)));

        var layer = typeof(ChunkMapLayer);
        harmony.Patch(Patches.Need(layer, "GenerateChunkImage"), postfix: Mine(nameof(ChunkDrawn)));
        harmony.Patch(Patches.Need(layer, "OnOffThreadTick"), postfix: Mine(nameof(Explore)));
        harmony.Patch(Patches.Need(typeof(MapDB), "GetMapPiece"), postfix: Mine(nameof(PieceOfOtherCopy)));
    }

    // ---- What is on the screen ----

    /// <summary>Where the globe is now, and the picture of it that is on the screen, which can be a few frames behind.</summary>
    static readonly GlobePicture picture = new() { Paper = true };
    static GlobePicture shown = new(), next = new();
    /// <summary>Draws the next picture. A big one takes longer than a frame, and the game would stand still for that.</summary>
    static Task drawing;
    static long redrawn;
    /// <summary>The picture that is there shows something else, so it is worth waiting for the right one.</summary>
    static bool wait = true;
    static readonly AccessTools.FieldRef<GuiElementMap, bool> IsMinimap = AccessTools.FieldRefAccess<GuiElementMap, bool>("snapToPlayer");
    static readonly AccessTools.FieldRef<GuiElementMap, int> PrevMouseX = AccessTools.FieldRefAccess<GuiElementMap, int>("prevMouseX");
    static readonly AccessTools.FieldRef<GuiElementMap, int> PrevMouseY = AccessTools.FieldRefAccess<GuiElementMap, int>("prevMouseY");

    static GuiElementMap view;
    static LoadedTexture texture;
    /// <summary>The globe is shown, not the flat map.</summary>
    static bool showing = true;
    /// <summary>In pixels per block at the middle: now, and where it is going.</summary>
    static double scale, wantedScale;
    /// <summary>The spot that stays where it is while zooming.</summary>
    static double anchorX, anchorY;
    static (double, double, double, float, int, int, int) drawn;

    static bool OnGlobe(GuiElementMap map) => Globe.Enabled && showing && map == view;

    /// <summary>From pole to pole.</summary>
    static int Tall => (Globe.South - Globe.North) * (Globe.Islands ? 3 : 2) / 2;

    /// <summary>With this scale the whole globe fits.</summary>
    public static double WholeGlobe(double width, double height) => 0.46 * Math.Min(width, height) * 2 * Math.PI / Globe.Period;

    /// <summary>With this scale it has become the flat map.</summary>
    public static double FlatScale(double width, double height) =>
        GameMath.Clamp(Math.Max(1.5 * Math.Max(width, height), 1) * 2 * Math.PI / Globe.Period, 0.25, 4);

    static double Whole => WholeGlobe(view.Bounds.InnerWidth, view.Bounds.InnerHeight);
    static double Flat => FlatScale(view.Bounds.InnerWidth, view.Bounds.InnerHeight);

    static (double Longitude, double Latitude) ToGlobe(double x, double z)
    {
        return (Globe.Around(x, z) * 2 * Math.PI, (Globe.Islands ? Globe.Latitude(x, z) : FoldedLatitude(x, z)) * Math.PI / 2);
    }

    static double FoldedLatitude(double x, double z) => 1 - 2 * (Globe.HomeStep(x, z).ToZ(x, z) - Globe.North) / Tall;

    static (double X, double Z) ToWorld(double longitude, double latitude) => Globe.PlaceAt(longitude / (2 * Math.PI), latitude / (Math.PI / 2));

    static void LookAt(double x, double z) => (picture.Longitude, picture.Latitude) = ToGlobe(x, z);

    static void Opened(GuiElementMap __instance)
    {
        if (!Globe.Enabled || IsMinimap(__instance)) return;
        view = __instance;
        var player = capi.World.Player.Entity.Pos;
        LookAt(player.X, player.Z);
        if (scale < Whole * 0.5) scale = wantedScale = Whole;
        scale = Math.Min(scale, Flat);
        wantedScale = Math.Min(wantedScale, Flat);
        drawn = default;
        wait = true;
        // Right after this the game itself zooms in by 1
        if (!showing) FlatView(player.X, player.Z, Math.Max(Flat, 2) - 1);
    }

    static void SetUpPicture()
    {
        int width = (int)view.Bounds.InnerWidth, height = (int)view.Bounds.InnerHeight;
        picture.Resize(Math.Max(1, width), Math.Max(1, height));
        picture.Radius = scale * Globe.Period / (2 * Math.PI);
        picture.FlatTallness = 2.0 * Tall / Globe.Period;
        // Starts to unwrap a while before the flat map takes over
        double from = Math.Max(Whole * 1.3, Flat * 0.45);
        float part = from >= Flat ? (scale >= Flat ? 1 : 0) : (float)GameMath.Clamp((scale - from) / (Flat * 0.98 - from), 0, 1);
        picture.Unwrap = part * part * (3 - 2 * part);
    }

    static bool Render(GuiElementMap __instance, float deltaTime)
    {
        if (OnGlobe(__instance)) Zoom(Math.Min(deltaTime, 0.1f));
        if (!OnGlobe(__instance))
        {
            if (Globe.Enabled && WholePlanet() is { } planet) DrawUnder(__instance, planet);
            return true;
        }
        SetUpPicture();

        var bounds = view.Bounds;
        var land = Tiles();
        var now = (picture.Longitude, picture.Latitude, picture.Radius, picture.Unwrap, land.Version, picture.Width, picture.Height);
        if (wait && drawing != null)
        {
            // That one was for the map as it was before it was closed
            drawing.Wait();
            drawing = null;
        }
        if (drawing is { IsCompleted: true }) ShowDrawing();
        if (drawing == null && now != drawn)
        {
            // While land is being explored there is something new all the time, but it's only a few dots
            bool moved = now with { Item5 = drawn.Item5 } != drawn;
            long time = Environment.TickCount64;
            if (moved || time - redrawn > 400)
            {
                (drawn, redrawn) = (now, time);
                var to = next;
                to.LookLike(picture);
                var seen = land.For(1 / scale);
                var all = WholePlanet()?.For(1 / picture.Radius);
                // The game needs some of the processor too
                int threads = Math.Max(1, Environment.ProcessorCount / 2);
                drawing = Task.Run(() =>
                {
                    if (all is { } planet) to.Draw(new Discovered(seen, planet), threads);
                    else to.Draw(seen, threads);
                });
            }
        }
        if (drawing != null && (wait || texture == null || shown.Width != picture.Width || shown.Height != picture.Height))
        {
            drawing.Wait();
            ShowDrawing();
        }
        wait = false;
        capi.Render.PushScissor(bounds);
        capi.Render.Render2DTexturePremultipliedAlpha(texture.TextureId, (float)(int)bounds.renderX, (int)bounds.renderY, texture.Width, texture.Height);
        // Players, waypoints and so on ask where to draw themselves, so they end up on the globe
        foreach (var layer in view.mapLayers)
        {
            if (layer is MarkerMapLayer) layer.Render(view, deltaTime);
        }
        capi.Render.PopScissor();
        return false;
    }

    static void ShowDrawing()
    {
        var done = drawing;
        drawing = null;
        done.GetAwaiter().GetResult();
        (shown, next) = (next, shown);
        if (texture == null || texture.Width != shown.Width || texture.Height != shown.Height)
        {
            texture?.Dispose();
            texture = new LoadedTexture(capi, 0, shown.Width, shown.Height);
        }
        capi.Render.LoadOrUpdateTextureFromRgba(shown.Pixels, true, 1, ref texture);
    }

    // ---- The whole planet, for worlds where the map is discovered from the start ----

    /// <summary>What was explored, and the picture of the planet everywhere else.</summary>
    readonly struct Discovered(GlobeTiles.Land seen, LandPicture.Seen planet) : ILand
    {
        public int At(float longitude, float latitude)
        {
            int color = seen.At(longitude, latitude);
            return color != 0 ? color : planet.At(longitude, latitude);
        }
    }

    static LandPicture brownFrom, brown;

    /// <summary>Null when places have to be discovered. In the colours that this world has for its map.</summary>
    static LandPicture WholePlanet()
    {
        var land = DiscoveredMap.Land;
        if (land == null || view?.mapLayers.Find(layer => layer is ChunkMapLayer) is ChunkMapLayer chunks && RealColors(chunks)) return land;
        if (brownFrom != land)
        {
            brownFrom = land;
            // Making a sharp one takes too long to wait for. Until then the one before is fine
            if (land.Size.Width == LandPicture.Usual) brown = new KeptLand(land);
            else System.Threading.Tasks.Task.Run(() => new KeptLand(land)).ContinueWith(made => capi?.Event.EnqueueMainThreadTask(() =>
            {
                if (brownFrom != land || !made.IsCompletedSuccessfully) return;
                brown = made.Result;
                Changed();
            }, "vsglobe-map"));
        }
        return brown;
    }

    /// <summary>There is another picture of the whole planet.</summary>
    public static void Changed()
    {
        drawn = default;
        foreach (var under in unders) under.Drawn = default;
    }

    /// <summary>A flat map with the planet below what the game draws. There can be two, a big and a small one.</summary>
    sealed class Under
    {
        public GuiElementMap Map;
        public LoadedTexture Texture;
        public int[] Pixels = Array.Empty<int>();
        public (double, double, double, int, int) Drawn;
    }

    static readonly List<Under> unders = new();

    static void DrawUnder(GuiElementMap map, LandPicture planet)
    {
        // Every second pixel is enough when those of the picture are a lot bigger
        int coarse = map.ZoomLevel * Globe.Period / planet.Size.Width > 3 ? 2 : 1;
        var bounds = map.Bounds;
        int width = (int)bounds.InnerWidth / coarse + 1, height = (int)bounds.InnerHeight / coarse + 1;
        if (width < 2 || height < 2) return;
        var under = unders.Find(one => one.Map == map);
        if (under == null)
        {
            // Closing and opening a map makes a new one
            if (unders.Count >= 2)
            {
                unders[0].Texture?.Dispose();
                unders.RemoveAt(0);
            }
            unders.Add(under = new Under { Map = map });
        }
        var seen = map.CurrentBlockViewBounds;
        double west = seen.X1, north = seen.Z1, step = coarse / (double)map.ZoomLevel;
        var now = (west, north, step, width, height);
        if (now != under.Drawn || under.Texture == null)
        {
            under.Drawn = now;
            if (under.Pixels.Length != width * height) under.Pixels = new int[width * height];
            var pixels = under.Pixels;
            var from = planet.For(step / Globe.Period * 2 * Math.PI);
            // Without the islands at the poles in sight it's a simple map
            bool simple = Globe.LidAt(north) == 0 && Globe.LidAt(seen.Z2) == 0 && north >= Globe.North && seen.Z2 < Globe.South;
            var east = new float[simple ? width : 0];
            for (int x = 0; x < east.Length; x++) east[x] = (float)ToGlobe(west + (x + 0.5) * step, north).Longitude;
            Parallel.For(0, height, y =>
            {
                if (simple)
                {
                    float latitude = (float)ToGlobe(west, north + (y + 0.5) * step).Latitude;
                    for (int x = 0; x < width; x++) pixels[y * width + x] = from.At(east[x], latitude);
                    return;
                }
                for (int x = 0; x < width; x++)
                {
                    var (longitude, latitude) = ToGlobe(west + (x + 0.5) * step, north + (y + 0.5) * step);
                    pixels[y * width + x] = from.At((float)longitude, (float)latitude);
                }
            });
            if (under.Texture == null || under.Texture.Width != width || under.Texture.Height != height)
            {
                under.Texture?.Dispose();
                under.Texture = new LoadedTexture(capi, 0, width, height);
            }
            capi.Render.LoadOrUpdateTextureFromRgba(pixels, true, 1, ref under.Texture);
        }
        capi.Render.PushScissor(bounds);
        capi.Render.Render2DTexturePremultipliedAlpha(under.Texture.TextureId, (float)(int)bounds.renderX, (int)bounds.renderY, width * coarse, height * coarse);
        capi.Render.PopScissor();
    }

    // ---- Turning and zooming ----

    static void Zoom(float dt)
    {
        SetUpPicture();
        if (Math.Abs(wantedScale / scale - 1) > 0.0005)
        {
            bool known = picture.PlaceAt(anchorX, anchorY, out double longitude, out double latitude);
            scale *= Math.Pow(wantedScale / scale, 1 - Math.Exp(-10 * dt));
            if (Math.Abs(wantedScale / scale - 1) <= 0.002) scale = wantedScale;
            SetUpPicture();
            // Near a pole a small step can be a big turn, so there it just zooms at the middle
            if (known && Math.Abs(latitude) < 1.2 && Math.Abs(picture.Latitude) < 1.2
                && picture.PlaceAt(anchorX, anchorY, out double newLongitude, out double newLatitude))
            {
                TurnTo(picture.Longitude + Math.IEEERemainder(longitude - newLongitude, 2 * Math.PI), picture.Latitude + latitude - newLatitude);
            }
        }
        var (x, z) = ToWorld(picture.Longitude, picture.Latitude);
        if (scale >= Flat * 0.999)
        {
            showing = false;
            FlatView(x, z, Flat);
        }
        // Already loads the flat map while it is unwrapping, so that it is there in time
        else if (picture.Unwrap > 0.05f) FlatView(x, z, Flat);
    }

    static void TurnTo(double longitude, double latitude)
    {
        picture.Longitude = Math.IEEERemainder(longitude, 2 * Math.PI);
        picture.Latitude = GameMath.Clamp(latitude, -Math.PI / 2, Math.PI / 2);
    }

    static void FlatView(double x, double z, double zoom)
    {
        double halfWidth = view.Bounds.InnerWidth / 2 / zoom, halfHeight = view.Bounds.InnerHeight / 2 / zoom;
        view.ZoomLevel = (float)zoom;
        view.CurrentBlockViewBounds = new Cuboidd(x - halfWidth, 0, z - halfHeight, x + halfWidth, 0, z + halfHeight);
    }

    static void ZoomBy(double factor, double x, double y)
    {
        (anchorX, anchorY) = (x, y);
        wantedScale = GameMath.Clamp(wantedScale * factor, Whole * 0.7, Flat);
        if (wantedScale > Flat * 0.93) wantedScale = Flat;
    }

    static bool Wheel(GuiElementMap __instance, ICoreClientAPI api, MouseWheelEventArgs args)
    {
        if (!Globe.Enabled || __instance != view || !view.Bounds.ParentBounds.PointInside(api.Input.MouseX, api.Input.MouseY)) return true;
        if (showing)
        {
            ZoomBy(args.delta > 0 ? 1.25 : 0.8, api.Input.MouseX - view.Bounds.absX, api.Input.MouseY - view.Bounds.absY);
            args.SetHandled();
            return false;
        }
        if (args.delta > 0 || !BackToGlobe(-0.25f)) return true;
        args.SetHandled();
        return false;
    }

    /// <summary>The game also uses this for the plus and minus keys.</summary>
    static bool ZoomKeys(GuiElementMap __instance, float zoomDiff)
    {
        // While the window is being made the game sets its first zoom this way
        if (!Globe.Enabled || __instance != view || Math.Abs(zoomDiff) > 0.3f) return true;
        if (!showing) return zoomDiff > 0 || !BackToGlobe(zoomDiff);
        ZoomBy(zoomDiff > 0 ? 1.25 : 0.8, view.Bounds.InnerWidth / 2, view.Bounds.InnerHeight / 2);
        return false;
    }

    static bool BackToGlobe(float zoomDiff)
    {
        if (view.ZoomLevel + zoomDiff >= Flat - 0.001) return false;
        var seen = view.CurrentBlockViewBounds;
        double middleZ = (seen.Z1 + seen.Z2) / 2;
        LookAt((seen.X1 + seen.X2) / 2, Globe.LidAt(middleZ) != 0 ? middleZ : GameMath.Clamp(middleZ, Globe.North, Globe.South - 1));
        showing = true;
        scale = Flat * 0.998;
        wantedScale = Flat;
        ZoomBy(0.8, view.Bounds.InnerWidth / 2, view.Bounds.InnerHeight / 2);
        return true;
    }

    static bool Turn(GuiElementMap __instance, MouseEvent args)
    {
        if (!OnGlobe(__instance)) return true;
        if (!__instance.IsDragingMap) return false;
        ref int x = ref PrevMouseX(__instance), y = ref PrevMouseY(__instance);
        Roll(args.X - x, args.Y - y);
        (x, y) = (args.X, args.Y);
        return false;
    }

    /// <summary>Turns the globe as if it was pulled along by so many pixels.</summary>
    static void Roll(double x, double y) =>
        TurnTo(picture.Longitude - x / picture.Radius / Math.Max(0.25, Math.Cos(picture.Latitude) * (1 - picture.Unwrap) + picture.Unwrap),
            picture.Latitude + y / picture.Radius / (1 + (picture.FlatTallness - 1) * picture.Unwrap));

    static bool Keys(GuiElementMap __instance, float deltaTime)
    {
        if (!OnGlobe(__instance)) return true;
        var player = capi.World.Player.Entity.Pos;
        __instance.prevPlayerPos.Set(player.X, player.Y, player.Z);
        var keys = capi.Input.KeyboardKeyStateRaw;
        int Pressed(GlKeys key) => keys[(int)key] ? 1 : 0;
        double step = 500 * Math.Min(deltaTime, 0.1f);
        int x = Pressed(GlKeys.Left) - Pressed(GlKeys.Right), y = Pressed(GlKeys.Up) - Pressed(GlKeys.Down);
        if (x != 0 || y != 0) Roll(x * step, y * step);
        return false;
    }

    /// <summary>The flat map goes on past the border, until the middle has crossed it.</summary>
    static void KeepOnGlobe(GuiElementMap __instance)
    {
        if (!Globe.Enabled || __instance != view || showing) return;
        var seen = view.CurrentBlockViewBounds;
        double middle = (seen.X1 + seen.X2) / 2;
        if (Globe.LidAt((seen.Z1 + seen.Z2) / 2) != 0) return;
        int laps = middle < Globe.West - 16 ? 1 : middle > Globe.East + 16 ? -1 : 0;
        if (laps != 0) seen.Translate(laps * Globe.Period, 0, 0);
    }

    static bool LookAtBlock(GuiElementMap __instance, BlockPos pos)
    {
        if (!OnGlobe(__instance)) return true;
        LookAt(pos.X, pos.Z);
        return false;
    }

    // ---- Where things are drawn, and what is under the mouse ----

    static bool WorldToView(GuiElementMap __instance, ref Vec3d worldPos, ref Vec2f viewPos)
    {
        if (!Globe.Enabled || worldPos == null) return true;
        if (OnGlobe(__instance))
        {
            var (longitude, latitude) = ToGlobe(worldPos.X, worldPos.Z);
            // On the picture that is there, so that players and waypoints don't slide over it
            (shown.Width > 0 ? shown : picture).SpotOf(longitude, latitude, out double x, out double y);
            viewPos.X = (float)x;
            viewPos.Y = (float)y;
            return false;
        }
        // On the flat map: the copy closest to what is being looked at
        var seen = __instance.CurrentBlockViewBounds;
        var step = Globe.StepTowards(worldPos.X, worldPos.Z, (seen.X1 + seen.X2) / 2, (seen.Z1 + seen.Z2) / 2);
        if (!step.IsNone) worldPos = new Vec3d(step.ToX(worldPos.X, worldPos.Z), worldPos.Y, step.ToZ(worldPos.X, worldPos.Z));
        return true;
    }

    static bool ViewToWorld(GuiElementMap __instance, Vec2f viewPos, ref Vec3d worldPos)
    {
        if (!OnGlobe(__instance) || worldPos == null) return true;
        // Next to the globe: take the middle, there is no better answer
        if (!picture.PlaceAt(viewPos.X, viewPos.Y, out double longitude, out double latitude)) (longitude, latitude) = (picture.Longitude, picture.Latitude);
        var (x, z) = ToWorld(longitude, latitude);
        worldPos.X = x;
        worldPos.Z = z;
        worldPos.Y = capi.World.BlockAccessor.GetRainMapHeightAt((int)x, (int)z);
        return false;
    }

    static void RealPlace(ref Vec3d worldPos)
    {
        if (!Globe.Enabled || worldPos == null || !Globe.IsCopy((int)worldPos.X, (int)worldPos.Z)) return;
        Globe.HomeStep(worldPos.X, worldPos.Z).Apply(worldPos);
    }

    // ---- Collecting the explored land. This all runs on the thread that makes the game's map ----

    static readonly HashSet<(int, int)> seenChunks = new();
    static Queue<FastVec2i> saved;
    static bool exploring;
    static long nextLook, nextSave;
    static readonly AccessTools.FieldRef<ChunkMapLayer, MapDB> Database = AccessTools.FieldRefAccess<ChunkMapLayer, MapDB>("mapdb");
    static readonly AccessTools.FieldRef<ChunkMapLayer, Dictionary<FastVec2i, MapPieceDB>> ToSave =
        AccessTools.FieldRefAccess<ChunkMapLayer, Dictionary<FastVec2i, MapPieceDB>>("toSaveList");
    static readonly AccessTools.FieldRef<ChunkMapLayer, bool> RealColors = AccessTools.FieldRefAccess<ChunkMapLayer, bool>("colorAccurate");

    static void Forget()
    {
        seenChunks.Clear();
        saved = null;
        exploring = false;
        nextLook = nextSave = 0;
    }

    static GlobeTiles Tiles()
    {
        // The map's own thread and the one that draws can both be first
        lock (seenChunks) return tiles ??= new GlobeTiles(Globe.Period, Globe.South - Globe.North, Globe.Islands ? Globe.Lid : 0);
    }

    static void Paint(int cx, int cz, int[] pixels)
    {
        if (pixels == null || pixels.Length != 1024) return;
        var home = Globe.HomeStep(cx * 32 + 16, cz * 32 + 16);
        int x = home.ChunkX(cx, cz) * 32, z = home.ChunkZ(cx, cz) * 32, lid = Globe.LidAt(z);
        if (lid == 0) z -= Globe.North;
        else
        {
            z -= Globe.LidNorth(lid > 0);
            if (z < 0 || z >= Globe.Lid || x < Globe.LidWest || x >= Globe.LidWest + Globe.Lid) return;
            // The lids are kept below the band
            z += Globe.South - Globe.North + (lid > 0 ? 0 : Globe.Lid);
        }
        Tiles().Paint(x - Globe.West, z, pixels, home.Turns);
    }

    static void ChunkDrawn(FastVec2i chunkPos, int[] __result)
    {
        if (Globe.Enabled && capi != null) Paint(chunkPos.X, chunkPos.Y, __result);
    }

    /// <summary>First what was explored before, then all land around the player, also when no map is open.</summary>
    static void Explore(ChunkMapLayer __instance)
    {
        var api = capi;
        if (!Globe.Enabled || exploring || api?.World?.Player?.Entity == null) return;
        exploring = true;
        try
        {
            if (!api.ModLoader.GetModSystem<WorldMapManager>().mapAllowedClient()) return;
            long start = Stopwatch.GetTimestamp();
            bool TimeLeft() => Stopwatch.GetElapsedTime(start).TotalMilliseconds < 8;

            var database = Database(__instance);
            // The game opens it a bit later than this begins
            if (database == null || Connection(database) == null) return;
            saved ??= SavedPieces(database);
            while (saved.Count > 0 && TimeLeft())
            {
                var coord = saved.Dequeue();
                if (!seenChunks.Contains((coord.X, coord.Y))) Paint(coord.X, coord.Y, database.GetMapPiece(coord)?.Pixels);
            }
            if (saved.Count > 0) return;

            var toSave = ToSave(__instance);
            long now = Environment.TickCount64;
            if (now >= nextLook)
            {
                var player = api.World.Player.Entity.Pos;
                int cx = (int)player.X / 32, cz = (int)player.Z / 32, reach = api.World.Player.WorldData.DesiredViewDistance / 32 + 1;
                bool done = true;
                for (int ring = 0; ring <= reach && done; ring++)
                {
                    for (int dx = -ring; dx <= ring && done; dx++)
                    {
                        for (int dz = -ring; dz <= ring; dz += Math.Abs(dx) == ring ? 1 : 2 * ring)
                        {
                            Look(__instance, toSave, new FastVec2i(cx + dx, cz + dz));
                            if (ring == 0) break;
                        }
                        done = TimeLeft();
                    }
                }
                if (done) nextLook = now + 1500;
            }
            // The game only saves its map once there are 100 new pieces, and loses the rest
            if (now >= nextSave && toSave.Count > 0)
            {
                nextSave = now + 10000;
                database.SetMapPieces(toSave);
                toSave.Clear();
            }
        }
        catch (Exception e)
        {
            // The map is not worth a crash. Try again after a while
            nextLook = Environment.TickCount64 + 30000;
            saved ??= new();
            api.Logger.Warning("[vsglobe] The globe map could not be updated: {0}", e);
        }
        finally
        {
            exploring = false;
        }
    }

    static void Look(ChunkMapLayer layer, Dictionary<FastVec2i, MapPieceDB> toSave, FastVec2i coord)
    {
        if (coord.X < 0 || coord.Y < 0 || seenChunks.Contains((coord.X, coord.Y))) return;
        var chunk = capi.World.BlockAccessor.GetMapChunk(coord.X, coord.Y);
        if (chunk == null) return;
        // Land that is just arriving or leaving has no heights, and the game's own map trips over that
        for (int i = 0; i < 4; i++)
        {
            var next = i == 0 ? chunk : capi.World.BlockAccessor.GetMapChunk(coord.X - (i & 1), coord.Y - (i >> 1));
            if (next != null && next.RainHeightMap == null) return;
        }
        int[] pixels;
        try { pixels = layer.GenerateChunkImage(coord, chunk, RealColors(layer)); }
        catch (NullReferenceException) { return; }
        if (pixels == null) return;
        seenChunks.Add((coord.X, coord.Y));
        toSave[coord] = new MapPieceDB { Pixels = pixels };
    }

    static readonly AccessTools.FieldRef<SQLiteDBConnection, SqliteConnection> Connection = AccessTools.FieldRefAccess<SQLiteDBConnection, SqliteConnection>("sqliteConn");

    static Queue<FastVec2i> SavedPieces(MapDB database)
    {
        var result = new Queue<FastVec2i>();
        using var command = Connection(database).CreateCommand();
        command.CommandText = "SELECT position FROM mappiece";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            long position = reader.GetInt64(0);
            result.Enqueue(new FastVec2i((int)(position & (1 << 27) - 1), (int)(position >> 27)));
        }
        return result;
    }

    [ThreadStatic] static bool askingOthers;

    /// <summary>For the flat map past the border: land that was only seen from the other side.</summary>
    static void PieceOfOtherCopy(MapDB __instance, FastVec2i chunkCoord, ref MapPieceDB __result)
    {
        if (__result != null || askingOthers || !Globe.Enabled) return;
        askingOthers = true;
        try
        {
            foreach (var step in Globe.ChunkCopies(chunkCoord.X, chunkCoord.Y))
            {
                var other = __instance.GetMapPiece(new FastVec2i(step.ChunkX(chunkCoord.X, chunkCoord.Y), step.ChunkZ(chunkCoord.X, chunkCoord.Y)));
                if (other?.Pixels == null) continue;
                var pixels = new int[1024];
                for (int i = 0; i < 1024; i++) pixels[MirrorSystem.Turned(i, step.Back.Turns)] = other.Pixels[i];
                __result = new MapPieceDB { Pixels = pixels };
                return;
            }
        }
        finally
        {
            askingOthers = false;
        }
    }
}
