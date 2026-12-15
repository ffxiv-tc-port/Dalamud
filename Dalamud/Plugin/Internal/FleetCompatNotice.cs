using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using CheapLoc;

using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Logging.Internal;

namespace Dalamud.Plugin.Internal;

/// <summary>
/// Tells the user, once per session, about installed plugins that share a name with an ffxiv-tc-port feed entry
/// but were not built by the fleet (see <see cref="FleetCompat.FindForeignSameName"/>).
/// </summary>
/// <remarks>
/// Output only: plugin state and loading are not touched. Every check runs on the thread pool, never inside the
/// plugin manager's list lock its events are raised in, and nothing escapes it.
/// </remarks>
internal sealed class FleetCompatNotice
{
    private static readonly ModuleLog Log = new("FLEETCOMPAT");

    private readonly FleetCompat.NoticeOnce once = new();
    private int attached;

    /// <summary>Gets the process-wide instance.</summary>
    internal static FleetCompatNotice Instance { get; } = new();

    /// <summary>Starts checking: after <paramref name="bootReady"/>, and whenever the installed or available list changes.</summary>
    /// <param name="manager">The plugin manager.</param>
    /// <param name="bootReady">
    /// Completes after the boot repository load and the synchronous plugin load phase; the asynchronous phase ends later
    /// and raises <see cref="PluginManager.OnInstalledPluginsChanged"/> after setting <see cref="PluginManager.PluginsReady"/>.
    /// </param>
    public void Attach(PluginManager manager, Task bootReady)
    {
        if (Interlocked.Exchange(ref this.attached, 1) != 0)
            return;

        manager.OnAvailablePluginsChanged += () => this.Queue(manager);
        manager.OnInstalledPluginsChanged += () => this.Queue(manager);

        // The boot repository load does not raise OnAvailablePluginsChanged, so it is waited for here; whichever of
        // repositories and plugins is ready last, one of these triggers follows it.
        bootReady.ContinueWith(_ => this.Queue(manager), TaskScheduler.Default);
    }

    private void Queue(PluginManager manager)
    {
        if (this.once.Shown)
            return;

        Task.Run(() =>
        {
            try
            {
                this.Check(manager);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not check installed plugins against the ffxiv-tc-port feed");
            }
        });
    }

    private void Check(PluginManager manager)
    {
        if (!manager.PluginsReady || !manager.ReposReady)
            return;

        var installed = manager.InstalledPlugins
                               .Select(p => new FleetCompat.InstalledEntry(
                                           p.Manifest.InternalName,
                                           p.Manifest.Name,
                                           p.Manifest.RepoUrl,
                                           p.Manifest.InstalledFromUrl,
                                           p.IsDev))
                               .ToList();
        var available = manager.AvailablePlugins
                               .Select(m => new FleetCompat.AvailableEntry(m.InternalName, m.RepoUrl, m.SourceRepo?.PluginMasterUrl))
                               .ToList();

        if (!this.once.TryClaim(installed, available, out var found))
            return;

        var lines = new StringBuilder();
        var logList = new StringBuilder();
        foreach (var plugin in found)
        {
            var name = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.InternalName : plugin.Name;
            var source = FleetCompat.DescribeSource(plugin.InstalledFromUrl, plugin.RepoUrl);
            lines.Append('\n').Append(string.Format(Loc.Localize("FleetCompatNoticeLine", "・{0}（來源：{1}）"), name, source));
            logList.Append(logList.Length == 0 ? string.Empty : "; ")
                   .Append(plugin.InternalName).Append(" RepoUrl=").Append(plugin.RepoUrl ?? "null")
                   .Append(" InstalledFrom=").Append(plugin.InstalledFromUrl ?? "null");
        }

        Log.Information(
            "已安裝 {Count} 個和台服插件倉庫同名、但不是 ffxiv-tc-port 建置的插件：{List:l}",
            found.Count,
            logList.ToString());

        var notifications = Service<NotificationManager>.GetNullable(Service<NotificationManager>.ExceptionPropagationMode.None);
        if (notifications == null)
        {
            Log.Information("Notification service unavailable; the notice above was not shown");
            return;
        }

        notifications.AddNotification(new Notification
        {
            Title = Loc.Localize("FleetCompatNoticeTitle", "插件來源不相容"),
            Content = string.Format(
                          Loc.Localize(
                              "FleetCompatNoticeBody",
                              "下列插件和台服插件倉庫（ffxiv-tc-port）的插件同名，但是從其他插件倉庫安裝的。兩邊的版號與設定結構不同，混用可能讓功能失效或讀錯設定；建議停用並刪除這些插件，再從台服插件倉庫重新安裝。{0}"),
                          lines.ToString()),
            MinimizedText = string.Format(
                Loc.Localize("FleetCompatNoticeMinimized", "{0} 個插件來自其他插件倉庫，與台服插件倉庫不相容"),
                found.Count),
            Type = NotificationType.Warning,
            Minimized = false,

            // Stays until dismissed: it usually arrives while the game is still on the title screen.
            InitialDuration = TimeSpan.MaxValue,
        });
    }
}
