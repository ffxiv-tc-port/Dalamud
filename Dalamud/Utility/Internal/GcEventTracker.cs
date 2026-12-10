using System.Collections.ObjectModel;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Threading;

namespace Dalamud.Utility.Internal;

/// <summary>
/// Keeps, for the latest garbage collections, why each started and how its first pause split between suspending the
/// threads and the rest, as the runtime's own GC events tell.
/// </summary>
/// <remarks>
/// Events arrive on the runtime's event dispatch thread; one lock guards the records and nothing inside it allocates
/// or logs. Read from any thread. Self-contained (no Dalamud types), so an offline probe can compile this file as is.
/// An exception in the event callback is never let out: tracking then stops and <see cref="Failure"/> says why.
/// </remarks>
internal sealed class GcEventTracker : EventListener
{
    /// <summary>How many of the latest collections are kept.</summary>
    internal const int Capacity = 64;

    private const string RuntimeProvider = "Microsoft-Windows-DotNETRuntime";
    private const EventKeywords GcKeyword = (EventKeywords)0x1;

    private const int GcStartId = 1;
    private const int RestartEeEndId = 3;
    private const int RestartEeBeginId = 7;
    private const int SuspendEeEndId = 8;
    private const int SuspendEeBeginId = 9;

    // SUSPEND_FOR_GC and SUSPEND_FOR_GC_PREP; other suspensions (debugger, tiered compilation) start no collection.
    private const uint SuspendForGc = 1;
    private const uint SuspendForGcPrep = 6;

    // Field initializers run before the base constructor, which may already deliver events.
    private readonly object gate = new();
    private readonly GcCause[] records = new GcCause[Capacity];

    private long suspendBegin;
    private long suspendEnd;
    private long awaitingRestart = -1;
    private long workFrom;
    private long restartBegin;
    private long eventsSeen;
    private volatile bool sourceEnabled;
    private volatile string? failure;

    /// <summary>Gets a value indicating whether the runtime's event source was found and enabled.</summary>
    public bool SourceEnabled => this.sourceEnabled;

    /// <summary>Gets the number of GC events handled so far.</summary>
    public long EventsSeen => Interlocked.Read(ref this.eventsSeen);

    /// <summary>Gets why tracking stopped, or null while it runs.</summary>
    public string? Failure => this.failure;

