using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace VSGlobe;

// The way far land is kept, as columns of runs in bigger and bigger cells, and merging equal faces, comes
// from Distant Vistas (github.com/leroysquad/DistantVistas), MIT License, Copyright (c) 2026 AliasFactory.
// See THIRD-PARTY.md for the license.

/// <summary>
/// The far land of one chunk column at one level. It never changes, it only gets replaced, so other threads can
/// read it. Each cell holds what you would see from far away, from the top down.
/// </summary>
public sealed class FarPiece
{
    public readonly ulong[] Runs;
    /// <summary>Where the runs of each cell start, and at the end how many there are.</summary>
    public readonly ushort[] Start;
    /// <summary>Made ahead of time, before anybody was there. The real land takes its place.</summary>
    public bool Sketch { get; init; }

    public FarPiece(ulong[] runs, ushort[] start)
    {
        Runs = runs;
        Start = start;
    }

    public ReadOnlySpan<ulong> Cell(int cell) => Runs.AsSpan(Start[cell], Start[cell + 1] - Start[cell]);

    /// <summary>One kind of block from Bottom up to just below Top.</summary>
    public static ulong Pack(int block, int top, int bottom) => (ulong)(uint)block << 28 | (ulong)(uint)top << 14 | (uint)bottom;
    public static int Block(ulong run) => (int)(run >> 28);
    public static int Top(ulong run) => (int)(run >> 14) & 0x3FFF;
    public static int Bottom(ulong run) => (int)run & 0x3FFF;

    public bool SameAs(FarPiece other) => other != null && Sketch == other.Sketch && Runs.AsSpan().SequenceEqual(other.Runs) && Start.AsSpan().SequenceEqual(other.Start);

    /// <summary>Crowns of trees that start this many blocks above the ground or lower go down to the ground in bigger cells.</summary>
    const int LowCrown = 10;

    /// <summary>
    /// The same land with cells twice as wide. Each new cell takes the second highest of its four, so that hills
    /// keep their height without a single tree turning into a tower.
    /// </summary>
    public FarPiece Coarser(FarKind[] kinds = null)
    {
        int side = (int)Math.Round(Math.Sqrt(Start.Length - 1)), half = side / 2;
        var runs = new List<ulong>(half * half * 2);
        var start = new ushort[half * half + 1];
        for (int cell = 0; cell < half * half; cell++)
        {
            int first = cell / half * 2 * side + cell % half * 2, best = first, second = -1;
            int Height(int c) => Start[c + 1] > Start[c] ? Top(Runs[Start[c]]) : 0;
            foreach (int c in stackalloc[] { first + 1, first + side, first + side + 1 })
            {
                if (Height(c) > Height(best)) (best, second) = (c, best);
                else if (second < 0 || Height(c) > Height(second)) second = c;
            }
            var seen = Cell(Height(second) > 0 ? second : best);
            // A tree is often a crown with holes, and its trunk is in another cell. In big cells that would be slabs in the air
            int things = 0;
            if (kinds != null) while (things < seen.Length && kinds[Block(seen[things])] == FarKind.Thing) things++;
            if (things > 0)
            {
                int bottom = Bottom(seen[things - 1]), ground = things < seen.Length ? Top(seen[things]) : 0;
                runs.Add(Pack(Block(seen[0]), Top(seen[0]), bottom - ground <= LowCrown ? Math.Max(ground, 1) : bottom));
            }
            foreach (ulong run in seen[things..]) runs.Add(run);
            start[cell + 1] = (ushort)runs.Count;
        }
        return new FarPiece(runs.ToArray(), start) { Sketch = Sketch };
    }

    /// <summary>A sketch with trees on top. A tree with a top of 0 is no tree. Trees can change what the ground is made of.</summary>
    public FarPiece WithTrees(System.Func<int, (int Top, int Bottom, int Block)> treeAt, System.Func<int, int, int> groundAt)
    {
        var runs = new List<ulong>(Runs.Length + 16);
        var start = new ushort[Start.Length];
        for (int cell = 0; cell < Start.Length - 1; cell++)
        {
            var tree = treeAt(cell);
            var here = Cell(cell);
            int ground = here.Length > 0 ? Top(here[0]) : 0, bottom = Math.Max(tree.Bottom, ground);
            if (tree.Top > bottom) runs.Add(Pack(tree.Block, tree.Top, bottom));
            for (int i = 0; i < here.Length; i++) runs.Add(i > 0 ? here[i] : Pack(groundAt(cell, Block(here[i])), Top(here[i]), Bottom(here[i])));
            start[cell + 1] = (ushort)runs.Count;
        }
        return new FarPiece(runs.ToArray(), start) { Sketch = true };
    }
}

