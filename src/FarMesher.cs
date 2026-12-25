using System;
using System.Collections.Generic;

namespace VSGlobe;

// Merging equal faces into big ones is how Distant Vistas does it, see FarSection.cs.

/// <summary>The points of a square of far land, ready for the graphics card.</summary>
public sealed class FarMesh
{
    public float[] Xyz;
    /// <summary>Colour, and how much of it changes with the climate and season.</summary>
    public byte[] Rgba;
    /// <summary>The game's number for its climate and season colours, and from bit 16 the side and kind.</summary>
    public int[] Flags;
    public int[] Indices;
    public int Highest;
    /// <summary>The colours of all its land mixed together for each corner, north west, north east, south west and south east. Only for the squares of WideView.</summary>
    public float[] Average;
    public int Quads => Indices.Length / 6;
}

/// <summary>How a kind of block looks from far away.</summary>
public struct FarLook
{
    public byte R, G, B;
    public byte Tinted;
    /// <summary>The same for its sides. Grass only hangs over the upper edge there.</summary>
    public byte SideR, SideG, SideB, SideTinted;
    /// <summary>The lowest 13 bits of what the game's own shaders call colormapData.</summary>
    public int Colors;
    public FarKind Kind;
    public bool Leaves;
    /// <summary>Water that was frozen when it was seen.</summary>
    public bool Ice;
    /// <summary>Doesn't freeze.</summary>
    public bool Salt;
}

public static class FarMesher
{
    public const int Up = 0, North = 1, East = 2, South = 3, West = 4;
    public const int WaterFlag = 1 << 19, LeavesFlag = 1 << 20, IceFlag = 1 << 21, SaltFlag = 1 << 22, SunkFlag = 1 << 23;

    /// <summary>
    /// How steep the ground is towards the east and the south, in sixteenths, for the light on it. Both lie from -15 to 15, and
    /// take the bits that nothing else uses: 24 to 28, and 29 to 31 with 13 and 14.
    /// </summary>
    public static int Slope(int east, int south)
    {
        int x = Math.Clamp(east, -15, 15) + 16, z = Math.Clamp(south, -15, 15) + 16;
        return x << 24 | (z & 7) << 29 | z >> 3 << 13;
    }

    /// <summary>Over this many blocks to both sides, so that small steps look like the slope they are part of.</summary>
    const int SlopeOver = 8;

    /// <summary>
    /// A square next to one with bigger cells doesn't fit exactly, so at the edges the sides go down this many cells
    /// further than you should be able to see.
    /// </summary>
    const int Skirt = 3;

    /// <summary>
    /// In blocks: no face is longer. The curve only moves the corners, so a long side would cut below the smaller ones
    /// next to it, and the sky shines through in between. Close by, where far land dips below the game's own, it has to be shorter.
    /// </summary>
    static int Longest(int level) => level == 0 ? 16 : 64;

    readonly record struct Wall(int Side, int Line, int Along, int Top, int Bottom, int Block);

    /// <summary>
    /// The cells of a square and a few around it, each with what you see there from the top down. With fine cells of one block they
    /// come from the ones of two blocks: what was seen stays, and the ground in between goes up or down evenly.
    /// </summary>
    sealed class Grid
    {
        public readonly int Side, Step, Pad;
        readonly int wide;
        readonly int[] start;
        readonly List<ulong> runs;
        readonly bool[] known;

        public bool Known(int x, int z) => known[(z + Pad) * wide + x + Pad];
        public ReadOnlySpan<ulong> At(int x, int z)
        {
            int cell = (z + Pad) * wide + x + Pad;
            return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(runs)[start[cell]..start[cell + 1]];
        }

