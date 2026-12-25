using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace VSGlobe;

/// <summary>Makes something to draw of a <see cref="WideSquare"/>: one smooth cloth over all its points.</summary>
public static class WideMesher
{
    /// <summary>
    /// The points are counted in squares from the north western corner. What is behind the comma is the climate there, temperature along x
    /// and rain along z, in steps of 1/256. See farland.vsh.
    /// </summary>
    public static FarMesh Make(WideSquare from, int level, System.Func<int, FarLook> lookOf)
    {
        const int cells = WideSquare.Cells, points = WideSquare.Points;
        int cell = WideSquare.CellBlocks(level);
        var tops = new short[points * points];
        var looks = new FarLook[points * points];
        int highest = 0;
        for (int i = 0; i < tops.Length; i++)
        {
            looks[i] = Mixed(lookOf(from.Ground[i]), from.Wood[i] == 0 ? default : lookOf(from.Leaves[i]), from.Wood[i] / 255.0);
            tops[i] = from.Top[i];
        }
        bool Wet(int at) => looks[at].Kind == FarKind.Water;
        // Water is flat, so the corners of the land that touch it have to come down to it
        for (int z = 0; z < cells; z++)
        {
            for (int x = 0; x < cells; x++)
            {
                int at = z * points + x;
                if (!Wet(at)) continue;
                foreach (int corner in new[] { at, at + 1, at + points, at + points + 1 }) tops[corner] = Math.Min(tops[corner], from.Top[at]);
            }
        }

        var xyz = new List<float>(cells * cells * 12);
        var rgba = new List<byte>(cells * cells * 16);
        var flags = new List<int>(cells * cells * 4);
        var indices = new List<int>(cells * cells * 6);
        double steep = 16.0 * (3 + level) / cell;
        void Point(int x, int z, double y, in FarLook own, int flag)
        {
            int at = z * points + x;
            var look = Wet(at) == (own.Kind == FarKind.Water) ? looks[at] : own;
            xyz.Add(x + from.Warm[at] / 256f);
            xyz.Add((float)y);
            xyz.Add(z + from.Rain[at] / 256f);
            rgba.Add(look.R);
            rgba.Add(look.G);
            rgba.Add(look.B);
            rgba.Add(look.Tinted);
            flags.Add(flag);
        }
        int Flag(int x, int z, in FarLook look)
        {
            int at = z * points + x, slope = 0;
            if (look.Kind != FarKind.Water)
            {
                double east = (tops[at + 1] + tops[at + points + 1] - tops[at] - tops[at + points]) / 2.0, south = (tops[at + points] + tops[at + points + 1] - tops[at] - tops[at + 1]) / 2.0;
                slope = FarMesher.Slope((int)Math.Round(east * steep), (int)Math.Round(south * steep));
            }
            return look.Colors | slope | (look.Kind == FarKind.Water ? FarMesher.WaterFlag : 0) | (look.Leaves ? FarMesher.LeavesFlag : 0) | (look.Ice ? FarMesher.IceFlag : 0) | (look.Salt ? FarMesher.SaltFlag : 0);
        }
        void Quad(bool both = false)
        {
            int first = flags.Count - 4;
            foreach (int i in new[] { 0, 1, 2, 0, 2, 3 }) indices.Add(first + i);
            if (both) foreach (int i in new[] { 0, 2, 1, 0, 3, 2 }) indices.Add(first + i);
        }
        for (int z = 0; z < cells; z++)
        {
            for (int x = 0; x < cells; x++)
            {
                ref var own = ref looks[z * points + x];
                int flag = Flag(x, z, own);
                Point(x, z, tops[z * points + x], own, flag);
                Point(x, z + 1, tops[(z + 1) * points + x], own, flag);
                Point(x + 1, z + 1, tops[(z + 1) * points + x + 1], own, flag);
                Point(x + 1, z, tops[z * points + x + 1], own, flag);
                Quad();
                highest = Math.Max(highest, tops[z * points + x]);
            }
        }
        // The next one can have wider or smaller squares, so its edge is a bit higher or lower
        double down = Math.Max(6, cell / 8.0);
        for (int side = 0; side < 4; side++)
        {
            for (int i = 0; i < cells; i++)
            {
                var (ax, az, bx, bz) = side switch { 0 => (i, 0, i + 1, 0), 1 => (i, cells, i + 1, cells), 2 => (0, i, 0, i + 1), _ => (cells, i, cells, i + 1) };
                int cx = Math.Min(ax, cells - 1), cz = Math.Min(az, cells - 1);
                ref var own = ref looks[cz * points + cx];
                int flag = Flag(cx, cz, own);
                double a = tops[az * points + ax], b = tops[bz * points + bx];
                Point(ax, az, a, own, flag);
                Point(ax, az, a - down, own, flag);
                Point(bx, bz, b - down, own, flag);
                Point(bx, bz, b, own, flag);
                Quad(true);
            }
        }
        // From very far away, flat over the land, hundreds of cells are behind one dot of the screen. Then only this is left of them
        // Each corner has its own, so that you don't see where one square ends
        var average = new float[16];
        for (int corner = 0; corner < 4; corner++)
        {
            double red = 0, green = 0, blue = 0, tint = 0, land = 0;
            for (int z = 0; z < points; z++)
            {
                for (int x = 0; x < points; x++)
                {
                    int at = z * points + x;
                    if (Wet(at)) continue;
                    double near = (corner % 2 == 0 ? cells - x : x) * (corner < 2 ? cells - z : z) / (double)(cells * cells) + 0.0001;
                    near *= near;
                    (red, green, blue, tint, land) = (red + near * looks[at].R, green + near * looks[at].G, blue + near * looks[at].B, tint + near * looks[at].Tinted, land + near * 255);
                }
            }
            if (land > 0) (average[corner * 4], average[corner * 4 + 1], average[corner * 4 + 2], average[corner * 4 + 3]) = ((float)(red / land), (float)(green / land), (float)(blue / land), (float)(tint / land));
        }
        return new FarMesh { Average = average, Xyz = xyz.ToArray(), Rgba = rgba.ToArray(), Flags = flags.ToArray(), Indices = indices.ToArray(), Highest = highest + 1 };
    }

