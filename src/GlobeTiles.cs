using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace VSGlobe;

/// <summary>
/// The explored land for the globe map, at every size: each level has half as many dots as the one before. Only places that
/// have been seen take memory. Filled by the map's own thread while the picture is being drawn.
/// </summary>
public class GlobeTiles
{
    const int Tile = 64;

    readonly int around, tall, lid, blocksPerDot;
    readonly ConcurrentDictionary<long, int[]>[] levels;

    /// <summary>Goes up with every change, so that the picture is only drawn again when needed.</summary>
    public int Version;

    /// <summary>The square lids at the poles, if there are any, come after the band: first the north one, then the south one.</summary>
    public GlobeTiles(int around, int tall, int lid = 0)
    {
        this.lid = lid;
        this.around = around;
        this.tall = tall;
        blocksPerDot = around <= 2048 ? 1 : around <= 8192 ? 2 : 4;
        int count = 1;
        while ((around / blocksPerDot >> count - 1) > 256) count++;
        levels = new ConcurrentDictionary<long, int[]>[count];
        for (int i = 0; i < count; i++) levels[i] = new();
    }

    /// <summary>Puts in the map picture of one chunk. x and z are its first block, counted from the corner of the real land.</summary>
    public void Paint(int x, int z, int[] chunk, int turns)
    {
        if (x < 0 || z < 0 || x >= around || z >= tall + 2 * lid) return;
        int size = 32 / blocksPerDot;
        x /= blocksPerDot;
        z /= blocksPerDot;
        for (int dz = 0; dz < size; dz++)
        {
            for (int dx = 0; dx < size; dx++)
            {
                int color = 0;
                for (int i = 0; i < blocksPerDot * blocksPerDot; i++)
                {
                    int place = (dz * blocksPerDot + i / blocksPerDot) * 32 + dx * blocksPerDot + i % blocksPerDot;
                    color = Join(color, chunk[MirrorSystem.Turned(place, 4 - turns & 3)], i);
                }
                Set(0, x + dx, z + dz, color);
            }
        }
        for (int level = 1; level < levels.Length; level++)
        {
            x >>= 1;
            z >>= 1;
            size = Math.Max(1, size >> 1);
            for (int dz = 0; dz < size; dz++)
            {
                for (int dx = 0; dx < size; dx++)
                {
                    int color = 0, found = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        int part = Get(level - 1, (x + dx) * 2 + i % 2, (z + dz) * 2 + i / 2);
                        if (part != 0) color = Join(color, part, found++);
                    }
                    Set(level, x + dx, z + dz, color);
                }
            }
        }
        Version++;
    }

    /// <summary>The average of what there was and one more.</summary>
    static int Join(int sum, int color, int before)
    {
        if (before == 0) return color | unchecked((int)0xff000000);
        int Part(int shift) => ((sum >> shift & 255) * before + (color >> shift & 255) + (before >> 1)) / (before + 1) << shift;
        return unchecked((int)0xff000000) | Part(0) | Part(8) | Part(16);
    }

    /// <summary>A globe as big as the Earth has more tiles than fit in 16 bits each way.</summary>
    static long Key(int x, int z) => (long)(z / Tile) << 32 | (uint)(x / Tile);

    void Set(int level, int x, int z, int color)
    {
        var tile = levels[level].GetOrAdd(Key(x, z), _ => new int[Tile * Tile]);
        tile[z % Tile * Tile + x % Tile] = color;
    }

    int Get(int level, int x, int z) => levels[level].TryGetValue(Key(x, z), out var tile) ? tile[z % Tile * Tile + x % Tile] : 0;

    /// <summary>The explored land as seen with so many blocks to a pixel.</summary>
    public Land For(double blocksPerPixel)
    {
        int level = 0;
        while (level < levels.Length - 1 && (blocksPerDot << level) < blocksPerPixel * 0.7) level++;
        return new Land(this, level);
    }

    public readonly struct Land : ILand
    {
        readonly ConcurrentDictionary<long, int[]> tiles;
        readonly int version;
        readonly float dotsAround, dotsTall, dotsLid;
        readonly int width, height;

        // Pixels next to each other are mostly in the same tile
        [ThreadStatic] static ConcurrentDictionary<long, int[]> lastTiles;
        [ThreadStatic] static long lastKey;
        [ThreadStatic] static int lastVersion;
        [ThreadStatic] static int[] last;

        public Land(GlobeTiles all, int level)
        {
            tiles = all.levels[level];
            version = all.Version;
            float dot = all.blocksPerDot << level;
            dotsAround = all.around / dot;
            dotsTall = all.tall / dot;
            dotsLid = all.lid / dot;
            width = (int)MathF.Ceiling(dotsAround);
            height = (int)MathF.Ceiling(dotsTall);
        }

        public int At(float longitude, float latitude)
        {
            float turn = longitude / (2 * MathF.PI);
            turn -= MathF.Floor(turn);
            int x, z;
            const float edge = (float)Globe.LidLatitude * MathF.PI / 2;
            if (dotsLid == 0 || Math.Abs(latitude) < edge)
            {
                x = Math.Min(width - 1, (int)(turn * dotsAround));
                z = Math.Clamp((int)((0.5f - latitude / (dotsLid == 0 ? MathF.PI : 2 * edge)) * dotsTall), 0, height - 1);
            }
            else
            {
                // The same as in Globe.PlaceAt, but quick
                float far = Math.Min(0.9999f, (MathF.PI / 2 - Math.Abs(latitude)) / (MathF.PI / 2 - edge)), side = turn * 8 - 3;
                if (side < -1) side += 8;
                float dx = side < 1 ? side : side < 3 ? 1 : side < 5 ? 4 - side : -1, dz = side < 1 ? 1 : side < 3 ? 2 - side : side < 5 ? -1 : side - 6;
                if (Globe.RoundPoles) far = Math.Min(0.9999f, (float)Globe.LidPart(far, MathF.Sqrt(dx * dx + dz * dz)));
                x = Math.Max(0, (int)((1 + dx * far) / 2 * dotsLid));
                z = Math.Max(0, (int)((1 + (latitude > 0 ? dz : -dz) * far) / 2 * dotsLid)) + (int)(dotsTall + (latitude > 0 ? 0 : dotsLid));
            }
            long key = Key(x, z);
            if (lastKey != key || lastTiles != tiles || lastVersion != version)
            {
                tiles.TryGetValue(key, out last);
                (lastTiles, lastKey, lastVersion) = (tiles, key, version);
            }
            return last == null ? 0 : last[z % Tile * Tile + x % Tile];
        }
    }
}
