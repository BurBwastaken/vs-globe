using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace VSGlobe;

/// <summary>
/// Finds out what makes the game stutter. Every half minute with slow frames it writes one line to the log that says how slow
/// they were, how much of it was this mod, and how much was the game cleaning up its memory.
/// </summary>
public class Smoothness : ModSystem, IRenderer
{
    const double SlowFrame = 40;

    sealed class Part { public long Total, Worst, Bytes; }

    static readonly ConcurrentDictionary<string, Part> parts = new();
    static readonly ConcurrentDictionary<string, long> counts = new();
    static bool on;

    ICoreClientAPI capi;
    long lastFrame, lastLine;
    int frames, slow, cleanups, bigCleanups;
    double worst;
    TimeSpan paused, pausedBefore;
    long made, drawn;
    // Only of the slow frames: how long they took, and which part of that was cleaning up memory and this mod
    double slowTime, slowCleaning, slowOurs;
    static long oursNow;
    static int drawingThread;

    public double RenderOrder => -1;
    public int RenderRange => 0;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        on = true;
        drawingThread = Environment.CurrentManagedThreadId;
        api.Event.RegisterRenderer(this, EnumRenderStage.Before, "vsglobe-smoothness");
    }

    /// <summary>Notes how long something of this mod took. Works from any thread.</summary>
    public static void Add(string what, long ticks, long bytes = 0, bool counts = true)
    {
        if (!on) return;
        var part = parts.GetOrAdd(what, _ => new Part());
        part.Total += ticks;
        part.Bytes += bytes;
        if (ticks > part.Worst) part.Worst = ticks;
        if (counts && Environment.CurrentManagedThreadId == drawingThread) oursNow += ticks;
    }

    /// <summary>For something of which there can be too much.</summary>
    public static void Count(string what, long more = 1)
    {
        if (on && more > 0) counts.AddOrUpdate(what, more, (_, before) => before + more);
    }

    /// <summary>When something of this mod starts, and how much memory this thread has used up to then.</summary>
    public readonly record struct Mark(long Time, long Bytes)
    {
        public static Mark Now => new(Stopwatch.GetTimestamp(), on ? GC.GetAllocatedBytesForCurrentThread() : 0);

        /// <summary>Notes what was done since, and starts again for the next.</summary>
        public Mark Next(string what) => Note(what, true);

        /// <summary>The same for a part of something that is noted as a whole, too.</summary>
        public Mark Part(string what) => Note("- " + what, false);

        Mark Note(string what, bool counts)
        {
            var now = Now;
            Add(what, now.Time - Time, now.Bytes - Bytes, counts);
            return now;
        }
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        long now = Stopwatch.GetTimestamp();
        var cleaned = GC.GetTotalPauseDuration();
        if (lastFrame != 0 && !capi.IsGamePaused)
        {
            double took = (now - lastFrame) * 1000.0 / Stopwatch.Frequency;
            frames++;
            if (took > SlowFrame)
            {
                slow++;
                slowTime += took;
                slowCleaning += (cleaned - pausedBefore).TotalMilliseconds;
                slowOurs += oursNow * 1000.0 / Stopwatch.Frequency;
            }
            worst = Math.Max(worst, took);
        }
        lastFrame = now;
        pausedBefore = cleaned;
        oursNow = 0;
        if (lastLine == 0) Reset(now);
        double seconds = (now - lastLine) / (double)Stopwatch.Frequency;
        if (seconds < 30) return;
        if (slow > 0 && frames > 0)
        {
            string ours = string.Join(", ", parts.OrderByDescending(p => p.Value.Total).Select(p =>
                $"{p.Key} {p.Value.Total * 1000.0 / Stopwatch.Frequency / seconds:0.0} (worst {p.Value.Worst * 1000.0 / Stopwatch.Frequency:0}{(p.Value.Bytes > 1e6 * seconds ? $", {p.Value.Bytes / 1e6 / seconds:0} MB" : "")})"));
            if (!counts.IsEmpty) ours += ". Every second: " + string.Join(", ", counts.Select(c => $"{c.Key} {c.Value / seconds:0.0}"));
            ours += $". The thread that draws used {(GC.GetAllocatedBytesForCurrentThread() - drawn) / 1e6 / seconds:0} MB a second";
            capi.Logger.Notification("[vsglobe] Smoothness: {0:0} frames a second, {1} frames over {2:0} ms, worst {3:0} ms. The slow ones took {8:0} ms, of which {9:0} cleaning memory and {10:0} this mod. Memory cleaned {4} times, {5} big, {6:0} ms in all, {11:0} MB a second used. This mod, in ms a second: {7}",
                frames / seconds, slow, SlowFrame, worst, GC.CollectionCount(0) - cleanups, GC.CollectionCount(2) - bigCleanups, (GC.GetTotalPauseDuration() - paused).TotalMilliseconds, ours, slowTime, slowCleaning, slowOurs, (GC.GetTotalAllocatedBytes() - made) / 1e6 / seconds);
        }
        Reset(now);
    }

    void Reset(long now)
    {
        lastLine = now;
        frames = slow = 0;
        worst = slowTime = slowCleaning = slowOurs = 0;
        made = GC.GetTotalAllocatedBytes();
        parts.Clear();
        counts.Clear();
        drawn = GC.GetAllocatedBytesForCurrentThread();
        cleanups = GC.CollectionCount(0);
        bigCleanups = GC.CollectionCount(2);
        paused = GC.GetTotalPauseDuration();
    }

    public override void Dispose()
    {
        on = false;
        capi?.Event.UnregisterRenderer(this, EnumRenderStage.Before);
        capi = null;
    }
}