        public Grid(int level, FarPiece[] self, FarPiece[][] around, FarLook[] looks, bool fine)
        {
            const int cells = FarSection.Side;
            int step = FarSection.CellBlocks(level), pad = SlopeOver / step, times = fine ? step : 1;
            (Side, Step, Pad) = (cells * times, step / times, pad * times);
            wide = Side + 2 * Pad;
            start = new int[wide * wide + 1];
            known = new bool[wide * wide];
            runs = new List<ulong>(wide * wide * 3);

            ReadOnlySpan<ulong> Cell(int x, int z, out bool there)
            {
                there = false;
                bool besideX = x < 0 || x >= cells, besideZ = z < 0 || z >= cells;
                if (besideX && besideZ) return default;
                var pieces = z < 0 ? around[North - 1] : z >= cells ? around[South - 1] : x < 0 ? around[West - 1] : x >= cells ? around[East - 1] : self;
                return pieces == null ? default : CellOf(pieces, level, (x + cells) % cells, (z + cells) % cells, out there);
            }
            // For fine cells: how high the ground is, 0 for water and what isn't known
            int coarse = cells + 2 * pad;
            var ground = new int[fine ? coarse * coarse : 0];
            var crown = new int[ground.Length];
            for (int i = 0; i < ground.Length; i++)
            {
                var here = Cell(i % coarse - pad, i / coarse - pad, out _);
                int first = FirstGround(here, looks);
                if (first < here.Length && looks[FarPiece.Block(here[first])].Kind == FarKind.Ground) ground[i] = FarPiece.Top(here[first]);
                if (first > 0) crown[i] = FarPiece.Top(here[0]);
            }
            int GroundAt(int x, int z, int own) => x < coarse && z < coarse && ground[z * coarse + x] is > 0 and var top && Math.Abs(top - own) <= Cliff ? top : own;

            for (int cell = 0; cell < wide * wide; cell++)
            {
                int x = cell % wide / times, z = cell / wide / times, subX = cell % wide % times, subZ = cell / wide % times;
                var here = Cell(x - pad, z - pad, out known[cell]);
                int own = fine ? ground[z * coarse + x] : 0, up = 0, over = 0;
                bool bare = false;
                if (fine && subX + subZ > 0)
                {
                    if (own > 0)
                    {
                        int a = subX > 0 ? GroundAt(x + 1, z, own) : own, b = subZ > 0 ? GroundAt(x, z + 1, own) : own;
                        up = (subX > 0 && subZ > 0 ? (own + a + b + GroundAt(x + 1, z + 1, own) + 2) / 4 : (a + b + 1) / 2) - own;
                    }
                    int tree = crown[z * coarse + x];
                    if (tree > 0)
                    {
                        // Only a tree here when there is also one in the next cell, so trunks are one block and crowns are round
                        int sum = 0, count = 0, asked = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            int atX = x + (i & 1), atZ = z + (i >> 1);
                            if ((i & 1) > subX || i >> 1 > subZ || atX >= coarse || atZ >= coarse) continue;
                            asked++;
                            int there = crown[atZ * coarse + atX];
                            if (there == 0) continue;
                            count++;
                            sum += Math.Clamp(there - tree, -Cliff, Cliff);
                        }
                        bare = count < Math.Min(asked, 3);
                        over = bare ? 0 : sum / count;
                    }
                }
                if (up == 0 && over == 0 && !bare) foreach (ulong run in here) runs.Add(run);
                else
                {
                    bool below = false;
                    foreach (ulong run in here)
                    {
                        int block = FarPiece.Block(run), top = FarPiece.Top(run), bottom = FarPiece.Bottom(run);
                        if (!below && looks[block].Kind == FarKind.Thing)
                        {
                            if (bare) continue;
                            // Down to the new ground if it stood on the old one
                            bottom = bottom == own ? own + up : Math.Max(bottom + over, own + up);
                            if (top + over > bottom) runs.Add(FarPiece.Pack(block, top + over, bottom));
                            continue;
                        }
                        below = true;
                        if (bottom > 1) bottom = Math.Max(1, bottom + up);
                        top += up;
                        if (top > bottom) runs.Add(FarPiece.Pack(block, top, bottom));
                    }
                }
                start[cell + 1] = runs.Count;
            }
        }
    }

    /// <summary>In blocks, between two cells of two blocks: steeper ground than this stays a wall.</summary>
    const int Cliff = 6;

    /// <summary>Which run is the ground or the water, below what stands on it. The number of runs when there is none.</summary>
    static int FirstGround(ReadOnlySpan<ulong> runs, FarLook[] looks)
    {
        int first = 0;
        while (first < runs.Length && looks[FarPiece.Block(runs[first])].Kind == FarKind.Thing) first++;
        return first;
    }

    /// <summary>The four around it are north, east, south and west, or null. Fine is only for level 0: cells of one block, as big as the game's own.</summary>
    public static FarMesh Make(int level, FarPiece[] self, FarPiece[][] around, FarLook[] looks, bool fine = false)
    {
        fine &= level == 0;
        var grid = new Grid(level, self, around, looks, fine);
        int side = grid.Side, step = grid.Step, longest = Longest(level) / step;
        var xyz = new List<float>(8192);
        var rgba = new List<byte>(8192);
        var flags = new List<int>(4096);
        var indices = new List<int>(8192);
        int highest = 0;

        // The light on far land goes by the slope of the ground, without what stands on it
        int far = grid.Pad, row = side + 2 * far;
        var ground = new int[row * row];
        for (int i = 0; i < ground.Length; i++)
        {
            var runs = grid.At(i % row - far, i / row - far);
            int first = FirstGround(runs, looks);
            if (first < runs.Length) ground[i] = FarPiece.Top(runs[first]);
        }
        int GroundOf(int x, int z) => ground[(z + far) * row + x + far];

        // Walls first, and note the tops
        var walls = new List<Wall>(4096);
        var tops = new List<int[]>();
        Span<int> nextTo = stackalloc int[5];
        for (int z = 0; z < side; z++)
        {
            for (int x = 0; x < side; x++)
            {
                if (!grid.Known(x, z)) continue;
                var runs = grid.At(x, z);
                int layer = 0, first = FirstGround(runs, looks);
                nextTo[North] = GroundOf(x, z - 1);
                nextTo[East] = GroundOf(x + 1, z);
                nextTo[South] = GroundOf(x, z + 1);
                nextTo[West] = GroundOf(x - 1, z);
                for (int i = 0; i < runs.Length; i++)
                {
                    int top = FarPiece.Top(runs[i]), bottom = FarPiece.Bottom(runs[i]), block = FarPiece.Block(runs[i]);
                    if (i == 0) highest = Math.Max(highest, top);
                    if (i == 0 || FarPiece.Bottom(runs[i - 1]) > top)
                    {
                        while (tops.Count <= layer) tops.Add(new int[side * side * 2]);
                        tops[layer][(z * side + x) * 2] = top;
                        tops[layer][(z * side + x) * 2 + 1] = block;
                        layer++;
                    }
                    for (int s = 1; s <= 4; s++)
                    {
                        // A step of a big cell stands for many small ones, and all of those have grass on top. So what lies below that
                        // only shows where it is too steep for that
                        bool gentle = step > 1 && i >= first && looks[FarPiece.Block(runs[first])].Kind == FarKind.Ground && nextTo[s] > 0 && FarPiece.Top(runs[first]) - nextTo[s] <= 5 * step / 2;
                        if (!gentle) AddWalls(walls, grid, x, z, s, top, bottom, block, i == 0);
                        else if (i == first) AddWalls(walls, grid, x, z, s, top, FarPiece.Bottom(runs[^1]), block, i == 0);
                    }
                }
            }
        }

        int Steep(int x, int z, bool south)
        {
            int here = GroundOf(x, z), less = south ? GroundOf(x, z - far) : GroundOf(x - far, z), more = south ? GroundOf(x, z + far) : GroundOf(x + far, z);
            int over = (less == 0 ? 0 : SlopeOver) + (more == 0 ? 0 : SlopeOver);
            return over == 0 ? 0 : (int)Math.Round(((more == 0 ? here : more) - (less == 0 ? here : less)) * 16.0 / over);
        }
        var slopes = new int[side * side];
        for (int i = 0; i < slopes.Length; i++) if (GroundOf(i % side, i / side) != 0) slopes[i] = Slope(Steep(i % side, i / side, false), Steep(i % side, i / side, true));

        void Quad(int block, int facing, int slope, float x1, float y1, float z1, float x2, float y2, float z2, float x3, float y3, float z3, float x4, float y4, float z4)
        {
            int first = xyz.Count / 3;
            foreach (float v in stackalloc[] { x1, y1, z1, x2, y2, z2, x3, y3, z3, x4, y4, z4 }) xyz.Add(v);
            var look = looks[block];
            int flag = look.Colors | slope | facing << 16 | (look.Kind == FarKind.Water ? WaterFlag : 0) | (look.Leaves ? LeavesFlag : 0) | (look.Ice ? IceFlag : 0) | (look.Salt ? SaltFlag : 0);
            for (int i = 0; i < 4; i++)
            {
                rgba.Add(facing == Up ? look.R : look.SideR);
                rgba.Add(facing == Up ? look.G : look.SideG);
                rgba.Add(facing == Up ? look.B : look.SideB);
                rgba.Add(facing == Up ? look.Tinted : look.SideTinted);
                flags.Add(flag);
            }
            foreach (int i in stackalloc[] { 0, 1, 2, 0, 2, 3 }) indices.Add(first + i);
        }

        foreach (var layer in tops)
        {
            for (int z = 0; z < side; z++)
            {
                for (int x = 0; x < side; x++)
                {
                    int at = (z * side + x) * 2, top = layer[at], block = layer[at + 1], slope = slopes[at / 2];
                    if (top == 0) continue;
                    int wide = 1, deep = 1;
                    bool Same(int cx, int cz) => layer[(cz * side + cx) * 2] == top && layer[(cz * side + cx) * 2 + 1] == block && slopes[cz * side + cx] == slope;
                    while ((x + wide) % longest != 0 && Same(x + wide, z)) wide++;
                    while ((z + deep) % longest != 0)
                    {
                        int fits = 0;
                        while (fits < wide && Same(x + fits, z + deep)) fits++;
                        if (fits < wide) break;
                        deep++;
                    }
                    for (int cz = z; cz < z + deep; cz++)
                    {
                        for (int cx = x; cx < x + wide; cx++) layer[(cz * side + cx) * 2] = 0;
                    }
                    float x1 = x * step, x2 = (x + wide) * step, z1 = z * step, z2 = (z + deep) * step;
                    Quad(block, Up, slope, x1, top, z1, x1, top, z2, x2, top, z2, x2, top, z1);
                }
            }
        }

        walls.Sort((a, b) =>
        {
            int c = a.Side.CompareTo(b.Side);
            if (c == 0) c = a.Line.CompareTo(b.Line);
            if (c == 0) c = a.Top.CompareTo(b.Top);
            if (c == 0) c = a.Bottom.CompareTo(b.Bottom);
            if (c == 0) c = a.Block.CompareTo(b.Block);
            return c != 0 ? c : a.Along.CompareTo(b.Along);
        });
        int flat = Slope(0, 0);
        for (int i = 0; i < walls.Count;)
        {
            var wall = walls[i];
            int count = 1;
            while ((wall.Along + count) % longest != 0 && i + count < walls.Count && walls[i + count] == wall with { Along = wall.Along + count }) count++;
            i += count;
            float from = wall.Along * step, to = (wall.Along + count) * step, top = wall.Top, bottom = wall.Bottom;
            float line = (wall.Line + (wall.Side is East or South ? 1 : 0)) * step;
            switch (wall.Side)
            {
                case North: Quad(wall.Block, North, flat, to, bottom, line, from, bottom, line, from, top, line, to, top, line); break;
                case South: Quad(wall.Block, South, flat, from, bottom, line, to, bottom, line, to, top, line, from, top, line); break;
                case East: Quad(wall.Block, East, flat, line, bottom, to, line, bottom, from, line, top, from, line, top, to); break;
                default: Quad(wall.Block, West, flat, line, bottom, from, line, bottom, to, line, top, to, line, top, from); break;
            }
        }
        return new FarMesh { Xyz = xyz.ToArray(), Rgba = rgba.ToArray(), Flags = flags.ToArray(), Indices = indices.ToArray(), Highest = highest };
    }

    static ReadOnlySpan<ulong> CellOf(FarPiece[] pieces, int level, int x, int z, out bool known)
    {
        int cells = 16 >> level;
        var piece = pieces[z / cells * FarSection.Chunks(level) + x / cells];
        known = piece != null;
        return known ? piece.Cell(z % cells * cells + x % cells) : default;
    }

    /// <summary>The parts of one side of a run that the land next to it doesn't hide.</summary>
    static void AddWalls(List<Wall> walls, Grid grid, int x, int z, int side, int top, int bottom, int block, bool highest)
    {
        int nx = x + (side == East ? 1 : side == West ? -1 : 0), nz = z + (side == South ? 1 : side == North ? -1 : 0);
        bool atEdge = nx < 0 || nz < 0 || nx >= grid.Side || nz >= grid.Side;
        int line = side is East or West ? x : z, along = side is East or West ? z : x;
        int skirt = Skirt * Math.Max(2, grid.Step);
        if (!grid.Known(nx, nz))
        {
            // Nobody knows what is there. A short edge looks better than a cliff to the bottom of the world
            if (highest) walls.Add(new Wall(side, line, along, top, Math.Max(bottom, top - 2 * skirt), block));
            return;
        }
        int open = top;
        foreach (ulong run in grid.At(nx, nz))
        {
            int coverTop = FarPiece.Top(run) - (atEdge ? skirt : 0), coverBottom = FarPiece.Bottom(run);
            if (coverTop <= bottom) break;
            if (coverBottom >= open || coverTop <= coverBottom) continue;
            if (coverTop < open) walls.Add(new Wall(side, line, along, open, coverTop, block));
            open = coverBottom;
            if (open <= bottom) return;
        }
        if (open > bottom) walls.Add(new Wall(side, line, along, open, bottom, block));
    }
}
