using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;

using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Internal.Loader;

namespace Dalamud.Hooking.Internal;

/// <summary>
/// Counts hook creations and disposals by owner and detour, and logs them once per window.
/// </summary>
/// <remarks>
/// Diagnostic for users to report back: Reloaded never frees the buffers and trampolines a hook takes, so whoever
/// keeps creating hooks keeps growing memory. Counting only; it never changes when or how a hook is made, enabled
/// or freed, and a failure in it is logged once and then ignored. <see cref="Created"/> and
/// <see cref="Disposed"/> may run on any thread; <see cref="Tick"/> and <see cref="ReportUnfinished"/> from one
/// thread at a time. Keys hold strings only, so a count never keeps a plugin's load context alive.
/// </remarks>
internal sealed class HookCensus
{
    /// <summary>How many owners and how many detours each report line lists.</summary>
    public const int MaxListed = 10;

    private static readonly ModuleLog Log = new("HookCensus");

    private static int failed;

    private readonly Counter counter;
    private readonly long windowTicks;

    private long windowStart;
    private long windowEnd;

    /// <summary>
    /// Initializes a new instance of the <see cref="HookCensus"/> class.
    /// </summary>
    /// <param name="now">The current <see cref="Stopwatch.GetTimestamp"/>.</param>
    /// <param name="window">How often to report.</param>
    /// <param name="counter">Where the hooks are counted; emptied at each report, so the first window also holds what was counted before it.</param>
    public HookCensus(long now, TimeSpan window, Counter counter)
    {
        this.windowTicks = (long)(window.TotalSeconds * Stopwatch.Frequency);
        this.counter = counter;
        this.StartWindow(now);
    }

    /// <summary>
    /// Writes one report line.
    /// </summary>
    /// <param name="messageTemplate">The message template.</param>
    /// <param name="values">Values to log.</param>
    internal delegate void ReportLine(string messageTemplate, params object?[] values);

    /// <summary>
    /// What happened to a hook.
    /// </summary>
    internal enum Event
    {
        /// <summary>Made, without Reloaded buffers.</summary>
        Created,

        /// <summary>Made, with Reloaded buffers.</summary>
        CreatedReloaded,

        /// <summary>Disposed.</summary>
        Disposed,
    }

    /// <summary>
    /// Creates the hourly report of the counter that the hooks use.
    /// </summary>
    /// <param name="now">The current <see cref="Stopwatch.GetTimestamp"/>.</param>
    /// <returns>The report.</returns>
    public static HookCensus Hourly(long now) => new(now, TimeSpan.FromHours(1), Counter.Shared);

    /// <summary>
    /// Reports when the window is over. Call it once per framework update.
    /// </summary>
    /// <param name="now">The current <see cref="Stopwatch.GetTimestamp"/>.</param>
    public void Tick(long now)
    {
        if (now < this.windowEnd)
            return;

        this.EndWindow(now, "{0:0} min");
    }

    /// <summary>
    /// Reports the window so far, for a framework that is going away. The next window starts now.
    /// </summary>
    /// <param name="now">The current <see cref="Stopwatch.GetTimestamp"/>.</param>
    public void ReportUnfinished(long now) => this.EndWindow(now, "未滿窗 {0:0.0} min（框架卸載提前回報）");

    /// <summary>
    /// Counts one hook that was just made. Never throws.
    /// </summary>
    /// <param name="detour">The detour; its declaring type decides the owner and detour name.</param>
    /// <param name="fallbackAssembly">Owner when the detour has no declaring type.</param>
    /// <param name="fallbackName">Detour name when the detour has no declaring type.</param>
    /// <param name="reloaded">Whether the hook took Reloaded buffers.</param>
    /// <returns>The key to hand back to <see cref="Disposed"/>; null when counting failed.</returns>
    internal static Key? Created(Delegate? detour, Assembly? fallbackAssembly, string? fallbackName, bool reloaded)
    {
        try
        {
            var key = Describe(detour, fallbackAssembly, fallbackName);
            Counter.Shared.Count(key, reloaded ? Event.CreatedReloaded : Event.Created);
            return key;
        }
        catch (Exception ex)
        {
            ReportFailureOnce(ex);
            return null;
        }
    }

