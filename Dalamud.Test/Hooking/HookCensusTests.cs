#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Dalamud.Hooking;
using Dalamud.Hooking.Internal;
using Dalamud.Test.Utility;

using Serilog;

using Xunit;

using Counts = Dalamud.Hooking.Internal.HookCensus.Counts;
using Key = Dalamud.Hooking.Internal.HookCensus.Key;

namespace Dalamud.Test.Hooking
{
    // Hooks are counted where each backend is constructed and disposed, by the detour's owner.
    public class HookCensusTests
    {
        private static readonly HookCensus.Counter Shared = HookCensus.Counter.Shared;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int TestFn(int x);

        [Fact]
        public void AFunctionPointerVariableHookIsCountedWhenMadeAndOnceWhenDisposed()
        {
            TestFn target = x => x + 1;
            var slot = Marshal.AllocHGlobal(16);
            Marshal.WriteIntPtr(slot, Marshal.GetFunctionPointerForDelegate(target));
            var key = new Key("Dalamud.Test", $"{nameof(HookCensusTests)}.{nameof(Detour)}");
            var before = Shared.Peek(key);

            var hook = Hook<TestFn>.FromFunctionPointerVariable(slot, Detour);
            var made = Shared.Peek(key);
            hook.Dispose();
            hook.Dispose();
            var after = Shared.Peek(key);

            Assert.Equal(before.Created + 1, made.Created);
            Assert.Equal(before.Reloaded, made.Reloaded);
            Assert.Equal(before.Disposed, made.Disposed);
            Assert.Equal(before.Disposed + 1, after.Disposed);
            GC.KeepAlive(target);
        }

        [Fact]
        public void ADalamudDetourIsOwnedByItsOutermostTypeAndNamedByMethod()
        {
            var detour = new Func<Dictionary<Key, Counts>>(new HookCensus.Counter().Take);

            var key = HookCensus.Created(detour, null, null, reloaded: true);

            Assert.Equal(new Key("Dalamud.HookCensus", "Take"), key);
            Assert.Equal(1, Shared.Peek(key!.Value).Reloaded);
        }

        [Fact]
        public void ADetourWithoutADeclaringTypeFallsBackToTheCallingAssemblyAndName()
        {
            var key = HookCensus.Created(null, typeof(HookCensus).Assembly, "asm:Test.NoType", reloaded: true);

            Assert.Equal(new Key("Dalamud", "asm:Test.NoType"), key);
        }

        [Fact]
        public void TheReportListsTheTopOwnersAndDetoursWithTotals()
        {
            var counts = new Dictionary<Key, Counts>();
            for (var i = 0; i < 12; i++)
                counts[new Key($"P{i:00}", "T.M")] = new Counts(100 - i, 100 - i, 1);
            counts[new Key("P00", "T.N")] = new Counts(5, 0, 0);

            var lines = Render(counts, 7);

            Assert.Equal(2, lines.Count);
            Assert.StartsWith("60 min 建立 1139（Reloaded 1134）釋放 12，追蹤中 7；依擁有者 建/釋：P00 105/1、P01 99/1、", lines[0]);
            Assert.EndsWith("P09 91/1、其餘 2 項", lines[0]);
            Assert.StartsWith("60 min 依函式 建/釋：P00/T.M 100/1、P01/T.M 99/1、", lines[1]);
            Assert.EndsWith("、其餘 3 項", lines[1]);
        }

        [Fact]
        public void AQuietWindowStillWritesOneLine()
        {
            var lines = Render(new Dictionary<Key, Counts>(), null);

            Assert.Equal(["60 min 建立 0 釋放 0，追蹤中 ?"], lines);
        }

        [Fact]
        public void AFullTableCountsNewKeysUnderTheirOwnerThenUnderOther()
        {
            var counter = new HookCensus.Counter();
            for (var i = 0; i < HookCensus.Counter.MaxKeys - 1; i++)
                counter.Count(new Key("A", $"S{i}"), HookCensus.Event.Created);
            counter.Count(new Key("A", HookCensus.Counter.OtherSites), HookCensus.Event.Created);

            counter.Count(new Key("A", "new"), HookCensus.Event.Disposed);
            counter.Count(new Key("B", "new"), HookCensus.Event.CreatedReloaded);

            var counts = counter.Take();
            Assert.Equal(HookCensus.Counter.MaxKeys + 1, counts.Count);
            Assert.Equal(new Counts(1, 0, 1), counts[new Key("A", HookCensus.Counter.OtherSites)]);
            Assert.Equal(new Counts(1, 1, 0), counts[new Key(HookCensus.Counter.OtherSites, HookCensus.Counter.OtherSites)]);
        }

        private static int Detour(int x) => x;

        private static List<string> Render(Dictionary<Key, Counts> counts, int? tracked)
        {
            var sink = new AllocationSamplerReportTests.CaptureSink();
            using (var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger())
                HookCensus.Report(counts, "60 min", tracked, HookCensus.MaxListed, (template, values) => logger.Information(template, values));
            return sink.Lines;
        }
    }
}