    /// <summary>From so far away a forest is a mix of leaves and the ground in between.</summary>
    static FarLook Mixed(FarLook ground, FarLook leaves, double part)
    {
        if (part <= 0 || leaves.Kind == FarKind.None || ground.Kind == FarKind.Water) return ground;
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * part);
        var look = part > 0.5 ? leaves : ground;
        look.Kind = FarKind.Ground;
        look.Leaves = false;
        (look.R, look.G, look.B, look.Tinted) = (Mix(ground.R, leaves.R), Mix(ground.G, leaves.G), Mix(ground.B, leaves.B), Mix(ground.Tinted, leaves.Tinted));
        return look;
    }
}

/// <summary>
/// The land from where far land ends up to the real horizon, on planets that are so big that this is a lot further. It lies in squares
/// that get twice as wide each time they are twice as far away. FarLand draws it, with the same shader.
/// </summary>
public sealed class WideView
{
    /// <summary>A square is used from so many times its own size away. Closer by, four smaller ones take its place.</summary>
    const double Near = 2;
    /// <summary>In blocks: nothing further away than this. The haze has hidden everything long before.</summary>
    const double Most = 180000;
    /// <summary>Mountains this high stick out from behind the horizon.</summary>
    const double Mountains = 110;
    const int MostAsked = 96;

    public readonly record struct Key(int Level, int X, int Z);

    sealed class Square
    {
        public WideSquare Land;
        public string[] Names;
        public MeshRef Mesh, Ready;
        public int Highest, Tries;
        public float[] Average;
        public long Asked = -100000, Used;
        public bool Waiting;
    }

    readonly ICoreClientAPI capi;
    readonly IClientNetworkChannel channel;
    readonly Dictionary<Key, Square> squares = new();
    readonly List<Key> drawing = new(), wanted = new();
    readonly HashSet<Key> asking = new();
    System.Func<string, FarLook> lookOf;
    Action<Action> inBackground, onGameThread;
    int lid;
    long lastTick, lastAnswer;
    double covered, lastX = double.NaN;
    int laps;
    bool told;