    /// <summary>
    /// Counts one hook that was just disposed for the first time. Never throws.
    /// </summary>
    /// <param name="key">What <see cref="Created"/> returned for it.</param>
    internal static void Disposed(Key? key)
    {
        if (key is not { } k)
            return;

        try
        {
            Counter.Shared.Count(k, Event.Disposed);
        }
        catch (Exception ex)
        {
            ReportFailureOnce(ex);
        }
    }

    /// <summary>
    /// Writes the report of one window.
    /// </summary>
    /// <param name="counts">Counts by key; only read.</param>
    /// <param name="window">The window, as "60 min".</param>
    /// <param name="tracked">How many hooks the hook manager tracks right now; null when unknown.</param>
    /// <param name="maxListed">How many owners and detours to list.</param>
    /// <param name="write">Writes one line.</param>
    internal static void Report(IReadOnlyDictionary<Key, Counts> counts, string window, int? tracked, int maxListed, ReportLine write)
    {
        var trackedText = tracked?.ToString() ?? "?";
        if (counts.Count == 0)
        {
            write("{Window:l} 建立 0 釋放 0，追蹤中 {Tracked:l}", window, trackedText);
            return;
        }

        long created = 0, reloaded = 0, disposed = 0;
        foreach (var c in counts.Values)
        {
            created += c.Created;
            reloaded += c.Reloaded;
            disposed += c.Disposed;
        }

        var owners = counts
                     .GroupBy(x => x.Key.Owner, StringComparer.Ordinal)
                     .Select(g => (Name: g.Key, Created: g.Sum(x => x.Value.Created), Disposed: g.Sum(x => x.Value.Disposed)))
                     .ToList();
        var sites = counts.Select(x => (Name: $"{x.Key.Owner}/{x.Key.Site}", x.Value.Created, x.Value.Disposed)).ToList();

        write(
            "{Window:l} 建立 {Created}（Reloaded {Reloaded}）釋放 {Disposed}，追蹤中 {Tracked:l}；依擁有者 建/釋：{Owners:l}",
            window,
            created,
            reloaded,
            disposed,
            trackedText,
            Top(owners, maxListed));
        write("{Window:l} 依函式 建/釋：{Sites:l}", window, Top(sites, maxListed));
    }

    private static string Top(List<(string Name, long Created, long Disposed)> rows, int maxListed)
    {
        var sb = new StringBuilder();
        foreach (var (name, created, disposed) in rows
                                                  .OrderByDescending(x => x.Created)
                                                  .ThenByDescending(x => x.Disposed)
                                                  .ThenBy(x => x.Name, StringComparer.Ordinal)
                                                  .Take(maxListed))
        {
            if (sb.Length > 0)
                sb.Append('、');
            sb.Append(name).Append(' ').Append(created).Append('/').Append(disposed);
        }

        if (rows.Count > maxListed)
            sb.Append("、其餘 ").Append(rows.Count - maxListed).Append(" 項");
        return sb.ToString();
    }

    // Plugin detours are owned by their load context (named after the plugin's DLL, i.e. its InternalName), so a
    // detour inside ECommons still counts for the plugin. Dalamud's own are split by type, and ReceiveEvent
    // listeners also by addon, because that is the hook which comes and goes with addons.
    private static Key Describe(Delegate? detour, Assembly? fallbackAssembly, string? fallbackName)
    {
        var method = detour?.Method;
        var type = method?.DeclaringType;
        if (type == null)
            return new Key(OwnerOf(fallbackAssembly, null), fallbackName ?? method?.Name ?? "?");

        var outer = type;
        while (outer.DeclaringType != null)
            outer = outer.DeclaringType;

        var owner = OwnerOf(type.Assembly, outer);
        if (type.Assembly != typeof(HookCensus).Assembly)
            return new Key(owner, $"{outer.Name}.{method!.Name}");

        var site = method!.Name;
        if (detour!.Target is AddonLifecycleReceiveEventListener listener)
            site += "[" + string.Join(",", listener.AddonNames.Take(3)) + "]";
        return new Key(owner, site);
    }

