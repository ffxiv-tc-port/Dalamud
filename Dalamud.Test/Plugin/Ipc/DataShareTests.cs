#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Dalamud.Plugin.Ipc.Internal;

using Xunit;

namespace Dalamud.Test.Plugin.Ipc
{
    public class DataShareTests
    {
        private static readonly DataCachePluginId PluginA = new("PluginA", Guid.NewGuid());
        private static readonly DataCachePluginId PluginB = new("PluginB", Guid.NewGuid());

        [Fact]
        public void GetAllSharesListsTagsCreatorsAndUsers()
        {
            var share = NewDataShare();
            var a = share.GetOrCreateData("List.A", PluginA, () => new object());
            share.GetOrCreateData("List.B", PluginA, () => new List<int>());
            Assert.Same(a, share.GetData<object>("List.A", PluginA));

            var all = share.GetAllShares().OrderBy(s => s.Tag, StringComparer.Ordinal).ToList();
            Assert.Equal(new[] { "List.A", "List.B" }, all.Select(s => s.Tag).ToArray());
            Assert.Single(all[0].UserPluginIds);
            Assert.Single(all[1].UserPluginIds);
            Assert.All(all, s => Assert.Equal(PluginA, s.CreatorPluginId));
        }

        [Fact]
        public void RepeatedAccessByOnePluginIsRecordedOnceAndOneRelinquishReleases()
        {
            var share = NewDataShare();
            var disposed = 0;
            var data = share.GetOrCreateData("Once", PluginA, () => new Disposable(() => disposed++));
            for (var i = 0; i < 100; i++)
            {
                Assert.True(share.TryGetData<Disposable>("Once", PluginA, out var again));
                Assert.Same(data, again);
                Assert.Same(data, share.GetData<Disposable>("Once", new DataCachePluginId("PluginA", PluginA.EffectiveWorkingId)));
            }

            Assert.Single(share.GetAllShares().Single().UserPluginIds);

            Assert.Same(data, share.GetOrCreateData("Once", PluginB, () => new Disposable(() => { })));
            Assert.Equal(2, share.GetAllShares().Single().UserPluginIds.Length);

            share.RelinquishData("Once", PluginA);
            Assert.Equal(new[] { PluginB }, share.GetAllShares().Single().UserPluginIds);
            share.RelinquishData("Once", PluginA);
            Assert.Equal(0, disposed);

            share.RelinquishData("Once", PluginB);
            Assert.Empty(share.GetAllShares());
            Assert.Equal(1, disposed);
            Assert.False(share.TryGetData<Disposable>("Once", PluginA, out _));
        }

        [Fact]
        public void GetAllSharesCanBeEnumeratedWhileSharesComeAndGo()
        {
            var share = NewDataShare();
            for (var i = 0; i < 8; i++)
                share.GetOrCreateData("Keep." + i, PluginA, () => new object());

            var stop = 0;
            var writerError = (Exception?)null;
            var writer = new Thread(() =>
            {
                try
                {
                    for (var n = 0; Volatile.Read(ref stop) == 0; n++)
                    {
                        var tag = "Churn." + (n % 16);
                        share.GetOrCreateData(tag, PluginB, () => new object());
                        if (n % 3 != 0)
                            share.RelinquishData(tag, PluginB);
                    }
                }
                catch (Exception ex)
                {
                    writerError = ex;
                }
            });
            writer.Start();

            var errors = new List<string>();
            long rows = 0;
            var until = DateTime.UtcNow.AddSeconds(1.5);
            while (DateTime.UtcNow < until)
            {
                try
                {
                    foreach (var s in share.GetAllShares())
                        rows += s.UserPluginIds.Length >= 0 ? 1 : 0;
                }
                catch (Exception ex)
                {
                    errors.Add(ex.GetType().Name + ": " + ex.Message);
                }
            }

            Volatile.Write(ref stop, 1);
            writer.Join();

            Assert.Null(writerError);
            Assert.True(rows > 0);
            Assert.Empty(errors.Distinct());
        }

        private static DataShare NewDataShare() => (DataShare)Activator.CreateInstance(typeof(DataShare), nonPublic: true)!;

        private sealed class Disposable(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }
}