    /// <summary>The colours that the view from space shows close by: one with small pixels and one with big ones.</summary>
    internal readonly NearMap Close, Small, Big;

    /// <summary>The one of the world that is open.</summary>
    internal static WideView Current { get; private set; }

    public WideView(ICoreClientAPI capi)
    {
        this.capi = capi;
        channel = capi.Network.RegisterChannel(WideLand.Channel).RegisterMessageType<WideRequest>().RegisterMessageType<WideReply>().SetMessageHandler<WideReply>(OnReply);
        (Close, Small, Big) = (new NearMap(this), new NearMap(this), new NearMap(this));
    }

    internal void Start(System.Func<string, FarLook> looks, Action<Action> background, Action<Action> gameThread)
    {
        (lookOf, inBackground, onGameThread) = (looks, background, gameThread);
        Current = this;
    }

    internal void Stop()
    {
        if (Current == this) Current = null;
        foreach (var square in squares.Values) square.Mesh?.Dispose();
        squares.Clear();
        asking.Clear();
        drawing.Clear();
        Close.Free();
        Small.Free();
        Big.Free();
        covered = Edge = 0;
        pickedAt = 0;
        (lastX, laps, told) = (double.NaN, 0, false);
        lookOf = null;
    }

    /// <summary>In blocks: up to where there is land now. 0 while there is none.</summary>
    public float Edge { get; private set; }
    public int Count => drawing.Count;

    /// <summary>How far away the highest mountains can still be in sight.</summary>
    public static double Range(double height, int around)
    {
        double twice = around / Math.PI;
        return Math.Min(Math.Min(Most, around / 8.0), 1.05 * (Math.Sqrt(twice * Math.Max(height, 2)) + Math.Sqrt(twice * Mountains)));
    }

    /// <summary>
    /// Which squares there are to see from a place. Where bigger ones are used only until the smaller ones are there, ready says which
    /// are. Returns up to where everything is there.
    /// </summary>
    /// <param name="under">Up to here far land covers it, so it doesn't have to be fine.</param>
    public static double Pick(double x, double z, double range, double under, System.Func<Key, bool> ready, List<Key> into)
    {
        double until = range;
        int top = 0;
        while (top < WideSquare.Levels - 1 && WideSquare.Blocks(top) * Near < range) top++;
        int size = WideSquare.Blocks(top);
        for (int sz = (int)Math.Floor((z - range) / size); sz * (double)size < z + range; sz++)
        {
            for (int sx = (int)Math.Floor((x - range) / size); sx * (double)size < x + range; sx++) Look(new Key(top, sx, sz));
        }
        return until;

        bool Look(Key key)
        {
            double size = WideSquare.Blocks(key.Level), dx = Math.Abs((key.X + 0.5) * size - x), dz = Math.Abs((key.Z + 0.5) * size - z), half = size / 2;
            double nearest = Math.Sqrt(Math.Pow(Math.Max(0, dx - half), 2) + Math.Pow(Math.Max(0, dz - half), 2)), furthest = Math.Sqrt(Math.Pow(dx + half, 2) + Math.Pow(dz + half, 2));
            if (nearest > range) return true;
            bool here = ready(key);
            if (key.Level > 0 && nearest < Near * size && !(key.Level <= 2 && furthest < 0.75 * under))
            {
                int before = into.Count;
                bool all = true;
                double untilBefore = until;
                for (int i = 0; i < 4; i++) all &= Look(new Key(key.Level - 1, key.X * 2 + (i & 1), key.Z * 2 + (i >> 1)));
                if (all) return true;
                if (!here) return false;
                until = untilBefore;
                into.RemoveRange(before, into.Count - before);
                into.Add(key);
                return true;
            }
            if (here) into.Add(key);
            else until = Math.Min(until, nearest);
            return here;
        }
    }

    long pickedAt;
    double pickedX, pickedZ;