    private static string OwnerOf(Assembly? assembly, Type? outer)
    {
        if (assembly == null)
            return "?";
        if (AssemblyLoadContext.GetLoadContext(assembly) is ManagedLoadContext context && context.Name != null)
            return context.Name;
        if (assembly == typeof(HookCensus).Assembly)
            return outer == null ? "Dalamud" : "Dalamud." + outer.Name;
        return assembly.GetName().Name ?? "?";
    }

    private static void ReportFailureOnce(Exception ex)
    {
        if (Interlocked.Exchange(ref failed, 1) != 0)
            return;

        try
        {
            Log.Error(ex, "Hook counting failed; hooks are unaffected, counts from now on may be incomplete");
        }
        catch
        {
            // Nothing left to tell; hook creation must go on.
        }
    }

    private void StartWindow(long now)
    {
        this.windowStart = now;
        this.windowEnd = now + this.windowTicks;
    }

    private void EndWindow(long now, string windowFormat)
    {
        var counts = this.counter.Take();
        var seconds = (now - this.windowStart) / (double)Stopwatch.Frequency;
        this.StartWindow(now);
        Report(
            counts,
            string.Format(System.Globalization.CultureInfo.InvariantCulture, windowFormat, seconds / 60),
            HookManager.TrackedHooks.Count,
            MaxListed,
            Log.Information);
    }

    /// <summary>
    /// What one count is kept under.
    /// </summary>
    /// <param name="Owner">Plugin InternalName, "Dalamud.&lt;type&gt;", or the assembly name.</param>
    /// <param name="Site">The detour, as "Type.Method" for plugins and "Method[addons]" for Dalamud.</param>
    internal readonly record struct Key(string Owner, string Site);

    /// <summary>
    /// The counts of one key.
    /// </summary>
    /// <param name="Created">Hooks made, of any backend.</param>
    /// <param name="Reloaded">Of those, hooks that took Reloaded buffers.</param>
    /// <param name="Disposed">Hooks disposed.</param>
    internal readonly record struct Counts(long Created, long Reloaded, long Disposed);

    /// <summary>
    /// Counts hooks by key.
    /// </summary>
    /// <remarks>
    /// Any thread. Holds at most <see cref="MaxKeys"/> keys; past that, new keys are counted under their owner with
    /// <see cref="OtherSites"/>, then under <see cref="OtherSites"/> alone.
    /// </remarks>
    internal sealed class Counter
    {
        /// <summary>How many keys are kept apart.</summary>
        public const int MaxKeys = 1024;

        /// <summary>The name new keys are counted under once the table is full.</summary>
        public const string OtherSites = "(other)";

        private readonly object gate = new();
        private Dictionary<Key, Counts> counts = new();

        /// <summary>Gets the counter that the hooks use.</summary>
        public static Counter Shared { get; } = new();

        /// <summary>
        /// Counts one event.
        /// </summary>
        /// <param name="key">The key.</param>
        /// <param name="what">What happened.</param>
        public void Count(Key key, Event what)
        {
            lock (this.gate)
            {
                if (this.counts.Count >= MaxKeys && !this.counts.ContainsKey(key))
                {
                    key = key with { Site = OtherSites };
                    if (!this.counts.ContainsKey(key))
                        key = new Key(OtherSites, OtherSites);
                }

                ref var c = ref CollectionsMarshal.GetValueRefOrAddDefault(this.counts, key, out _);
                c = what switch
                {
                    Event.Created => c with { Created = c.Created + 1 },
                    Event.CreatedReloaded => c with { Created = c.Created + 1, Reloaded = c.Reloaded + 1 },
                    _ => c with { Disposed = c.Disposed + 1 },
                };
            }
        }

        /// <summary>
        /// Gets the counts so far and starts over.
        /// </summary>
        /// <returns>The counts; no longer touched by this counter.</returns>
        public Dictionary<Key, Counts> Take()
        {
            lock (this.gate)
            {
                var taken = this.counts;
                this.counts = new Dictionary<Key, Counts>();
                return taken;
            }
        }

        /// <summary>
        /// Gets the counts of one key so far.
        /// </summary>
        /// <param name="key">The key.</param>
        /// <returns>The counts; zero when it was never counted.</returns>
        public Counts Peek(Key key)
        {
            lock (this.gate)
                return this.counts.GetValueOrDefault(key);
        }
    }
}