    /// <summary>
    /// Names a <c>GCStart</c> reason, as the runtime's gc_reason; unknown values come back as their number.
    /// </summary>
    /// <param name="reason">The reason value.</param>
    /// <returns>The name.</returns>
    public static string ReasonName(uint reason) => reason switch
    {
        0 => "AllocSmall",
        1 => "Induced",
        2 => "LowMemory",
        3 => "Empty",
        4 => "AllocLarge",
        5 => "OutOfSpaceSOH",
        6 => "OutOfSpaceLOH",
        7 => "InducedNotForced",
        8 => "GCStress",
        9 => "LowMemoryBlocking",
        10 => "InducedCompacting",
        11 => "LowMemoryHost",
        12 => "PMFullGC",
        13 => "LowMemoryHostBlocking",
        14 => "BGCTuningSOH",
        15 => "BGCTuningLOH",
        16 => "BGCStepping",
        17 => "InducedAggressive",
        _ => "reason " + reason.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Names a <c>GCStart</c> type: blocking, background, or a foreground collection during a background one.
    /// </summary>
    /// <param name="type">The type value.</param>
    /// <returns>The name.</returns>
    public static string TypeName(uint type) => type switch
    {
        0 => "NonConcurrent",
        1 => "Background",
        2 => "Foreground",
        _ => "type " + type.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Gets the record of one collection, if it is still kept and its <c>GCStart</c> has arrived.
    /// </summary>
    /// <param name="index">The collection index, as <see cref="GCMemoryInfo.Index"/>.</param>
    /// <param name="cause">The record.</param>
    /// <returns>Whether it was found.</returns>
    public bool TryGet(long index, out GcCause cause)
    {
        lock (this.gate)
        {
            cause = this.records[(int)((ulong)index % Capacity)];
        }

        return cause.Index == index && index > 0;
    }

    /// <inheritdoc/>
    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name != RuntimeProvider)
            return;

        try
        {
            this.EnableEvents(eventSource, EventLevel.Informational, GcKeyword);
            this.sourceEnabled = true;
        }
        catch (Exception ex)
        {
            this.failure ??= $"enabling the runtime's GC events failed: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <inheritdoc/>
    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (this.failure is not null)
            return;

        try
        {
            this.Handle(eventData);
        }
        catch (Exception ex)
        {
            // Never let an exception out onto the runtime's dispatch thread.
            this.failure = $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static uint ReadUInt(EventWrittenEventArgs eventData, string name)
    {
        var names = eventData.PayloadNames;
        var payload = eventData.Payload;
        if (names is null || payload is null)
            return uint.MaxValue;

        var i = IndexOf(names, name);
        if (i < 0 || i >= payload.Count)
            return uint.MaxValue;

        return payload[i] switch
        {
            uint u => u,
            int n => (uint)n,
            ushort s => s,
            ulong l => (uint)l,
            long l => (uint)l,
            _ => uint.MaxValue,
        };
    }

    private static int IndexOf(ReadOnlyCollection<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private void Handle(EventWrittenEventArgs eventData)
    {
        var id = eventData.EventId;
        if (id is not (GcStartId or RestartEeEndId or RestartEeBeginId or SuspendEeEndId or SuspendEeBeginId))
            return;

        Interlocked.Increment(ref this.eventsSeen);
        var at = eventData.TimeStamp.Ticks;
        uint startCount = 0, startDepth = 0, startReason = 0, startType = 0, suspendReason = 0;
        if (id == GcStartId)
        {
            startCount = ReadUInt(eventData, "Count");
            startDepth = ReadUInt(eventData, "Depth");
            startReason = ReadUInt(eventData, "Reason");
            startType = ReadUInt(eventData, "Type");
        }
        else if (id == SuspendEeBeginId)
        {
            suspendReason = ReadUInt(eventData, "Reason");
        }

        lock (this.gate)
        {
            switch (id)
            {
                case SuspendEeBeginId:
                    this.suspendBegin = suspendReason is SuspendForGc or SuspendForGcPrep ? at : 0;
                    this.suspendEnd = 0;
                    break;

                case SuspendEeEndId:
                    if (this.suspendBegin != 0)
                        this.suspendEnd = at;
                    break;

                case GcStartId:
                    if (startCount == uint.MaxValue || startCount == 0)
                        break;

                    var suspended = this.suspendBegin != 0 && this.suspendEnd >= this.suspendBegin;
                    this.records[(int)(startCount % Capacity)] = new GcCause(
                        startCount,
                        startReason,
                        startType,
                        startDepth,
                        suspended ? this.suspendEnd - this.suspendBegin : -1,
                        -1,
                        -1);
                    this.awaitingRestart = startCount;
                    this.workFrom = suspended ? this.suspendEnd : 0;
                    this.restartBegin = 0;
                    this.suspendBegin = 0;
                    this.suspendEnd = 0;
                    break;

                case RestartEeBeginId:
                    if (this.awaitingRestart > 0 && this.restartBegin == 0)
                    {
                        this.restartBegin = at;
                        ref var record = ref this.records[(int)(this.awaitingRestart % Capacity)];
                        if (record.Index == this.awaitingRestart && this.workFrom != 0)
                            record = record with { WorkTicks = at - this.workFrom };
                    }

                    break;

                case RestartEeEndId:
                    if (this.awaitingRestart > 0 && this.restartBegin != 0)
                    {
                        ref var record = ref this.records[(int)(this.awaitingRestart % Capacity)];
                        if (record.Index == this.awaitingRestart)
                            record = record with { RestartTicks = at - this.restartBegin };
                    }

                    // The pause after a background collection's later phases has no GCStart of its own.
                    this.awaitingRestart = -1;
                    this.restartBegin = 0;
                    this.suspendBegin = 0;
                    this.suspendEnd = 0;
                    break;
            }
        }
    }

    /// <summary>
    /// What the runtime's events told about one collection. Durations are in <see cref="TimeSpan"/> ticks of the
    /// pause that came right before its <c>GCStart</c>; -1 when that part was not seen.
    /// </summary>
    /// <param name="Index">The collection index, as <see cref="GCMemoryInfo.Index"/>.</param>
    /// <param name="Reason">The <c>GCStart</c> reason; see <see cref="ReasonName"/>.</param>
    /// <param name="Type">The <c>GCStart</c> type; see <see cref="TypeName"/>.</param>
    /// <param name="Depth">The generation collected.</param>
    /// <param name="SuspendTicks">From <c>GCSuspendEEBegin</c> to <c>GCSuspendEEEnd</c>: getting every thread to stop.</param>
    /// <param name="WorkTicks">From <c>GCSuspendEEEnd</c> to <c>GCRestartEEBegin</c>: the collection's work while stopped.</param>
    /// <param name="RestartTicks">From <c>GCRestartEEBegin</c> to <c>GCRestartEEEnd</c>: letting the threads go again.</param>
    internal readonly record struct GcCause(long Index, uint Reason, uint Type, uint Depth, long SuspendTicks, long WorkTicks, long RestartTicks);
}