    /// <summary>In every frame, before drawing.</summary>
    /// <param name="under">Up to where there is far land.</param>
    internal void Look(double x, double z, double height, float under)
    {
        double range = !Possible || under <= 0 ? 0 : Range(height, Globe.Period);
        if (range < under * 1.15)
        {
            drawing.Clear();
            (Edge, pickedAt) = (0, 0);
            return;
        }
        int here = Globe.LidAt(z);
        if (here != lid)
        {
            // From there everything is counted in another way
            foreach (var square in squares.Values) square.Mesh?.Dispose();
            squares.Clear();
            asking.Clear();
            drawing.Clear();
            (lid, Edge, pickedAt) = (here, 0, 0);
        }
        long now = capi.ElapsedMilliseconds;
        x = Unrolled(x, here == 0);
        // Hardly anything changes from one frame to the next
        if (pickedAt == 0 || now - pickedAt >= 50 || Math.Abs(x - pickedX) >= 8 || Math.Abs(z - pickedZ) >= 8)
        {
            (pickedAt, pickedX, pickedZ) = (now, x, z);
            drawing.Clear();
            wanted.Clear();
            covered = Pick(x, z, range, under, key =>
            {
                if (squares.TryGetValue(key, out var square))
                {
                    square.Used = now;
                    if (square.Mesh != null) return true;
                }
                wanted.Add(key);
                return false;
            }, drawing);
        }
        if (!told && covered >= range)
        {
            told = true;
            capi.Logger.Notification("[vsglobe] There is land up to the horizon now, {0:0} blocks away, in {1} squares", range, drawing.Count);
        }
        // Not all at once, or it would jump
        double to = covered < under * 1.15 ? 0 : covered;
        Edge = to == 0 ? 0 : Edge == 0 ? (float)Math.Min(to, under * 1.15) : Edge > to ? (float)to : (float)Math.Min(to, Edge * 1.02);
        if (now - lastTick < 100) return;
        lastTick = now;
        Pictures(x, z, height, now);
        Ask(now);
        Forget(now);
    }

    /// <summary>Whether this planet has a wide view, also when it isn't there yet.</summary>
    internal bool Possible => lookOf != null && WideLand.Fits && FarLand.Ahead && channel.Connected;

    /// <summary>Instead of <see cref="Look"/>, while only the view from space is drawn.</summary>
    internal void LookFromSpace(double x, double z, double height)
    {
        long now = capi.ElapsedMilliseconds;
        if (!Possible || now - lastTick < 100 || Globe.LidAt(z) != lid) return;
        lastTick = now;
        x = Unrolled(x, lid == 0);
        wanted.Clear();
        Pictures(x, z, height, now);
        Ask(now);
        Forget(now);
    }

    /// <summary>
    /// Counts on past the east and west border, as if the map never ended. So after crossing it all squares are still in the same place.
    /// </summary>
    double Unrolled(double x, bool band)
    {
        if (!band || double.IsNaN(lastX)) laps = 0;
        else if (Math.Abs(x - lastX) > Globe.Period / 2) laps += x < lastX ? 1 : -1;
        // Somebody who goes around and around
        if (Math.Abs(laps) > 5) laps = 0;
        lastX = band ? x : double.NaN;
        return x + laps * (double)Globe.Period;
    }

    void Pictures(double x, double z, double height, long now)
    {
        // In time, because making the pictures takes a moment
        if (height > 350 && lid == 0)
        {
            int big = WideSquare.Levels - 1;
            while (big > 3 && (long)WideSquare.Blocks(big) * NearMap.Squares > Globe.Period / 2) big--;
            Big.Look(big, x, z, now);
            Small.Look(big - 3, x, z, now);
            if (height < 3000 && big > 3) Close.Look(0, x, z, now);
        }
    }

