using System.Collections.Generic;
using System.Threading;

namespace Dalamud.Plugin.Internal;

/// <summary>
/// Pure checks for an ffxiv-tc-port plugin and a same-named plugin from another repository being mixed.
/// </summary>
/// <remarks>
/// BCL only, so probes can compile this file on its own. The per-row checks allocate nothing and never throw.
/// Names compare ignoring case: NTFS gives two plugins whose names differ only in case one install folder and one config file.
/// </remarks>
internal static class FleetCompat
{
    private const string FleetRepoPrefix = "github.com/ffxiv-tc-port/";

    // Hosts the fleet feed is fetched from; each ends in "/" so a longer repository name does not match.
    private static readonly string[] FleetFeedPrefixes =
    [
        "raw.githubusercontent.com/ffxiv-tc-port/DalamudPluginsTC/",
        "github.com/ffxiv-tc-port/DalamudPluginsTC/",
        "ffxiv-tc-port.github.io/DalamudPluginsTC/",
    ];

    /// <summary>Whether a manifest's RepoUrl points at an ffxiv-tc-port repository.</summary>
    /// <param name="repoUrl">The RepoUrl; null or blank is not.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsFleetRepoUrl(string? repoUrl)
        => StripScheme(repoUrl).StartsWith(FleetRepoPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a plugin master URL is the fleet feed, in any of the forms it is fetched under.</summary>
    /// <param name="feedUrl">The plugin master URL.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsFleetFeedUrl(string? feedUrl)
    {
        var rest = StripScheme(feedUrl);
        foreach (var prefix in FleetFeedPrefixes)
        {
            if (rest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether an installed plugin keeps an available manifest from being installed: same internal name ignoring case,
    /// but not the plugin the installer pairs with that manifest (exact name and RepoUrl, as FindInstalledNonDev).
    /// </summary>
    /// <param name="installedName">The installed plugin's internal name.</param>
    /// <param name="installedRepoUrl">The installed plugin's RepoUrl.</param>
    /// <param name="installedIsDev">Whether the installed plugin is a dev plugin; those never block.</param>
    /// <param name="availableName">The available manifest's internal name.</param>
    /// <param name="availableRepoUrl">The available manifest's RepoUrl.</param>
    /// <returns>Whether installing would put a second copy of the plugin next to the installed one.</returns>
    public static bool IsSameNameOtherSource(string? installedName, string? installedRepoUrl, bool installedIsDev, string? availableName, string? availableRepoUrl)
    {
        if (installedIsDev || installedName == null || availableName == null)
            return false;

        if (!string.Equals(installedName, availableName, StringComparison.OrdinalIgnoreCase))
            return false;

        return !(string.Equals(installedName, availableName, StringComparison.Ordinal) &&
                 string.Equals(installedRepoUrl, availableRepoUrl, StringComparison.Ordinal));
    }

    /// <summary>
    /// The installed non-dev plugins that share a name (ignoring case) with a fleet feed entry but were not built by the fleet.
    /// </summary>
    /// <param name="installed">The installed plugins.</param>
    /// <param name="available">The available manifests of every enabled repository.</param>
    /// <returns>The offending plugins, each once, in <paramref name="installed"/> order.</returns>
    public static List<InstalledEntry> FindForeignSameName(IReadOnlyList<InstalledEntry> installed, IReadOnlyList<AvailableEntry> available)
    {
        var found = new List<InstalledEntry>();
        foreach (var plugin in installed)
        {
            if (plugin.IsDev || plugin.InternalName == null || IsFleetRepoUrl(plugin.RepoUrl))
                continue;

            foreach (var entry in available)
            {
                if ((IsFleetFeedUrl(entry.FeedUrl) || IsFleetRepoUrl(entry.RepoUrl)) &&
                    string.Equals(plugin.InternalName, entry.InternalName, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(plugin);
                    break;
                }
            }
        }

        return found;
    }

    /// <summary>Where an installed plugin came from, for display: the feed it was installed from, else its RepoUrl, else "?".</summary>
    /// <param name="installedFromUrl">The plugin master URL it was installed from.</param>
    /// <param name="repoUrl">Its RepoUrl.</param>
    /// <returns>The text to show.</returns>
    public static string DescribeSource(string? installedFromUrl, string? repoUrl)
        => !string.IsNullOrWhiteSpace(installedFromUrl) ? installedFromUrl
           : !string.IsNullOrWhiteSpace(repoUrl) ? repoUrl
           : "?";

    private static ReadOnlySpan<char> StripScheme(string? url)
    {
        if (url == null)
            return default;

        var rest = url.AsSpan().Trim();
        if (rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            rest = rest[8..];
        else if (rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            rest = rest[7..];

        if (rest.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            rest = rest[4..];

        return rest;
    }

    /// <summary>An installed plugin, as the checks need it.</summary>
    /// <param name="InternalName">Its internal name.</param>
    /// <param name="Name">Its display name.</param>
    /// <param name="RepoUrl">Its manifest's RepoUrl.</param>
    /// <param name="InstalledFromUrl">The plugin master URL it was installed from.</param>
    /// <param name="IsDev">Whether it is a dev plugin.</param>
    internal readonly record struct InstalledEntry(string? InternalName, string? Name, string? RepoUrl, string? InstalledFromUrl, bool IsDev);

    /// <summary>An available manifest, as the checks need it.</summary>
    /// <param name="InternalName">Its internal name.</param>
    /// <param name="RepoUrl">Its RepoUrl.</param>
    /// <param name="FeedUrl">The plugin master URL it is listed in.</param>
    internal readonly record struct AvailableEntry(string? InternalName, string? RepoUrl, string? FeedUrl);

    /// <summary>Lets the startup notice through once per session, and only for a check that found something.</summary>
    internal sealed class NoticeOnce
    {
        private int shown;

        /// <summary>Gets a value indicating whether the notice was let through.</summary>
        public bool Shown => Volatile.Read(ref this.shown) != 0;

        /// <summary>Runs the check unless the notice was already shown, claiming it if the check found something.</summary>
        /// <param name="installed">The installed plugins.</param>
        /// <param name="available">The available manifests.</param>
        /// <param name="found">The offending plugins when this call claimed the notice; otherwise empty.</param>
        /// <returns>Whether the caller should show the notice now.</returns>
        public bool TryClaim(IReadOnlyList<InstalledEntry> installed, IReadOnlyList<AvailableEntry> available, out List<InstalledEntry> found)
        {
            found = [];
            if (this.Shown)
                return false;

            var hits = FindForeignSameName(installed, available);
            if (hits.Count == 0 || Interlocked.CompareExchange(ref this.shown, 1, 0) != 0)
                return false;

            found = hits;
            return true;
        }
    }
}
