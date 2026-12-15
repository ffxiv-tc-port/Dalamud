using System.Collections.Generic;
using System.Threading;

namespace Dalamud.Utility.Internal;

/// <summary>
/// Decides which occurrences of a repeating failure get logged: the first one in full, then at most one
/// "happened N more times" line per interval for as long as it keeps happening.
/// </summary>
/// <remarks>
/// Thread-safe; never throws for valid arguments. A key that has been quiet for a whole interval logs in full again.
/// At most <c>capacity</c> keys are tracked. When the table is full, quiet keys are dropped first; if none are quiet,
/// the occurrence is reported as "log in full" without being tracked, which is what callers did before this class.
/// </remarks>
internal sealed class RepeatedExceptionLog
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly long intervalMs;
    private readonly int capacity;

    private long nextFlushMs = long.MaxValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepeatedExceptionLog"/> class.
    /// </summary>
    /// <param name="interval">Minimum time between two lines for the same key.</param>
    /// <param name="capacity">How many keys to track.</param>
    internal RepeatedExceptionLog(TimeSpan interval, int capacity)
    {
        this.intervalMs = Math.Max(1, (long)interval.TotalMilliseconds);
        this.capacity = Math.Max(1, capacity);
    }

    /// <summary>Gets the current time in the unit <see cref="Record"/> and <see cref="FlushIfDue"/> take.</summary>
    internal static long NowMs => Environment.TickCount64;

    /// <summary>
    /// Records one occurrence of <paramref name="key"/>.
    /// </summary>
    /// <param name="key">Identifies what failed; occurrences with the same key are counted together.</param>
    /// <param name="nowMs">The current time, from <see cref="NowMs"/>.</param>
    /// <returns>Whether this occurrence should be logged in full; false means it was counted for a later summary.</returns>
    internal bool Record(string key, long nowMs)
    {
        lock (this.gate)
        {
            if (this.entries.TryGetValue(key, out var entry))
            {
                if (entry.Suppressed == 0 && nowMs - entry.LastSeenMs >= this.intervalMs)
                {
                    entry.WindowStartMs = nowMs;
                    entry.LastSeenMs = nowMs;
                    return true;
                }

                entry.Suppressed++;
                entry.LastSeenMs = nowMs;
                var due = entry.WindowStartMs + this.intervalMs;
                if (due < Volatile.Read(ref this.nextFlushMs))
                    Volatile.Write(ref this.nextFlushMs, due);
                return false;
            }

            if (this.entries.Count >= this.capacity)
            {
                this.DropQuietEntries(nowMs);
                if (this.entries.Count >= this.capacity)
                    return true;
            }

            this.entries[key] = new Entry { WindowStartMs = nowMs, LastSeenMs = nowMs };
            return true;
        }
    }

    /// <summary>
    /// Hands every key whose summary is due to <paramref name="report"/>, then starts its next interval.
    /// Cheap to call every frame: does nothing until a summary is due.
    /// </summary>
    /// <param name="nowMs">The current time, from <see cref="NowMs"/>.</param>
    /// <param name="report">Receives the key, how many occurrences were not logged, and over how many milliseconds.</param>
    internal void FlushIfDue(long nowMs, Action<string, long, long> report)
    {
        if (nowMs < Volatile.Read(ref this.nextFlushMs))
            return;

        List<(string Key, long Count, long SpanMs)>? due = null;
        lock (this.gate)
        {
            var next = long.MaxValue;
            foreach (var (key, entry) in this.entries)
            {
                if (entry.Suppressed == 0)
                    continue;

                if (nowMs - entry.WindowStartMs >= this.intervalMs)
                {
                    (due ??= []).Add((key, entry.Suppressed, nowMs - entry.WindowStartMs));
                    entry.Suppressed = 0;
                    entry.WindowStartMs = nowMs;
                }
                else
                {
                    next = Math.Min(next, entry.WindowStartMs + this.intervalMs);
                }
            }

            Volatile.Write(ref this.nextFlushMs, next);
        }

        if (due == null)
            return;

        foreach (var (key, count, spanMs) in due)
            report(key, count, spanMs);
    }

    private void DropQuietEntries(long nowMs)
    {
        List<string>? quiet = null;
        foreach (var (key, entry) in this.entries)
        {
            if (entry.Suppressed == 0 && nowMs - entry.LastSeenMs >= this.intervalMs)
                (quiet ??= []).Add(key);
        }

        if (quiet == null)
            return;

        foreach (var key in quiet)
            this.entries.Remove(key);
    }

    private sealed class Entry
    {
        public long WindowStartMs { get; set; }

        public long LastSeenMs { get; set; }

        public long Suppressed { get; set; }
    }
}