    void Ask(long now)
    {
        // Something can get lost. And the server may not know yet what the land is like
        if (asking.Count > 0 && now - lastAnswer > 15000)
        {
            asking.Clear();
            lastAnswer = now;
        }
        if (asking.Count > MostAsked / 2) return;
        // First everything roughly
        wanted.Sort((a, b) => b.Level - a.Level);
        var some = new List<int>();
        foreach (var key in wanted)
        {
            if (asking.Count >= MostAsked) break;
            if (asking.Contains(key)) continue;
            if (!squares.TryGetValue(key, out var square)) squares[key] = square = new Square();
            square.Used = now;
            if (square.Waiting || square.Land != null || now - square.Asked < 15000 * Math.Min(square.Tries, 8)) continue;
            square.Asked = now;
            square.Tries++;
            asking.Add(key);
            some.AddRange(new[] { key.Level, key.X, key.Z });
        }
        if (some.Count == 0) return;
        if (asking.Count * 3 == some.Count) lastAnswer = now;
        channel.SendPacket(new WideRequest { Squares = some.ToArray(), Lid = lid });
    }

    void Forget(long now)
    {
        if (squares.Count < 600) return;
        List<Key> old = null;
        foreach (var (key, square) in squares) if (now - square.Used > 60000 && !square.Waiting) (old ??= new()).Add(key);
        if (old == null) return;
        foreach (var key in old)
        {
            squares[key].Mesh?.Dispose();
            squares.Remove(key);
        }
    }

    void OnReply(WideReply reply)
    {
        var key = new Key(reply.Level, reply.X, reply.Z);
        lastAnswer = capi.ElapsedMilliseconds;
        asking.Remove(key);
        if (lookOf is not { } looks || reply.Lid != lid || !squares.TryGetValue(key, out var square) || square.Waiting || square.Mesh != null) return;
        square.Waiting = true;
        inBackground(() =>
        {
            WideSquare land = null;
            FarMesh mesh = null;
            try
            {
                land = WideSquare.Read(reply.Data);
                var known = Array.ConvertAll(reply.Names, name => name.Length == 0 ? default : looks(name));
                land.WetGrounds = Array.ConvertAll(known, look => look.Kind == FarKind.Water);
                mesh = WideMesher.Make(land, reply.Level, i => known[i]);
            }
            finally
            {
                onGameThread(() =>
                {
                    square.Waiting = false;
                    if (mesh == null || lookOf == null || !squares.TryGetValue(key, out var still) || still != square) return;
                    (square.Land, square.Names, square.Highest, square.Average) = (land, reply.Names, mesh.Highest, mesh.Average);
                    square.Mesh = capi.Render.UploadMesh(FarLand.ToGame(mesh));
                });
            }
        });
    }

    /// <summary>What is known of a square, and asks for it when that is nothing.</summary>
    WideSquare LandOf(Key key, long now)
    {
        if (squares.TryGetValue(key, out var square) && square.Land != null)
        {
            square.Used = now;
            return square.Land;
        }
        wanted.Add(key);
        return null;
    }

    /// <summary>With the shader of far land in use. The furthest first, for when it can't measure how far away they are.</summary>
    internal void Draw(IShaderProgram shader, double cameraX, double cameraY, double cameraZ, System.Func<float, float, float, double, bool> canSee)
    {
        if (drawing.Count == 0) return;
        cameraX += laps * (double)Globe.Period;
        double Away(Key key)
        {
            double size = WideSquare.Blocks(key.Level), dx = (key.X + 0.5) * size - cameraX, dz = (key.Z + 0.5) * size - cameraZ;
            return dx * dx + dz * dz;
        }
        drawing.Sort((a, b) => Away(b).CompareTo(Away(a)));
        shader.Uniform("turn", new Vec2f(1, 0));
        shader.Uniform("leftEnd", new Vec4f(0, 0, 1, 0));
        shader.Uniform("rightEnd", new Vec4f(0, 0, 1, 0));
        shader.Uniform("bandEnd", new Vec4f(0, 0, 1, 0));
        foreach (var key in drawing)
        {
            if (!squares.TryGetValue(key, out var square) || square.Mesh == null) continue;
            int size = WideSquare.Blocks(key.Level);
            float x = (float)((key.X + 0.5) * size - cameraX), z = (float)((key.Z + 0.5) * size - cameraZ);
            if (!canSee(x, z, size, square.Highest)) continue;
            shader.Uniform("wideCell", (float)WideSquare.CellBlocks(key.Level));
            shader.Uniform("size", (float)size);
            shader.UniformMatrix("average", square.Average);
            shader.Uniform("middle", new Vec3f(x, (float)-cameraY, z));
            FastMesh.Draw(square.Mesh, ref square.Ready);
        }
        FastMesh.Done();
        shader.Uniform("wideCell", 0f);
    }