/// <summary>A square of far land: 64 x 64 cells of 2, 4 or 8 blocks.</summary>
public sealed class FarSection
{
    public const int Side = 64;
    /// <summary>Levels 0, 1 and 2.</summary>
    public const int Levels = 3;

    public static int CellBlocks(int level) => 2 << level;
    public static int Blocks(int level) => Side * 2 << level;
    /// <summary>How many chunk columns fit along one side.</summary>
    public static int Chunks(int level) => 4 << level;

    public readonly int Level;
    /// <summary>One for each chunk column, or null where nobody has been yet.</summary>
    public readonly FarPiece[] Pieces;
    public int Known { get; private set; }

    public FarSection(int level)
    {
        Level = level;
        Pieces = new FarPiece[Chunks(level) * Chunks(level)];
    }

    /// <summary>Whether that changed anything.</summary>
    public bool Set(int index, FarPiece piece)
    {
        if (piece.SameAs(Pieces[index]) || piece.Sketch && Pieces[index] is { Sketch: false }) return false;
        if (Pieces[index] == null) Known++;
        Pieces[index] = piece;
        return true;
    }

    // ---- Saving ----

    /// <summary>1 had no sketches.</summary>
    const byte Format = 2;

    /// <summary>Block numbers can be different the next time a world is opened, so this keeps their names.</summary>
    public static byte[] Write(FarPiece[] pieces, System.Func<int, string> nameOf)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(Format);
        using (var deflate = new DeflateStream(stream, CompressionLevel.Fastest, true))
        using (var writer = new BinaryWriter(deflate, Encoding.UTF8))
        {
            var numbers = new Dictionary<int, int>();
            var names = new List<string>();
            foreach (var piece in pieces)
            {
                if (piece == null) continue;
                foreach (ulong run in piece.Runs)
                {
                    if (numbers.TryAdd(FarPiece.Block(run), names.Count)) names.Add(nameOf(FarPiece.Block(run)) ?? "");
                }
            }
            writer.Write(names.Count);
            foreach (var name in names) writer.Write(name);
            foreach (var piece in pieces)
            {
                writer.Write((byte)(piece == null ? 0 : piece.Sketch ? 2 : 1));
                if (piece == null) continue;
                writer.Write((ushort)(piece.Start.Length - 1));
                for (int i = 1; i < piece.Start.Length; i++) writer.Write((byte)(piece.Start[i] - piece.Start[i - 1]));
                foreach (ulong run in piece.Runs) writer.Write(FarPiece.Pack(numbers[FarPiece.Block(run)], FarPiece.Top(run), FarPiece.Bottom(run)));
            }
        }
        return stream.ToArray();
    }

    /// <summary>Null when it can't be read. Then that land is just looked at again. Pieces that travel in bigger squares than usual have a level of their own.</summary>
    public static FarSection Read(int level, byte[] data, System.Func<string, int> numberOf, int? pieceLevel = null)
    {
        if (data == null || data.Length < 2 || data[0] is 0 or > Format) return null;
        try
        {
            using var deflate = new DeflateStream(new MemoryStream(data, 1, data.Length - 1), CompressionMode.Decompress);
            using var reader = new BinaryReader(deflate, Encoding.UTF8);
            var numbers = new int[reader.ReadInt32()];
            for (int i = 0; i < numbers.Length; i++) numbers[i] = numberOf(reader.ReadString());
            var section = new FarSection(level);
            int cells = 256 >> 2 * (pieceLevel ?? level);
            for (int p = 0; p < section.Pieces.Length; p++)
            {
                byte what = reader.ReadByte();
                if (what == 0) continue;
                if (reader.ReadUInt16() != cells) return null;
                var start = new ushort[cells + 1];
                for (int i = 1; i <= cells; i++) start[i] = (ushort)(start[i - 1] + reader.ReadByte());
                var runs = new ulong[start[cells]];
                for (int i = 0; i < runs.Length; i++)
                {
                    ulong run = reader.ReadUInt64();
                    runs[i] = FarPiece.Pack(numbers[FarPiece.Block(run)], FarPiece.Top(run), FarPiece.Bottom(run));
                }
                section.Set(p, new FarPiece(runs, start) { Sketch = what == 2 });
            }
            return section;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            return null;
        }
    }
}