    /// <summary>The colours of the land around you, for the view from space. The picture of the whole planet has one pixel for many kilometres.</summary>
    internal sealed class NearMap
    {
        public const int Squares = 8;
        const int Side = Squares * WideSquare.Cells;

        readonly WideView from;
        LoadedTexture picture;
        int[] made;
        int level = -1, west, north, known = -1;
        (int Level, int West, int North) shown = (-1, 0, 0);
        bool busy;
        long lastMade;

        public NearMap(WideView from) => this.from = from;

        public int Texture => picture?.TextureId ?? 0;

        /// <summary>Where its middle is, seen from the camera, and how wide it is. 0 wide is none.</summary>
        public Vec3f Place(double x, double z)
        {
            if (shown.Level < 0 || from.lid != 0) return new Vec3f();
            int size = WideSquare.Blocks(shown.Level);
            x += from.laps * (double)Globe.Period;
            return new Vec3f((float)((shown.West + Squares / 2) * (double)size - x), (float)((shown.North + Squares / 2) * (double)size - z), Squares * size);
        }

        public void Look(int wantedLevel, double x, double z, long now)
        {
            int size = WideSquare.Blocks(wantedLevel), w = (int)Math.Round(x / size) - Squares / 2, n = (int)Math.Round(z / size) - Squares / 2;
            if ((wantedLevel, w, n) != (level, west, north)) (level, west, north, known) = (wantedLevel, w, n, 0);
            var parts = new WideSquare[Squares * Squares];
            int found = 0;
            for (int i = 0; i < parts.Length; i++) if ((parts[i] = from.LandOf(new Key(level, west + i % Squares, north + i / Squares), now)) != null) found++;
            // What is missing would be a hole
            if (busy || found < parts.Length || known == found) return;
            (busy, known) = (true, found);
            int sea = from.capi.World.SeaLevel, height = from.capi.World.BlockAccessor.MapSizeY, cell = WideSquare.CellBlocks(level);
            var place = (level, west, north);
            Task.Run(() =>
            {
                var pixels = new int[Side * Side];
                for (int i = 0; i < pixels.Length; i++)
                {
                    int px = i % Side, pz = i / Side;
                    var part = parts[pz / WideSquare.Cells * Squares + px / WideSquare.Cells];
                    pixels[i] = Pixel(part, px % WideSquare.Cells, pz % WideSquare.Cells, sea, height, cell);
                }
                from.onGameThread?.Invoke(() =>
                {
                    busy = false;
                    if (from.lookOf == null) return;
                    made = pixels;
                    picture ??= new LoadedTexture(from.capi);
                    (picture.Width, picture.Height) = (Side, Side);
                    from.capi.Render.LoadOrUpdateTextureFromRgba(made, true, 0, ref picture);
                    made = null;
                    // From high up a dot covers many of its pixels
                    GL.BindTexture(TextureTarget.Texture2D, picture.TextureId);
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                    GL.BindTexture(TextureTarget.Texture2D, 0);
                    shown = place;
                });
            });
        }

        public static int Pixel(WideSquare part, int x, int z, int sea, int height, int cell)
        {
            int at = z * WideSquare.Points + x;
            bool wet = part.WetGrounds is { } kinds && part.Ground[at] < kinds.Length && kinds[part.Ground[at]];
            return SeedLand.ForSpace(wet ? sea - 10 : part.Top[at] - 1, part.Top[x == 0 ? at + 1 : at - 1] - 1, x == 0, part.Warm[at], part.Rain[at], sea, height - sea, cell);
        }

        public void Free()
        {
            picture?.Dispose();
            picture = null;
            (shown, level, known, busy) = ((-1, 0, 0), -1, -1, false);
        }
    }
}
