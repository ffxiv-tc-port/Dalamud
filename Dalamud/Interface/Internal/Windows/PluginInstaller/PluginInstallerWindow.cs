using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Console;
using Dalamud.Game.Command;
using Dalamud.Interface.Animation.EasingFunctions;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Logging.Internal;
using Dalamud.Plugin;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Exceptions;
using Dalamud.Plugin.Internal.Profiles;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Support;
using Dalamud.Utility;

// Labels here are read every frame; this keeps each one until the loc table changes.
using Loc = Dalamud.Utility.Internal.CachedLoc;

namespace Dalamud.Interface.Internal.Windows.PluginInstaller;

/// <summary>
/// Class responsible for drawing the plugin installer.
/// </summary>
internal class PluginInstallerWindow : Window, IDisposable
{
    private static readonly ModuleLog Log = new("PLUGINW");

    // The sort menu, top to bottom; labels come from GetSortLabel so the header builds no array per frame.
    private static readonly PluginSortKind[] SortMenuOrder =
    [
        PluginSortKind.SearchScore, PluginSortKind.Alphabetical, PluginSortKind.DownloadCount, PluginSortKind.LastUpdate,
        PluginSortKind.NewOrNot, PluginSortKind.NotInstalled, PluginSortKind.EnabledDisabled, PluginSortKind.ProfileOrNot,
    ];

    // The author line of a row's header; an open non-dev row's body shows the same text from the same cache entry.
    private static readonly Func<string, long, string> BuildAuthorLine = static (author, count) => count > 0
        ? Locs.PluginBody_AuthorWithDownloadCount(author, count)
        : Locs.PluginBody_AuthorWithDownloadCountUnavailable(author);

    private static readonly Func<string?, string> BuildRepoLine = static url => Locs.PluginBody_Plugin3rdPartyRepo(url!);

    private readonly Vector4 changelogBgColor   = new(0.114f, 0.584f, 0.192f, 0.678f);
    private readonly Vector4 changelogTextColor = new(0.812f, 1.000f, 0.816f, 1.000f);

    private readonly PluginImageCache      imageCache;
    private readonly PluginCategoryManager categoryManager = new();

    private readonly List<int> openPluginCollapsibles = [];

    // Draw thread only; filled and emptied within one call of DrawInstalledPluginList.
    private readonly List<LocalPlugin> installedListBuffer = [];
    private readonly StableStringKeySorter<LocalPlugin> installedListSorter = new();

    // Draw thread only; filled and emptied within one call of DrawAvailablePluginList(Soil).
    private readonly AvailablePluginRows availableRows = new();
    private readonly Func<IPluginManifest, bool> isManifestFiltered;

    private readonly PluginRowTextCache rowText;
    private readonly ConditionalWeakTable<LocalPlugin, PluginCommandList> commandLists = new();
    private readonly TextBuffer failedReposText = new();

    private readonly DateTime timeLoaded;

    private readonly object listLock = new();

    private readonly ProfileManagerWidget profileManagerWidget;

    private readonly Stopwatch tooltipFadeInStopwatch = new();

    private readonly InOutCubic tooltipFadeEasing = new(TimeSpan.FromSeconds(0.2f))
    {
        Point1 = Vector2.Zero,
        Point2 = Vector2.One
    };

    private DalamudChangelogManager? dalamudChangelogManager;
    private PluginRowTextCache.SharedText newTagText;

    private Task?                    dalamudChangelogRefreshTask;
    private CancellationTokenSource? dalamudChangelogRefreshTaskCts;

    #region Image Tester State

    private readonly string[] testerImagePaths = new string[5];
    private          string   testerIconPath   = string.Empty;

    private Task<IDalamudTextureWrap>?[]? testerImages;
    private Task<IDalamudTextureWrap>?    testerIcon;

    private bool testerError;
    private bool testerUpdateAvailable;

    #endregion

    private bool                  errorModalDrawing = true;
    private bool                  errorModalOnNextFrame;
    private string                errorModalMessage = string.Empty;
    private TaskCompletionSource? errorModalTaskCompletionSource;

    private bool                        updateModalDrawing = true;
    private bool                        updateModalOnNextFrame;
    private LocalPlugin?                updateModalPlugin;
    private TaskCompletionSource<bool>? updateModalTaskCompletionSource;

    private bool testingWarningModalDrawing = true;
    private bool testingWarningModalOnNextFrame;

    private bool                        deletePluginConfigWarningModalDrawing = true;
    private bool                        deletePluginConfigWarningModalOnNextFrame;
    private bool                        deletePluginConfigWarningModalExplainTesting;
    private string                      deletePluginConfigWarningModalPluginName = string.Empty;
    private TaskCompletionSource<bool>? deletePluginConfigWarningModalTaskCompletionSource;

    private bool             feedbackModalDrawing = true;
    private bool             feedbackModalOnNextFrame;
    private bool             feedbackModalOnNextFrameDontClear;
    private string           feedbackModalBody             = string.Empty;
    private string           feedbackModalContact          = string.Empty;
    private bool             feedbackModalIncludeException = true;
    private IPluginManifest? feedbackPlugin;
    private bool             feedbackIsTesting;

    private int                       updatePluginCount;
    private List<PluginUpdateStatus>? updatedPlugins;

    // Set on the draw thread when "update all" starts, cleared by its continuation on a pool thread.
    private volatile PluginUpdateBatchProgress? updateAllBatch;

    // Draw thread only; lives for one continuous stretch of the loading overlay.
    private PluginUpdateProgressDisplay? operationProgress;

    // Draw thread only; the command change count commandLists was last emptied at.
    private int commandListsChangeCount = -1;

    [SuppressMessage("StyleCop.CSharp.OrderingRules", "SA1201:Elements should appear in the correct order",
                     Justification = "Makes sense like this")]
    private List<RemotePluginManifest> pluginListAvailable = [];

    private List<LocalPlugin>           pluginListInstalled;
    private List<AvailablePluginUpdate> pluginListUpdatable = [];
    private bool                        hasDevPlugins;
    private bool                        hasHiddenPlugins;

    private string searchText = string.Empty;
    private bool   isSearchTextPrefilled;

    // Published whole and never mutated, so a reader off the draw thread always sees one consistent set.
    private SearchTermSet? searchTermSet;

    // Draw thread only; see GetNoMoreResultsText.
    private string? noMoreResultsQuery;
    private string? noMoreResultsTemplate;
    private string? noMoreResultsText;

    private PluginSortKind sortKind     = PluginSortKind.Alphabetical;
    private string         filterText   = Locs.SortBy_Alphabetical;
    private bool           adaptiveSort = true;

    private OperationStatus installStatus = OperationStatus.Idle;
    private OperationStatus updateStatus  = OperationStatus.Idle;

    private OperationStatus enableDisableStatus          = OperationStatus.Idle;
    private Guid            enableDisableWorkingPluginId = Guid.Empty;

    private LoadingIndicatorKind loadingIndicatorKind = LoadingIndicatorKind.Unknown;

    private string verifiedCheckmarkHoveredPlugin = string.Empty;

    private string? staleDalamudNewVersion;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginInstallerWindow"/> class.
    /// </summary>
    /// <param name="imageCache">An instance of <see cref="PluginImageCache"/> class.</param>
    /// <param name="configuration">An instance of <see cref="DalamudConfiguration"/>.</param>
    public PluginInstallerWindow(PluginImageCache imageCache, DalamudConfiguration configuration)
        : base(
            Locs.WindowTitle + (configuration.DoPluginTest ? Locs.WindowTitleMod_Testing : string.Empty) + "###XlPluginInstaller",
            ImGuiWindowFlags.NoScrollbar)
    {
        this.pluginListInstalled = [];
        this.IsOpen              = true;
        this.imageCache          = imageCache;

        this.Size = new Vector2(830, 570);
        this.SizeCondition = ImGuiCond.FirstUseEver;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = this.Size.Value,
        };
        
        Service<PluginManager>.GetAsync().ContinueWith(pluginManagerTask =>
        {
            var pluginManager = pluginManagerTask.Result;

            // For debugging
            if (pluginManager.PluginsReady)
                this.OnInstalledPluginsChanged();

            this.dalamudChangelogManager = new(pluginManager);

            pluginManager.OnAvailablePluginsChanged += this.OnAvailablePluginsChanged;
            pluginManager.OnInstalledPluginsChanged += this.OnInstalledPluginsChanged;

            for (var i = 0; i < this.testerImagePaths.Length; i++)
            {
                this.testerImagePaths[i] = string.Empty;
            }
        });

        this.timeLoaded = DateTime.Now;

        this.profileManagerWidget = new(this);
        this.isManifestFiltered = this.IsManifestFiltered;

        var localization = Service<Localization>.GetNullable();
        this.rowText = new PluginRowTextCache(cacheLocalized: localization != null);
        if (localization != null)
            localization.LocalizationChanged += this.OnLocalizationChanged;
    }

    /// <summary>
    /// The answer to <see cref="TryStartUpdateAll"/>.
    /// </summary>
    public enum UpdateAllRequestResult
    {
        /// <summary>
        /// The update started.
        /// </summary>
        Started,

        /// <summary>
        /// Dalamud runs in safe mode, where plugins cannot be updated.
        /// </summary>
        SafeMode,

        /// <summary>
        /// Plugins or repositories are still loading.
        /// </summary>
        NotReady,

        /// <summary>
        /// An install or update is already running.
        /// </summary>
        Busy,

        /// <summary>
        /// No enabled plugin has an update.
        /// </summary>
        NothingToUpdate,
    }

    /// <summary>The modifiers appended to an installed plugin's name, in this order.</summary>
    [Flags]
    internal enum InstalledTitleMods
    {
        /// <summary>The name alone.</summary>
        None = 0,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_TestingVersion"/>.</summary>
        TestingVersion = 1 << 0,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_TestingAvailable"/>.</summary>
        TestingAvailable = 1 << 1,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_Installed"/>.</summary>
        Installed = 1 << 2,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_Disabled"/>.</summary>
        Disabled = 1 << 3,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_LoadError"/>.</summary>
        LoadError = 1 << 4,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_UnloadError"/>.</summary>
        UnloadError = 1 << 5,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_HasUpdate"/>.</summary>
        HasUpdate = 1 << 6,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_Updated"/>.</summary>
        Updated = 1 << 7,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_UpdateFailed"/>.</summary>
        UpdateFailed = 1 << 8,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_OutdatedError"/>.</summary>
        OutdatedError = 1 << 9,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_BannedError"/>.</summary>
        BannedError = 1 << 10,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_NoService"/>.</summary>
        NoService = 1 << 11,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_ScheduledForDeletion"/>.</summary>
        ScheduledForDeletion = 1 << 12,
    }

    /// <summary>The modifiers appended to an installable plugin's name, in this order.</summary>
    [Flags]
    internal enum AvailableTitleMods
    {
        /// <summary>The name alone.</summary>
        None = 0,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_TestingVersion"/>.</summary>
        TestingVersion = 1 << 0,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_TestingExclusive"/>.</summary>
        TestingExclusive = 1 << 1,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_TestingAvailable"/>.</summary>
        TestingAvailable = 1 << 2,

        /// <summary>Appends <see cref="Locs.PluginTitleMod_Incompatible"/>.</summary>
        Incompatible = 1 << 3,
    }

    private enum OperationStatus
    {
        Idle,
        InProgress,
        Complete,
    }

    private enum LoadingIndicatorKind
    {
        Unknown,
        EnablingSingle,
        DisablingSingle,
        UpdatingSingle,
        UpdatingAll,
        Installing,
        Manager,
        ProfilesLoading,
    }

    private enum PluginSortKind
    {
        Alphabetical,
        DownloadCount,
        LastUpdate,
        NewOrNot,
        NotInstalled,
        EnabledDisabled,
        ProfileOrNot,
        SearchScore,
    }

    [Flags]
    private enum PluginHeaderFlags
    {
        None = 0,
        IsThirdParty = 1 << 0,
        HasTrouble = 1 << 1,
        UpdateAvailable = 1 << 2,
        MainRepoCrossUpdate = 1 << 3,
        IsNew = 1 << 4,
        IsInstallableOutdated = 1 << 5,
        IsOrphan = 1 << 6,
        IsTesting = 1 << 7,
        IsIncompatible = 1 << 8,
    }

    private enum InstalledPluginListFilter
    {
        None,
        Testing,
        Updateable,
        Dev,
    }

    private bool AnyOperationInProgress => this.installStatus == OperationStatus.InProgress ||
                                           this.updateStatus == OperationStatus.InProgress ||
                                           this.enableDisableStatus == OperationStatus.InProgress;

    /// <inheritdoc/>
    public void Dispose()
    {
        this.dalamudChangelogRefreshTaskCts?.Cancel();

        var localization = Service<Localization>.GetNullable();
        if (localization != null)
            localization.LocalizationChanged -= this.OnLocalizationChanged;

        var pluginManager = Service<PluginManager>.GetNullable();
        if (pluginManager != null)
        {
            pluginManager.OnAvailablePluginsChanged -= this.OnAvailablePluginsChanged;
            pluginManager.OnInstalledPluginsChanged -= this.OnInstalledPluginsChanged;
        }
    }

    /// <summary>
    /// Open to the installer to the page specified by <paramref name="kind"/>.
    /// </summary>
    /// <param name="kind">The page of the installer to open.</param>
    public void OpenTo(PluginInstallerOpenKind kind)
    {
        this.IsOpen = true;
        this.SetOpenPage(kind);
    }

    /// <summary>
    /// Toggle to the installer to the page specified by <paramref name="kind"/>.
    /// </summary>
    /// <param name="kind">The page of the installer to open.</param>
    public void ToggleTo(PluginInstallerOpenKind kind)
    {
        this.Toggle();

        if (this.IsOpen)
            this.SetOpenPage(kind);
    }

    /// <inheritdoc/>
    public override void OnOpen()
    {
        var pluginManager = Service<PluginManager>.Get();

        _ = pluginManager.ReloadPluginMastersAsync();
        _ = pluginManager.ScanDevPluginsAsync();

        if (!this.isSearchTextPrefilled)
        {
            this.searchText = string.Empty;
            this.sortKind = PluginSortKind.Alphabetical;
            this.filterText = Locs.SortBy_Alphabetical;
        }

        this.adaptiveSort = true;

        if (this.updateStatus is OperationStatus.Complete or OperationStatus.Idle)
        {
            this.updateStatus = OperationStatus.Idle;
            this.updatePluginCount = 0;
            this.updatedPlugins = null;
        }

        this.profileManagerWidget.Reset();

        if (this.staleDalamudNewVersion == null && !Util.GetActiveTrack().IsNullOrEmpty())
        {
            Service<DalamudReleases>.Get().GetVersionForCurrentTrack().ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully)
                    return;

                var versionInfo = t.Result;
                if (versionInfo.AssemblyVersion != Util.GetScmVersion())
                {
                    this.staleDalamudNewVersion = versionInfo.AssemblyVersion;
                }
            });
        }
    }

    /// <inheritdoc/>
    public override void OnClose()
    {
        Service<DalamudConfiguration>.Get().QueueSave();

        if (this.isSearchTextPrefilled)
        {
            this.isSearchTextPrefilled = false;
            this.searchText = string.Empty;
        }

        this.commandLists.Clear();
    }

    /// <inheritdoc/>
    public override void Update()
    {
        // The command lists hold CommandInfo, whose handler is plugin code; a row stops drawing once its plugin unloads,
        // so its list would keep the unloaded plugin in memory. Every unload removes its commands, which bumps the count.
        var changes = Service<CommandManager>.GetNullable(Service<CommandManager>.ExceptionPropagationMode.None)?.ChangeCount ?? this.commandListsChangeCount;
        if (changes != this.commandListsChangeCount)
        {
            this.commandLists.Clear();
            this.commandListsChangeCount = changes;
        }
    }

    /// <inheritdoc/>
    public override void Draw()
    {
        lock (this.listLock)
        {
            this.DrawHeader();
            this.DrawPluginCategories();
            this.DrawFooter();
            this.DrawErrorModal();
            this.DrawUpdateModal();
            this.DrawTestingWarningModal();
            this.DrawDeletePluginConfigWarningModal();
            this.DrawFeedbackModal();
            this.DrawProgressOverlay();
        }
    }

    /// <summary>
    /// Clear the icon and image caches, forcing a fresh download.
    /// </summary>
    public void ClearIconCache()
    {
        this.imageCache.ClearIconCache();
    }

    /// <summary>
    /// Sets the current search text and marks it as prefilled.
    /// </summary>
    /// <param name="text">The search term.</param>
    public void SetSearchText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            this.isSearchTextPrefilled = false;
            this.searchText = string.Empty;
            if (this.sortKind == PluginSortKind.SearchScore)
            {
                this.sortKind = PluginSortKind.Alphabetical;
                this.filterText = Locs.SortBy_Alphabetical;
                this.ResortPlugins();
            }
        }
        else
        {
            this.isSearchTextPrefilled = true;
            this.searchText = text;
            this.sortKind = PluginSortKind.SearchScore;
            this.filterText = Locs.SortBy_SearchScore;
            this.ResortPlugins();
        }
    }

    /// <summary>
    /// Start a plugin install and handle errors visually.
    /// </summary>
    /// <param name="manifest">The manifest to install.</param>
    /// <param name="useTesting">Install the testing version.</param>
    public void StartInstall(RemotePluginManifest manifest, bool useTesting)
    {
        var pluginManager = Service<PluginManager>.Get();
        var notifications = Service<NotificationManager>.Get();

        this.installStatus = OperationStatus.InProgress;
        this.loadingIndicatorKind = LoadingIndicatorKind.Installing;

        var operation = Task.Run(() => pluginManager.InstallPluginAsync(manifest, useTesting || manifest.IsTestingExclusive, PluginLoadReason.Installer));
        var progress = this.NewOperationNotification(
            Locs.Notifications_InstallingTitle, Locs.Notifications_Installing(manifest.Name), null, manifest.InternalName);

        progress.FollowAsync(operation)
            .ContinueWith(_ =>
            {
                var task = operation;

                // There is no need to set as Complete for an individual plugin installation
                this.installStatus = OperationStatus.Idle;
                var outcomeShown = progress.TryFinish(() => DescribeInstallOutcome(task, manifest));
                if (this.DisplayErrorContinuation(task, Locs.ErrorModal_InstallFail(manifest.Name)))
                {
                    // Fine as long as we aren't in an error state
                    if (task.Result.State is PluginState.Loaded or PluginState.Unloaded)
                    {
                        if (!outcomeShown)
                            notifications.AddNotification(Locs.Notifications_PluginInstalled(manifest.Name), Locs.Notifications_PluginInstalledTitle, NotificationType.Success);
                    }
                    else
                    {
                        if (!outcomeShown)
                            notifications.AddNotification(Locs.Notifications_PluginNotInstalled(manifest.Name), Locs.Notifications_PluginNotInstalledTitle, NotificationType.Error);
                        this.ShowErrorModal(Locs.ErrorModal_InstallFail(manifest.Name));
                    }
                }
            });
    }

    /// <summary>
    /// A continuation task that displays any errors received into the error modal.
    /// </summary>
    /// <param name="task">The previous task.</param>
    /// <param name="state">An error message to be displayed.</param>
    /// <returns>A value indicating whether to continue with the next task.</returns>
    public bool DisplayErrorContinuation(Task task, object state)
    {
        if (!task.IsFaulted && !task.IsCanceled)
            return true;

        var newErrorMessage = state as string;

        if (task.Exception != null)
        {
            foreach (var ex in task.Exception.InnerExceptions)
            {
                if (ex is PluginException)
                {
                    Log.Error(ex, "Plugin installer threw an error");
#if DEBUG
                    if (!string.IsNullOrEmpty(ex.Message))
                        newErrorMessage += $"\n\n{ex.Message}";
#endif
                }
                else
                {
                    Log.Error(ex, "Plugin installer threw an unexpected error");
#if DEBUG
                    if (!string.IsNullOrEmpty(ex.Message))
                        newErrorMessage += $"\n\n{ex.Message}";
#endif
                }
            }
        }

        if (task.IsCanceled)
            Log.Error("A task was cancelled");

        this.ShowErrorModal(newErrorMessage ?? "An unknown error occurred.");

        return false;
    }

    /// <summary>
    /// Starts "update all" for a caller outside the window, such as the /xlupdate command: the same gates as the
    /// footer button, the same plugins, and the same progress, notifications and chat lines.
    /// </summary>
    /// <param name="onFinished">Called once on a pool thread after the button's own completion handling.</param>
    /// <param name="count">How many plugins the update was started for.</param>
    /// <returns>Whether the update started, or why not.</returns>
    public UpdateAllRequestResult TryStartUpdateAll(Action<Task<IEnumerable<PluginUpdateStatus>>> onFinished, out int count)
    {
        var pluginManager = Service<PluginManager>.Get();
        count = 0;

        if (pluginManager.SafeMode)
            return UpdateAllRequestResult.SafeMode;

        if (!pluginManager.PluginsReady || !pluginManager.ReposReady)
            return UpdateAllRequestResult.NotReady;

        if (this.updateStatus == OperationStatus.InProgress || this.installStatus == OperationStatus.InProgress ||
            pluginManager.IsAnyPluginOperationInFlight)
            return UpdateAllRequestResult.Busy;

        List<AvailablePluginUpdate> toUpdate;
        lock (this.listLock)
            toUpdate = this.SelectUpdateAllTargets();

        if (toUpdate.Count == 0)
            return UpdateAllRequestResult.NothingToUpdate;

        count = toUpdate.Count;
        this.StartUpdateAll(toUpdate, onFinished);
        return UpdateAllRequestResult.Started;
    }

    /// <summary>
    /// Whether an update result is a real failure; a plugin that was already up to date is not.
    /// </summary>
    /// <param name="status">The result of one plugin.</param>
    /// <returns>Whether that plugin failed to update.</returns>
    internal static bool IsUpdateFailure(PluginUpdateStatus status)
        => status.Status is PluginUpdateStatus.StatusKind.FailedDownload
                            or PluginUpdateStatus.StatusKind.FailedUnload
                            or PluginUpdateStatus.StatusKind.FailedLoad;

    private static void EnsureHaveTestingOptIn(IPluginManifest manifest)
    {
        var configuration = Service<DalamudConfiguration>.Get();

        if (configuration.PluginTestingOptIns.Any(x => x.InternalName == manifest.InternalName))
            return;

        configuration.PluginTestingOptIns.Add(new PluginTestingOptIn(manifest.InternalName));
        configuration.QueueSave();
    }

    private static string GetSortLabel(PluginSortKind kind) => kind switch
    {
        PluginSortKind.SearchScore => Locs.SortBy_SearchScore,
        PluginSortKind.Alphabetical => Locs.SortBy_Alphabetical,
        PluginSortKind.DownloadCount => Locs.SortBy_DownloadCounts,
        PluginSortKind.LastUpdate => Locs.SortBy_LastUpdate,
        PluginSortKind.NewOrNot => Locs.SortBy_NewOrNot,
        PluginSortKind.NotInstalled => Locs.SortBy_NotInstalled,
        PluginSortKind.EnabledDisabled => Locs.SortBy_EnabledDisabled,
        PluginSortKind.ProfileOrNot => Locs.SortBy_ProfileOrNot,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static void DrawProgressBar<T>(IEnumerable<T> items, Func<T, bool> pendingFunc, Func<T, bool> totalFunc, Action<T> renderPending)
    {
        var windowSize = ImGui.GetWindowSize();

        var numLoaded = 0;
        var total = 0;

        var itemsArray = items as T[] ?? items.ToArray();
        var allPending = itemsArray.Where(pendingFunc)
                                   .ToArray();
        var allLoadedOrLoading = itemsArray.Count(totalFunc);

        // Cap number of items we show to avoid clutter
        const int maxShown = 3;
        foreach (var repo in allPending.Take(maxShown))
        {
            renderPending(repo);
        }

        ImGuiHelpers.ScaledDummy(10);

        numLoaded += allLoadedOrLoading - allPending.Length;
        total += allLoadedOrLoading;
        if (numLoaded != total)
        {
            ImGui.SetCursorPosX(windowSize.X / 3);
            ImGui.ProgressBar(numLoaded / (float)total, new Vector2(windowSize.X / 3, 50), $"{numLoaded}/{total}");
        }
    }

    private static InstallerOperationNotification.Outcome DescribeInstallOutcome(Task<LocalPlugin> task, RemotePluginManifest manifest)
        => task.IsCompletedSuccessfully && task.Result.State is PluginState.Loaded or PluginState.Unloaded
               ? new(Locs.Notifications_PluginInstalledTitle, Locs.Notifications_PluginInstalled(manifest.Name), NotificationType.Success)
               : new(Locs.Notifications_PluginNotInstalledTitle, Locs.Notifications_PluginNotInstalled(manifest.Name), NotificationType.Error);

    private static InstallerOperationNotification.Outcome DescribeSingleUpdateOutcome(Task<PluginUpdateStatus> task, AvailablePluginUpdate update)
    {
        if (task.IsCompletedSuccessfully && task.Result.Status == PluginUpdateStatus.StatusKind.Success)
            return new(Locs.Notifications_UpdatesInstalledTitle, Locs.Notifications_UpdatesInstalled([task.Result]), NotificationType.Success);

        // Same as FinishUpdateAll: already up to date (e.g. another update got there first) is not a failure.
        if (task.IsCompletedSuccessfully && task.Result.Status == PluginUpdateStatus.StatusKind.AlreadyUpToDate)
            return new(Locs.Notifications_NoUpdatesFoundTitle, Locs.Notifications_PluginAlreadyUpToDate(update.UpdateManifest.Name), NotificationType.Info);

        var reason = task.IsCompletedSuccessfully ? $" ({PluginUpdateStatus.LocalizeUpdateStatusKind(task.Result.Status)})" : string.Empty;
        return new(Locs.Notifications_UpdatesFailedTitle, Locs.Notifications_FailedPlugins([update.UpdateManifest.Name + reason]), NotificationType.Error);
    }

    // Only a real failure counts as failed, the same way as in FinishUpdateAll: a plugin that was already up to date
    // is neither updated nor failed. No success and no failure means nothing needed updating.
    private static InstallerOperationNotification.Outcome DescribeUpdateAllOutcome(Task<IEnumerable<PluginUpdateStatus>> task)
    {
        if (!task.IsCompletedSuccessfully)
            return new(Locs.Notifications_UpdatesFailedTitle, Locs.ErrorModal_UpdaterFatal, NotificationType.Error);

        var results = task.Result.ToList();
        var failed = results.Where(IsUpdateFailure).ToList();
        var updated = results.Where(x => x.Status == PluginUpdateStatus.StatusKind.Success).ToList();
        if (updated.Count == 0 && failed.Count == 0)
            return new(Locs.Notifications_NoUpdatesFoundTitle, Locs.Notifications_NoUpdatesFound, NotificationType.Info);

        if (failed.Count > 0)
        {
            var names = failed.Select(x => $"{x.Name} ({PluginUpdateStatus.LocalizeUpdateStatusKind(x.Status)})");
            if (updated.Count > 0)
            {
                return new(
                    Locs.Notifications_UpdatesPartialTitle,
                    Locs.Notifications_UpdatesInstalled(updated) + "\n" + Locs.Notifications_FailedPlugins(names),
                    NotificationType.Warning);
            }

            return new(
                Locs.Notifications_UpdatesFailedTitle,
                Locs.Notifications_UpdatesFailed + "\n" + Locs.Notifications_FailedPlugins(names),
                NotificationType.Error);
        }

        return new(Locs.Notifications_UpdatesInstalledTitle, Locs.Notifications_UpdatesInstalled(updated), NotificationType.Success);
    }

    private static Notification ToNotification(InstallerOperationNotification.Outcome outcome)
        => new()
        {
            Title = outcome.Title,
            Content = outcome.Content,
            Type = outcome.Type,
            Icon = INotificationIcon.From(FontAwesomeIcon.Download),
        };

    private void SetOpenPage(PluginInstallerOpenKind kind)
    {
        switch (kind)
        {
            case PluginInstallerOpenKind.AllPlugins:
                // Plugins group
                this.categoryManager.CurrentGroupKind = PluginCategoryManager.GroupKind.Available;
                // All category
                this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.All;
                break;
            case PluginInstallerOpenKind.InstalledPlugins:
                // Installed group
                this.categoryManager.CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
                // All category
                this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.All;
                break;
            case PluginInstallerOpenKind.UpdateablePlugins:
                // Installed group
                this.categoryManager.CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
                // Updateable category
                this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.UpdateablePlugins;
                break;
            case PluginInstallerOpenKind.Changelogs:
                // Changelog group
                this.categoryManager.CurrentGroupKind = PluginCategoryManager.GroupKind.Changelog;
                // Plugins category
                this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.All;
                break;
            case PluginInstallerOpenKind.DalamudChangelogs:
                // Changelog group
                this.categoryManager.CurrentGroupKind = PluginCategoryManager.GroupKind.Changelog;
                // Dalamud category
                this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.DalamudChangelogs;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private void DrawProgressOverlay()
    {
        var pluginManager = Service<PluginManager>.Get();
        var profileManager = Service<ProfileManager>.Get();

        var isWaitingManager = !pluginManager.PluginsReady ||
                               !pluginManager.ReposReady;
        var isWaitingProfiles = profileManager.IsBusy;

        var isLoading = this.AnyOperationInProgress ||
                        isWaitingManager || isWaitingProfiles;

        // Decided per frame: storing Manager in the field hid a running install or update for the rest of it,
        // because reopening the installer reloads the repos.
        var kind = isWaitingManager ? LoadingIndicatorKind.Manager
                   : isWaitingProfiles ? LoadingIndicatorKind.ProfilesLoading
                   : this.loadingIndicatorKind;

        if (!isLoading)
        {
            this.operationProgress = null;
            return;
        }

        ImGui.SetCursorPos(Vector2.Zero);

        var windowSize = ImGui.GetWindowSize();
        var titleHeight = ImGui.GetFontSize() + (ImGui.GetStyle().FramePadding.Y * 2);

        using var loadingChild = ImRaii.Child("###installerLoadingFrame"u8, new Vector2(-1, -1), false);
        if (loadingChild)
        {
            ImGui.GetWindowDrawList().PushClipRectFullScreen();
            ImGui.GetWindowDrawList().AddRectFilled(
                ImGui.GetWindowPos() + new Vector2(0, titleHeight),
                ImGui.GetWindowPos() + windowSize,
                ImGui.ColorConvertFloat4ToU32(new(0f, 0f, 0f, 0.8f * ImGui.GetStyle().Alpha)),
                ImGui.GetStyle().WindowRounding,
                ImDrawFlags.RoundCornersBottom);
            ImGui.PopClipRect();

            ImGui.SetCursorPosY(windowSize.Y / 2);

            switch (kind)
            {
                case LoadingIndicatorKind.Unknown:
                    ImGuiHelpers.CenteredText("總之在做點什麼，但不知道在做什麼！");
                    break;
                case LoadingIndicatorKind.EnablingSingle:
                    ImGuiHelpers.CenteredText("啟用插件中...");
                    break;
                case LoadingIndicatorKind.DisablingSingle:
                    ImGuiHelpers.CenteredText("停用插件中...");
                    break;
                case LoadingIndicatorKind.UpdatingSingle:
                    ImGuiHelpers.CenteredText("更新插件中...");
                    this.DrawOperationProgress(pluginManager, null);
                    break;
                case LoadingIndicatorKind.UpdatingAll:
                    ImGuiHelpers.CenteredText("批量更新插件中...");
                    this.DrawOperationProgress(pluginManager, this.updateAllBatch);
                    break;
                case LoadingIndicatorKind.Installing:
                    ImGuiHelpers.CenteredText("安裝插件中...");
                    this.DrawOperationProgress(pluginManager, null);
                    break;
                case LoadingIndicatorKind.Manager:
                    {
                        if (pluginManager.PluginsReady && !pluginManager.ReposReady)
                        {
                            ImGuiHelpers.CenteredText("讀取插件倉庫中...");
                            ImGuiHelpers.ScaledDummy(10);

                            DrawProgressBar(pluginManager.Repos, x => x.State != PluginRepositoryState.Success &&
                                                                      x.State != PluginRepositoryState.Fail &&
                                                                      x.IsEnabled,
                                            x => x.IsEnabled,
                                            x => ImGuiHelpers.CenteredText($"正在讀取 {x.PluginMasterUrl}"));
                        }
                        else if (!pluginManager.PluginsReady && pluginManager.ReposReady)
                        {
                            ImGuiHelpers.CenteredText("讀起已安裝的插件中...");
                            ImGuiHelpers.ScaledDummy(10);

                            DrawProgressBar(pluginManager.InstalledPlugins, x => x.State == PluginState.Loading,
                                            x => x.State is PluginState.Loaded or
                                                     PluginState.LoadError or
                                                     PluginState.Loading,
                                            x => ImGuiHelpers.CenteredText($"正在讀取 {x.Name}"));
                        }
                        else
                        {
                            ImGuiHelpers.CenteredText("讀取插件倉庫與插件訊息中...");
                        }
                    }

                    break;
                case LoadingIndicatorKind.ProfilesLoading:
                    ImGuiHelpers.CenteredText("應用合集中...");
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (DateTime.Now - this.timeLoaded > TimeSpan.FromSeconds(30) && !pluginManager.PluginsReady)
            {
                ImGuiHelpers.ScaledDummy(10);
                ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
                ImGuiHelpers.CenteredText("任一插件正在阻礙插件安裝器讀取，請自行檢查\n然後使用安全模式重啟, 並刪除相關插件");
                ImGui.PopStyleColor();

                ImGuiHelpers.BeginHorizontalButtonGroup()
                            .Add(
                                "Restart in Safe Mode",
                                () =>
                                {
                                    var config = Service<DalamudConfiguration>.Get();
                                    config.PluginSafeMode = true;
                                    config.ForceSave();
                                    Dalamud.RestartGame();
                                })
                            .SetCentered(true)
                            .WithHeight(30)
                            .Draw();
            }
        }
    }

    private void DrawOperationProgress(PluginManager pluginManager, PluginUpdateBatchProgress? batch)
    {
        if (this.operationProgress is null || this.operationProgress.Batch != batch)
            this.operationProgress = new PluginUpdateProgressDisplay(batch);

        this.operationProgress.Refresh(pluginManager.ActiveDownloads);
        if (this.operationProgress.Lines.Count == 0)
            return;

        ImGuiHelpers.ScaledDummy(5);
        foreach (var line in this.operationProgress.Lines)
            ImGuiHelpers.CenteredText(line);

        if (this.operationProgress.Fraction is not { } fraction)
            return;

        ImGuiHelpers.ScaledDummy(5);
        var width = ImGui.GetWindowSize().X;
        ImGui.SetCursorPosX(width / 3);
        ImGui.ProgressBar(fraction, new Vector2(width / 3, 20 * ImGuiHelpers.GlobalScale), $"{(int)(fraction * 100)}%");
    }

    private InstallerOperationNotification NewOperationNotification(
        string title, string idleText, PluginUpdateBatchProgress? batch, string? pluginInternalName)
    {
        var notifications = Service<NotificationManager>.Get();
        var pluginManager = Service<PluginManager>.Get();
        return new InstallerOperationNotification(
            title,
            idleText,
            batch,
            pluginInternalName,
            notifications.AddNotification,
            () => pluginManager.ActiveDownloads,
            () => this.IsOpen);
    }

    private void DrawHeader()
    {
        var style = ImGui.GetStyle();

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - (5 * ImGuiHelpers.GlobalScale));

        var searchClearButtonWidth = 25 * ImGuiHelpers.GlobalScale;

        var longestSelectableWidth = ImGui.CalcTextSize(GetSortLabel(SortMenuOrder[0])).X;
        for (var i = 1; i < SortMenuOrder.Length; i++)
        {
            var width = ImGui.CalcTextSize(GetSortLabel(SortMenuOrder[i])).X;
            if (width > longestSelectableWidth)
                longestSelectableWidth = width;
        }

        var selectableWidth = longestSelectableWidth + (style.FramePadding.X * 2);  // This does not include the label

        var isProfileManager =
            this.categoryManager.CurrentGroupKind == PluginCategoryManager.GroupKind.Installed &&
            this.categoryManager.CurrentCategoryKind == PluginCategoryManager.CategoryKind.PluginProfiles;

        // Disable search if profile editor
        using (ImRaii.Disabled(isProfileManager))
        {
            var searchTextChanged = false;
            var prevSearchText = this.searchText;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - selectableWidth - searchClearButtonWidth);
            searchTextChanged |= ImGui.InputTextWithHint(
                "###XlPluginInstaller_Search"u8,
                Locs.Header_SearchPlaceholder,
                ref this.searchText,
                100,
                ImGuiInputTextFlags.AutoSelectAll);

            ImGui.SameLine();
            ImGui.SetNextItemWidth(searchClearButtonWidth);
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Times))
            {
                this.searchText = string.Empty;
                searchTextChanged = true;
            }

            if (searchTextChanged)
            {
                if (this.adaptiveSort)
                {
                    if (string.IsNullOrWhiteSpace(this.searchText))
                    {
                        this.sortKind = PluginSortKind.Alphabetical;
                        this.filterText = Locs.SortBy_Alphabetical;
                    }
                    else
                    {
                        this.sortKind = PluginSortKind.SearchScore;
                        this.filterText = Locs.SortBy_SearchScore;
                    }

                    this.ResortPlugins();
                }
                else if (this.sortKind == PluginSortKind.SearchScore)
                {
                    this.ResortPlugins();
                }

                this.UpdateCategoriesOnSearchChange(prevSearchText);
            }
        }

        // Disable sort if changelogs or profile editor
        using (ImRaii.Disabled(this.categoryManager.CurrentGroupKind == PluginCategoryManager.GroupKind.Changelog || isProfileManager))
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(selectableWidth);
            if (ImGui.BeginCombo("###SortBy", this.filterText, ImGuiComboFlags.NoArrowButton))
            {
                foreach (var selectableKind in SortMenuOrder)
                {
                    if (selectableKind == PluginSortKind.SearchScore && string.IsNullOrWhiteSpace(this.searchText))
                        continue;

                    var selectableLabel = GetSortLabel(selectableKind);
                    if (ImGui.Selectable(selectableLabel))
                    {
                        this.sortKind = selectableKind;
                        this.filterText = selectableLabel;
                        this.adaptiveSort = false;

                        lock (this.listLock)
                        {
                            this.ResortPlugins();
                            this.openPluginCollapsibles.Clear();
                        }
                    }
                }

                ImGui.EndCombo();
            }
        }
    }

    private void DrawFooter()
    {
        var configuration = Service<DalamudConfiguration>.Get();
        var pluginManager = Service<PluginManager>.Get();

        var windowSize = ImGui.GetWindowContentRegionMax();
        var placeholderButtonSize = ImGuiHelpers.GetButtonSize("placeholder");

        ImGui.Separator();

        ImGui.SetCursorPosY(windowSize.Y - placeholderButtonSize.Y);

        this.DrawUpdatePluginsButton();
        
        ImGui.SameLine();
        if (ImGui.Button("掃描開發版插件"))
            _ = pluginManager.ScanDevPluginsAsync();
        
        ImGui.SameLine();
        if (ImGui.Button("刷新插件列表"))
            _ = pluginManager.ReloadPluginMastersAsync();
        
        ImGui.SameLine();
        ImGui.TextDisabled("|");

        ImGui.SameLine();
        if (ImGui.Button(Locs.FooterButton_Settings))
            Service<DalamudInterface>.Get().OpenSettings();

        var closeText = Locs.FooterButton_Close;
        var closeButtonSize = ImGuiHelpers.GetButtonSize(closeText);

        ImGui.SameLine(windowSize.X - closeButtonSize.X - 20);
        if (ImGui.Button(closeText))
        {
            this.IsOpen = false;
            configuration.QueueSave();
        }
    }

    private void DrawUpdatePluginsButton()
    {
        var pluginManager = Service<PluginManager>.Get();

        var ready = pluginManager.PluginsReady && pluginManager.ReposReady;

        if (pluginManager.SafeMode)
        {
            ImGuiComponents.DisabledButton(Locs.FooterButton_UpdateSafeMode);
        }
        else if (!ready || this.updateStatus == OperationStatus.InProgress || this.installStatus == OperationStatus.InProgress)
        {
            ImGuiComponents.DisabledButton(Locs.FooterButton_UpdatePlugins);
        }
        else if (this.updateStatus == OperationStatus.Complete)
        {
            ImGui.Button(this.updatePluginCount > 0
                             ? Locs.FooterButton_UpdateComplete(this.updatePluginCount)
                             : Locs.FooterButton_NoUpdates);
        }
        else if (pluginManager.IsAnyPluginOperationInFlight)
        {
            // Started outside the installer, e.g. the auto-update after login; a second round would only queue behind it.
            ImGuiComponents.DisabledButton(Locs.FooterButton_UpdatePlugins);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("已有插件正在安裝或更新（例如登入後的自動更新），等它完成後再按。");
        }
        else
        {
            if (ImGui.Button(Locs.FooterButton_UpdatePlugins))
                this.StartUpdateAll(this.SelectUpdateAllTargets(), null);
        }
    }

    // Caller holds listLock.
    private List<AvailablePluginUpdate> SelectUpdateAllTargets()
        => this.pluginListUpdatable
               .Where(x => x.InstalledPlugin.IsWantedByAnyProfile)
               .ToList();

    private void StartUpdateAll(List<AvailablePluginUpdate> toUpdate, Action<Task<IEnumerable<PluginUpdateStatus>>>? onFinished)
    {
        var pluginManager = Service<PluginManager>.Get();
        var notifications = Service<NotificationManager>.Get();

        this.updateStatus = OperationStatus.InProgress;
        this.loadingIndicatorKind = LoadingIndicatorKind.UpdatingAll;

        var batch = new PluginUpdateBatchProgress(toUpdate);
        this.updateAllBatch = batch;

        var operation = Task.Run(() => pluginManager.UpdatePluginsAsync(toUpdate, false, false, batch));
        var progress = this.NewOperationNotification(
            Locs.Notifications_UpdatingTitle, Locs.Notifications_UpdatingTitle, batch, null);

        progress.FollowAsync(operation)
            .ContinueWith(_ =>
            {
                try
                {
                    this.FinishUpdateAll(
                        operation,
                        progress,
                        notifications,
                        updated => pluginManager.PrintUpdatedPlugins(updated, Locs.PluginUpdateHeader_Chatbox));
                }
                finally
                {
                    onFinished?.Invoke(operation);
                }
            });
    }

    private void FinishUpdateAll(
        Task<IEnumerable<PluginUpdateStatus>> task,
        InstallerOperationNotification progress,
        NotificationManager notifications,
        Action<List<PluginUpdateStatus>> printUpdated)
    {
        this.updateAllBatch = null;
        this.updateStatus = OperationStatus.Complete;
        var outcomeShown = progress.TryFinish(() => DescribeUpdateAllOutcome(task));

        if (task.IsFaulted)
        {
            this.updatePluginCount = 0;
            this.updatedPlugins = null;
            this.DisplayErrorContinuation(task, Locs.ErrorModal_UpdaterFatal);
        }
        else
        {
            this.updatedPlugins = task.Result.Where(res => res.Status == PluginUpdateStatus.StatusKind.Success).ToList();
            this.updatePluginCount = this.updatedPlugins.Count;

            // A plugin that was already up to date was not updated, but it did not fail either.
            var errorPlugins = task.Result.Where(IsUpdateFailure).ToList();
            var errorPluginCount = errorPlugins.Count;

            if (errorPluginCount > 0)
            {
                var errorMessage = this.updatePluginCount > 0
                                       ? Locs.ErrorModal_UpdaterFailPartial(this.updatePluginCount, errorPluginCount)
                                       : Locs.ErrorModal_UpdaterFail(errorPluginCount);

                var hintInsert = errorPlugins
                                 .Aggregate(string.Empty, (current, pluginUpdateStatus) => $"{current}* {pluginUpdateStatus.InternalName} ({PluginUpdateStatus.LocalizeUpdateStatusKind(pluginUpdateStatus.Status)})\n")
                                 .TrimEnd();
                errorMessage += Locs.ErrorModal_HintBlame(hintInsert);

                // DisplayErrorContinuation only shows faulted tasks, and a failed update runs to completion.
                // When the outcome notification already lists the failures, the modal would repeat them later.
                if (!outcomeShown)
                    this.ShowErrorModal(errorMessage);
            }

            if (this.updatePluginCount > 0)
            {
                printUpdated(this.updatedPlugins);
                if (!outcomeShown && errorPluginCount > 0)
                {
                    notifications.AddNotification(ToNotification(DescribeUpdateAllOutcome(task)));
                }
                else if (!outcomeShown)
                {
                    notifications.AddNotification(new Notification
                    {
                        Title = Locs.Notifications_UpdatesInstalledTitle,
                        Content = Locs.Notifications_UpdatesInstalled(this.updatedPlugins),
                        Type = NotificationType.Success,
                        Icon = INotificationIcon.From(FontAwesomeIcon.Download),
                    });
                }

                this.categoryManager.CurrentGroupKind = PluginCategoryManager.GroupKind.Installed;
            }
            else if (errorPluginCount > 0 && !outcomeShown)
            {
                notifications.AddNotification(ToNotification(DescribeUpdateAllOutcome(task)));
            }
            else if (this.updatePluginCount == 0 && !outcomeShown)
            {
                notifications.AddNotification(Locs.Notifications_NoUpdatesFound, Locs.Notifications_NoUpdatesFoundTitle, NotificationType.Info);
            }
        }
    }

    private void DrawErrorModal()
    {
        var modalTitle = Locs.ErrorModal_Title;

        if (ImGui.BeginPopupModal(modalTitle, ref this.errorModalDrawing, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar))
        {
            ImGui.Text(this.errorModalMessage);
            ImGui.Spacing();

            var buttonWidth = 120f;
            ImGui.SetCursorPosX((ImGui.GetWindowWidth() - buttonWidth) / 2);

            if (ImGui.Button(Locs.ErrorModalButton_Ok, new Vector2(buttonWidth, 40)))
            {
                ImGui.CloseCurrentPopup();
                this.errorModalTaskCompletionSource?.SetResult();
            }

            ImGui.EndPopup();
        }

        if (this.errorModalOnNextFrame)
        {
            // NOTE(goat): ImGui cannot open a modal if no window is focused, at the moment.
            // If people click out of the installer into the game while a plugin is installing, we won't be able to show a modal if we don't grab focus.
            ImGui.SetWindowFocus(this.WindowName);

            ImGui.OpenPopup(modalTitle);
            this.errorModalOnNextFrame = false;
            this.errorModalDrawing = true;
        }
    }

    private void DrawUpdateModal()
    {
        var modalTitle = Locs.UpdateModal_Title;

        if (this.updateModalPlugin == null)
            return;

        if (ImGui.BeginPopupModal(modalTitle, ref this.updateModalDrawing, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar))
        {
            ImGui.Text(Locs.UpdateModal_UpdateAvailable(this.updateModalPlugin.Name));
            ImGui.Spacing();

            var buttonWidth = 120f;
            ImGui.SetCursorPosX((ImGui.GetWindowWidth() - ((buttonWidth * 2) - (ImGui.GetStyle().ItemSpacing.Y * 2))) / 2);

            if (ImGui.Button(Locs.UpdateModal_Yes, new Vector2(buttonWidth, 40)))
            {
                ImGui.CloseCurrentPopup();
                this.updateModalTaskCompletionSource?.SetResult(true);
            }

            ImGui.SameLine();

            if (ImGui.Button(Locs.UpdateModal_No, new Vector2(buttonWidth, 40)))
            {
                ImGui.CloseCurrentPopup();
                this.updateModalTaskCompletionSource?.SetResult(false);
            }

            ImGui.EndPopup();
        }

        if (this.updateModalOnNextFrame)
        {
            // NOTE(goat): ImGui cannot open a modal if no window is focused, at the moment.
            // If people click out of the installer into the game while a plugin is installing, we won't be able to show a modal if we don't grab focus.
            ImGui.SetWindowFocus(this.WindowName);

            ImGui.OpenPopup(modalTitle);
            this.updateModalOnNextFrame = false;
            this.updateModalDrawing = true;
        }
    }

    private void DrawTestingWarningModal()
    {
        var modalTitle = Locs.TestingWarningModal_Title;

        if (ImGui.BeginPopupModal(modalTitle, ref this.testingWarningModalDrawing, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar))
        {
            ImGui.Text(Locs.TestingWarningModal_DowngradeBody);

            ImGuiHelpers.ScaledDummy(10);

            var buttonWidth = 120f;
            ImGui.SetCursorPosX((ImGui.GetWindowWidth() - buttonWidth) / 2);

            if (ImGui.Button(Locs.ErrorModalButton_Ok, new Vector2(buttonWidth, 40)))
            {
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }

        if (this.testingWarningModalOnNextFrame)
        {
            // NOTE(goat): ImGui cannot open a modal if no window is focused, at the moment.
            // If people click out of the installer into the game while a plugin is installing, we won't be able to show a modal if we don't grab focus.
            ImGui.SetWindowFocus(this.WindowName);

            ImGui.OpenPopup(modalTitle);
            this.testingWarningModalOnNextFrame = false;
            this.testingWarningModalDrawing = true;
        }
    }

    private Task<bool> ShowDeletePluginConfigWarningModal(string pluginName, bool explainTesting = false)
    {
        this.deletePluginConfigWarningModalOnNextFrame = true;
        this.deletePluginConfigWarningModalPluginName = pluginName;
        this.deletePluginConfigWarningModalExplainTesting = explainTesting;
        this.deletePluginConfigWarningModalTaskCompletionSource = new TaskCompletionSource<bool>();
        return this.deletePluginConfigWarningModalTaskCompletionSource.Task;
    }

    private void DrawDeletePluginConfigWarningModal()
    {
        var modalTitle = Locs.DeletePluginConfigWarningModal_Title;

        if (ImGui.BeginPopupModal(modalTitle, ref this.deletePluginConfigWarningModalDrawing, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar))
        {
            if (this.deletePluginConfigWarningModalExplainTesting)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
                ImGui.Text(Locs.DeletePluginConfigWarningModal_ExplainTesting());
                ImGui.PopStyleColor();
            }

            ImGui.Text(Locs.DeletePluginConfigWarningModal_Body(this.deletePluginConfigWarningModalPluginName));
            ImGui.Spacing();

            var buttonWidth = 120f;
            ImGui.SetCursorPosX((ImGui.GetWindowWidth() - ((buttonWidth * 2) - (ImGui.GetStyle().ItemSpacing.Y * 2))) / 2);

            if (ImGui.Button(Locs.DeletePluginConfirmWarningModal_Yes, new Vector2(buttonWidth, 40)))
            {
                ImGui.CloseCurrentPopup();
                this.deletePluginConfigWarningModalTaskCompletionSource?.SetResult(true);
            }

            ImGui.SameLine();

            if (ImGui.Button(Locs.DeletePluginConfirmWarningModal_No, new Vector2(buttonWidth, 40)))
            {
                ImGui.CloseCurrentPopup();
                this.deletePluginConfigWarningModalTaskCompletionSource?.SetResult(false);
            }

            ImGui.EndPopup();
        }

        if (this.deletePluginConfigWarningModalOnNextFrame)
        {
            // NOTE(goat): ImGui cannot open a modal if no window is focused, at the moment.
            // If people click out of the installer into the game while a plugin is installing, we won't be able to show a modal if we don't grab focus.
            ImGui.SetWindowFocus(this.WindowName);

            ImGui.OpenPopup(modalTitle);
            this.deletePluginConfigWarningModalOnNextFrame = false;
            this.deletePluginConfigWarningModalDrawing = true;
        }
    }

    private void DrawFeedbackModal()
    {
        var modalTitle = Locs.FeedbackModal_Title;

        if (ImGui.BeginPopupModal(modalTitle, ref this.feedbackModalDrawing, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar))
        {
            ImGui.Text(Locs.FeedbackModal_Text(this.feedbackPlugin.Name));

            if (this.feedbackPlugin?.FeedbackMessage != null)
            {
                ImGui.TextWrapped(this.feedbackPlugin.FeedbackMessage);
            }

            if (this.pluginListUpdatable.Any(
                    up => up.InstalledPlugin.Manifest.InternalName == this.feedbackPlugin?.InternalName))
            {
                ImGui.TextColored(ImGuiColors.DalamudRed, Locs.FeedbackModal_HasUpdate);
            }

            ImGui.Spacing();

            ImGui.InputTextMultiline("###FeedbackContent"u8, ref this.feedbackModalBody, 1000, new Vector2(400, 200));

            ImGui.Spacing();

            ImGui.InputText(Locs.FeedbackModal_ContactInformation, ref this.feedbackModalContact, 100);

            ImGui.SameLine();

            if (ImGui.Button(Locs.FeedbackModal_ContactInformationDiscordButton))
            {
                Process.Start(new ProcessStartInfo(Locs.FeedbackModal_ContactInformationDiscordUrl)
                {
                    UseShellExecute = true,
                });
            }

            ImGui.Text(Locs.FeedbackModal_ContactInformationHelp);

            ImGui.TextColored(ImGuiColors.DalamudRed, Locs.FeedbackModal_ContactInformationWarning);

            ImGui.Spacing();

            ImGui.BeginDisabled();
            ImGui.Checkbox(Locs.FeedbackModal_IncludeLastError, ref this.feedbackModalIncludeException);
            ImGui.EndDisabled();
            
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.FeedbackModal_IncludeLastErrorHint);

            ImGui.Spacing();

            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.FeedbackModal_Hint);

            var buttonWidth = 120f;
            ImGui.SetCursorPosX((ImGui.GetWindowWidth() - buttonWidth) / 2);

            if (ImGui.Button(Locs.ErrorModalButton_Ok, new Vector2(buttonWidth, 40)))
            {
                if (string.IsNullOrWhiteSpace(this.feedbackModalContact))
                {
                    this.ShowErrorModal(Locs.FeedbackModal_ContactInformationRequired)
                        .ContinueWith(_ =>
                        {
                            this.feedbackModalOnNextFrameDontClear = true;
                            this.feedbackModalOnNextFrame = true;
                        });
                }
                else
                {
                    if (this.feedbackPlugin != null)
                    {
                        Task.Run(async () => await BugBait.SendFeedback(
                                                 this.feedbackPlugin,
                                                 this.feedbackIsTesting,
                                                 this.feedbackModalBody,
                                                 this.feedbackModalContact,
                                                 this.feedbackModalIncludeException))
                            .ContinueWith(
                                t =>
                                {
                                    var notif = Service<NotificationManager>.Get();
                                    if (t.IsCanceled || t.IsFaulted)
                                    {
                                        notif.AddNotification(
                                            Locs.FeedbackModal_NotificationError,
                                            Locs.FeedbackModal_Title,
                                            NotificationType.Error);
                                    }
                                    else
                                    {
                                        notif.AddNotification(
                                            Locs.FeedbackModal_NotificationSuccess,
                                            Locs.FeedbackModal_Title,
                                            NotificationType.Success);
                                    }
                                });
                    }
                    else
                    {
                        Log.Error("FeedbackPlugin was null.");
                    }

                    if (!string.IsNullOrWhiteSpace(this.feedbackModalContact))
                    {
                        Service<DalamudConfiguration>.Get().LastFeedbackContactDetails = this.feedbackModalContact;
                    }

                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.EndPopup();
        }

        if (this.feedbackModalOnNextFrame)
        {
            ImGui.OpenPopup(modalTitle);
            this.feedbackModalOnNextFrame = false;
            this.feedbackModalDrawing = true;
            if (!this.feedbackModalOnNextFrameDontClear)
            {
                this.feedbackModalBody = string.Empty;
                this.feedbackModalContact = Service<DalamudConfiguration>.Get().LastFeedbackContactDetails;
                this.feedbackModalIncludeException = true;
            }
            else
            {
                this.feedbackModalOnNextFrameDontClear = false;
            }
        }
    }

    private void DrawChangelogList(bool displayDalamud, bool displayPlugins)
    {
        if (this.pluginListInstalled.Count == 0)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.TabBody_SearchNoInstalled);
            return;
        }

        if (this.dalamudChangelogRefreshTask?.IsFaulted == true ||
            this.dalamudChangelogRefreshTask?.IsCanceled == true)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.TabBody_ChangelogError);
            return;
        }

        // Kick off a build whenever no result is pending. This deliberately sits outside the
        // "Changelogs == null" check below: the plugin-list change handlers clear the task to
        // mark the list stale, and gating the rebuild on a null result would mean a repository
        // refresh never reached this page for the rest of the session. Leaving the previous
        // result in place while the new one is built also avoids flashing the loading text.
        if (this.dalamudChangelogManager != null &&
            this.dalamudChangelogRefreshTask == null)
        {
            this.dalamudChangelogRefreshTaskCts = new CancellationTokenSource();
            this.dalamudChangelogRefreshTask =
                Task.Run(this.dalamudChangelogManager.ReloadChangelogAsync, this.dalamudChangelogRefreshTaskCts.Token)
                    .ContinueWith(t =>
                    {
                        if (!t.IsCompletedSuccessfully)
                        {
                            Log.Error(t.Exception, "Failed to load changelogs.");
                        }
                    });
        }

        if (this.dalamudChangelogManager?.Changelogs == null)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.TabBody_LoadingPlugins);
            return;
        }

        IEnumerable<IChangelogEntry> changelogs = null;
        if (displayDalamud && displayPlugins && this.dalamudChangelogManager.Changelogs != null)
        {
            changelogs = this.dalamudChangelogManager.Changelogs;
        }
        else if (displayDalamud && this.dalamudChangelogManager.Changelogs != null)
        {
            changelogs = this.dalamudChangelogManager.Changelogs.OfType<DalamudChangelogEntry>();
        }
        else if (displayPlugins)
        {
            changelogs = this.dalamudChangelogManager.Changelogs.OfType<PluginChangelogEntry>();
        }

        var sortedChangelogs = changelogs?.Where(x => this.searchText.IsNullOrWhitespace() || new FuzzyMatcher(this.searchText.ToLowerInvariant(), MatchMode.FuzzyParts).Matches(x.Title.ToLowerInvariant()) > 0)
                                                            .OrderByDescending(x => x.Date).ToList();

        if (sortedChangelogs == null || sortedChangelogs.Count == 0)
        {
            ImGui.TextColored(
                ImGuiColors.DalamudGrey2,
                this.pluginListInstalled.Any(plugin => !plugin.Manifest.Changelog.IsNullOrEmpty())
                    ? Locs.TabBody_SearchNoMatching
                    : Locs.TabBody_ChangelogNone);

            return;
        }

        foreach (var logEntry in sortedChangelogs)
        {
            this.DrawChangelog(logEntry);
        }
    }

    // Fills availableRows with what the "all plugins" page lists this frame; the caller clears it after drawing.
    private void GatherProxies()
    {
        var availableManifests = this.pluginListAvailable;
        if (availableManifests.Count == 0)
        {
            this.availableRows.Clear();
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.TabBody_SearchNoCompatible);
            return;
        }

        this.availableRows.Build(
            availableManifests,
            this.pluginListInstalled,
            this.isManifestFiltered,
            this.categoryManager,
            Service<DalamudConfiguration>.Get().HiddenPluginInternalName);
    }

#pragma warning disable SA1204
    private static void DrawMutedBodyText(string text, float paddingBefore, float paddingAfter)
#pragma warning restore SA1204
    {
        ImGuiHelpers.ScaledDummy(paddingBefore);

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            DrawCenteredLines(text);
        }

        ImGuiHelpers.ScaledDummy(paddingAfter);
    }

    // The lines text.Split('\n') gives, each centered, without the array and the line strings.
    private static void DrawCenteredLines(string text)
    {
        foreach (var line in text.AsSpan().Split('\n'))
        {
            ImGuiHelpers.CenteredText(text.AsSpan(line));
        }
    }

    private void DrawAvailablePluginListSoil()
    {
        try
        {
            this.GatherProxies();
            this.DrawAvailablePluginListSoilRows();
        }
        finally
        {
            this.availableRows.Clear();
        }
    }

    private void DrawAvailablePluginListSoilRows()
    {
        var proxies = this.availableRows.Rows;
        if (proxies.Count == 0)
            return; // 没有插件可显示
        
        // 按仓库 URL 对插件分组
        this.availableRows.GroupByRepository();
        var proxyGroups = this.availableRows.Groups;
        var groupedRows = this.availableRows.GroupedRows;
        
        var i = 0;
        foreach (var group in proxyGroups)
        {
            var repoUrl = group.Key;
            var hasItems = false;
            
            // 绘制仓库标题
            if (!string.IsNullOrEmpty(repoUrl))
            {
                if (ImGui.Button($"{repoUrl}###repo{i}",
                                 new(ImGui.GetContentRegionAvail().X, 40f + ImGui.GetTextLineHeightWithSpacing())))
                    ImGui.SetClipboardText(repoUrl);
            }
            
            // 绘制该仓库下的所有插件
            for (var row = group.Start; row < group.Start + group.Count; row++)
            {
                var proxy = groupedRows[row];
                hasItems = true;
                
                IPluginManifest applicableManifest = proxy.LocalPlugin != null ? proxy.LocalPlugin.Manifest : proxy.RemoteManifest;

                if (applicableManifest == null)
                    throw new Exception("Could not determine manifest for available plugin");
                
                ImGui.PushID($"{applicableManifest.InternalName}{applicableManifest.AssemblyVersion}");
                
                if (proxy.LocalPlugin != null)
                {
                    var update = PluginInstallerLookup.FindUpdate(this.pluginListUpdatable, proxy.LocalPlugin);
                    this.DrawInstalledPlugin(proxy.LocalPlugin, i++, proxy.RemoteManifest, update);
                }
                else if (proxy.RemoteManifest != null)
                {
                    this.DrawAvailablePlugin(proxy.RemoteManifest, i++);
                }

                ImGui.PopID();
            }
            
            // 如果没有显示任何项目，绘制一个提示
            if (!hasItems)
            {
                ImGui.TextColored(ImGuiColors.DalamudGrey2, 
                    string.IsNullOrWhiteSpace(this.searchText) 
                        ? "此仓库未找到可用插件" 
                        : $"未找到匹配 \"{this.searchText}\" 的插件");
            }
        }

        // Reset the category to "All" if we're on the "Hidden" category and there are no hidden plugins (we removed the last one)
        if (i == 0 && this.categoryManager.CurrentCategoryKind == PluginCategoryManager.CategoryKind.Hidden)
        {
            this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.All;
        }

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            var hasSearch = !this.searchText.IsNullOrEmpty();

            if (i == 0 && !hasSearch)
            {
                DrawMutedBodyText(Locs.TabBody_NoPluginsAvailable, 60, 20);
            }
            else if (i == 0 && hasSearch)
            {
                DrawMutedBodyText(Locs.TabBody_SearchNoMatching, 60, 20);
            }
            else if (hasSearch)
            {
                DrawMutedBodyText(this.GetNoMoreResultsText(), 20, 20);
            }
        }
    }

    private void DrawAvailablePluginList()
    {
        try
        {
            this.GatherProxies();
            this.DrawAvailablePluginListRows();
        }
        finally
        {
            this.availableRows.Clear();
        }
    }

    private void DrawAvailablePluginListRows()
    {
        var i = 0;
        var proxies = this.availableRows.Rows;
        for (var row = 0; row < proxies.Count; row++)
        {
            var proxy = proxies[row];
            IPluginManifest applicableManifest = proxy.LocalPlugin != null ? proxy.LocalPlugin.Manifest : proxy.RemoteManifest;

            if (applicableManifest == null)
                throw new Exception("Could not determine manifest for available plugin");

            ImGui.PushID($"{applicableManifest.InternalName}{applicableManifest.AssemblyVersion}");

            if (proxy.LocalPlugin != null)
            {
                var update = PluginInstallerLookup.FindUpdate(this.pluginListUpdatable, proxy.LocalPlugin);
                this.DrawInstalledPlugin(proxy.LocalPlugin, i++, proxy.RemoteManifest, update);
            }
            else if (proxy.RemoteManifest != null)
            {
                this.DrawAvailablePlugin(proxy.RemoteManifest, i++);
            }

            ImGui.PopID();
        }

        // Reset the category to "All" if we're on the "Hidden" category and there are no hidden plugins (we removed the last one)
        if (i == 0 && this.categoryManager.CurrentCategoryKind == PluginCategoryManager.CategoryKind.Hidden)
        {
            this.categoryManager.CurrentCategoryKind = PluginCategoryManager.CategoryKind.All;
        }

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            var hasSearch = !this.searchText.IsNullOrEmpty();

            if (i == 0 && !hasSearch)
            {
                DrawMutedBodyText(Locs.TabBody_NoPluginsAvailable, 60, 20);
            }
            else if (i == 0 && hasSearch)
            {
                DrawMutedBodyText(Locs.TabBody_SearchNoMatching, 60, 20);
            }
            else if (hasSearch)
            {
                DrawMutedBodyText(this.GetNoMoreResultsText(), 20, 20);
            }
        }
    }

    private void DrawInstalledPluginList(InstalledPluginListFilter filter)
    {
        var pluginList = this.pluginListInstalled;
        var manager = Service<PluginManager>.Get();

        if (pluginList.Count == 0)
        {
            DrawMutedBodyText(Locs.TabBody_SearchNoInstalled, 60, 20);
            return;
        }

        var filteredList = this.installedListBuffer;
        try
        {
            foreach (var plugin in pluginList)
            {
                if (!this.IsManifestFiltered(plugin.Manifest))
                    filteredList.Add(plugin);
            }

            this.installedListSorter.Sort(filteredList, static x => !x.IsDev ? x.Manifest.InstalledFromUrl : string.Empty);
            this.DrawFilteredInstalledPluginList(filteredList, filter, manager);
        }
        finally
        {
            filteredList.Clear();
        }
    }

    private void DrawFilteredInstalledPluginList(List<LocalPlugin> filteredList, InstalledPluginListFilter filter, PluginManager manager)
    {
        if (filteredList.Count == 0)
        {
            DrawMutedBodyText(Locs.TabBody_SearchNoMatching, 60, 20);
            return;
        }

        var drewAny = false;
        var i = 0;
        var lastRepoUrl = string.Empty;
        foreach (var plugin in filteredList)
        {
            if (filter == InstalledPluginListFilter.Testing && !manager.HasTestingOptIn(plugin.Manifest))
                continue;

            // Find applicable update and manifest, if we have them
            AvailablePluginUpdate? update = null;
            RemotePluginManifest? remoteManifest = null;

            if (filter != InstalledPluginListFilter.Dev)
            {
                update = PluginInstallerLookup.FindUpdate(this.pluginListUpdatable, plugin);
                if (filter == InstalledPluginListFilter.Updateable && update == null)
                    continue;

                // Find the applicable remote manifest
                remoteManifest = PluginInstallerLookup.FindManifest(this.pluginListAvailable, plugin.Manifest.InternalName, plugin.Manifest.RepoUrl);
            }
            else if (!plugin.IsDev)
            {
                continue;
            }
            
            if (!plugin.IsDev && remoteManifest != null && lastRepoUrl != remoteManifest.SourceRepo.PluginMasterUrl)
            {
                lastRepoUrl = remoteManifest.SourceRepo.PluginMasterUrl;

                if (ImGui.Button($"{lastRepoUrl}",
                                 new(ImGui.GetContentRegionAvail().X, 40f + ImGui.GetTextLineHeightWithSpacing())))
                    ImGui.SetClipboardText(lastRepoUrl);
            }

            this.DrawInstalledPlugin(plugin, i++, remoteManifest, update);
            drewAny = true;
        }

        if (!drewAny)
        {
            var text = filter switch
            {
                InstalledPluginListFilter.None => Locs.TabBody_NoPluginsInstalled,
                InstalledPluginListFilter.Testing => Locs.TabBody_NoPluginsTesting,
                InstalledPluginListFilter.Updateable => Locs.TabBody_NoPluginsUpdateable,
                InstalledPluginListFilter.Dev => Locs.TabBody_NoPluginsDev,
                _ => throw new ArgumentException(null, nameof(filter)),
            };

            ImGuiHelpers.ScaledDummy(60);

            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            {
                DrawCenteredLines(text);
            }
        }
        else if (!this.searchText.IsNullOrEmpty())
        {
            DrawMutedBodyText(this.GetNoMoreResultsText(), 20, 20);
            ImGuiHelpers.ScaledDummy(20);
        }
    }

    private void DrawPluginCategories()
    {
        var useContentHeight = -40f; // button height + spacing
        var useMenuWidth = 180f;     // works fine as static value, table can be resized by user

        var useContentWidth = ImGui.GetContentRegionAvail().X;

        using var installerMainChild = ImRaii.ChildUnboxed("InstallerCategories"u8, new Vector2(useContentWidth, useContentHeight * ImGuiHelpers.GlobalScale));
        if (installerMainChild.Success)
        {
            using var style = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, ImGuiHelpers.ScaledVector2(5, 0));

            try
            {
                using (var categoriesChild = ImRaii.ChildUnboxed("InstallerCategoriesSelector"u8, new Vector2(useMenuWidth * ImGuiHelpers.GlobalScale, -1), false))
                {
                    if (categoriesChild.Success)
                    {
                        this.DrawPluginCategorySelectors();
                    }
                }

                ImGui.SameLine();

                using var scrollingChild =
                    ImRaii.ChildUnboxed("ScrollingPlugins"u8, new Vector2(-1, -1), false, ImGuiWindowFlags.NoBackground);
                if (scrollingChild.Success)
                {
                    try
                    {
                        this.DrawPluginCategoryContent();
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Could not draw category content");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not draw plugin categories");
            }
        }
    }

    private void DrawPluginCategorySelectors()
    {
        var colorSearchHighlight = Vector4.One;
        unsafe
        {
            var colorPtr = ImGui.GetStyleColorVec4(ImGuiCol.NavHighlight);
            if (colorPtr != null)
            {
                colorSearchHighlight = *colorPtr;
            }
        }

        foreach (var groupInfo in this.categoryManager.GroupList)
        {
            var canShowGroup = (groupInfo.GroupKind != PluginCategoryManager.GroupKind.DevTools) || this.hasDevPlugins;
            if (!canShowGroup)
            {
                continue;
            }

            var isCurrent = groupInfo.GroupKind == this.categoryManager.CurrentGroupKind;
            ImGui.SetNextItemOpen(isCurrent);
            if (ImGui.CollapsingHeader(groupInfo.Name, isCurrent ? ImGuiTreeNodeFlags.OpenOnDoubleClick : ImGuiTreeNodeFlags.None))
            {
                if (!isCurrent)
                {
                    this.categoryManager.CurrentGroupKind = groupInfo.GroupKind;

                    // Reset search text when switching groups
                    this.searchText = string.Empty;
                }

                ImGui.Indent();
                var categoryItemSize = new Vector2(ImGui.GetContentRegionAvail().X - (5 * ImGuiHelpers.GlobalScale), ImGui.GetTextLineHeight());
                foreach (var categoryKind in groupInfo.Categories)
                {
                    var categoryInfo = PluginInstallerLookup.FindCategory(this.categoryManager.CategoryList, categoryKind);

                    switch (categoryInfo.Condition)
                    {
                        case PluginCategoryManager.CategoryInfo.AppearCondition.None:
                            // Do nothing
                            break;
                        case PluginCategoryManager.CategoryInfo.AppearCondition.DoPluginTest:
                            if (!Service<DalamudConfiguration>.Get().DoPluginTest)
                                continue;
                            break;
                                                  case PluginCategoryManager.CategoryInfo.AppearCondition.AnyHiddenPlugins:
                             if (!this.hasHiddenPlugins)
                                  continue;
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    var hasSearchHighlight = this.categoryManager.IsCategoryHighlighted(categoryInfo.CategoryKind);
                    if (hasSearchHighlight)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Text, colorSearchHighlight);
                    }

                    if (ImGui.Selectable(categoryInfo.Name, this.categoryManager.CurrentCategoryKind == categoryKind, ImGuiSelectableFlags.None, categoryItemSize))
                    {
                        this.categoryManager.CurrentCategoryKind = categoryKind;
                    }

                    if (hasSearchHighlight)
                    {
                        ImGui.PopStyleColor();
                    }
                }

                ImGui.Unindent();
                ImGuiHelpers.ScaledDummy(5);
            }
        }
    }

    private void DrawPluginCategoryContent()
    {
        var ready = this.DrawPluginListLoading();
        if (!this.categoryManager.IsSelectionValid || !ready)
        {
            return;
        }

        void DrawWarningIcon()
        {
            ImGuiHelpers.ScaledDummy(10);

            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
            ImGui.PushFont(InterfaceManager.IconFont);
            ImGuiHelpers.CenteredText(FontAwesomeIcon.ExclamationTriangle.ToIconString());
            ImGui.PopFont();
            ImGui.PopStyleColor();
        }

        void DrawLinesCentered(string text)
        {
            var lines = text.Split('\n');
            foreach (var line in lines)
            {
                ImGuiHelpers.CenteredText(line);
            }
        }

        var pm = Service<PluginManager>.Get();
        if (pm.SafeMode)
        {
            DrawWarningIcon();
            DrawLinesCentered(Locs.SafeModeDisclaimer);

            ImGuiHelpers.ScaledDummy(10);
        }

        if (this.staleDalamudNewVersion != null)
        {
            DrawWarningIcon();
            DrawLinesCentered("A new version of Dalamud is available.\n" +
                              "Please restart the game to ensure compatibility with updated plugins.\n" +
                              $"old: {Util.GetScmVersion()} new: {this.staleDalamudNewVersion}");

            ImGuiHelpers.ScaledDummy(10);
        }

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, ImGuiHelpers.ScaledVector2(1, 3));

        var groupInfo = this.categoryManager.CurrentGroup;
        if (this.categoryManager.IsContentDirty)
        {
            // reset opened list of collapsibles when switching between categories
            this.openPluginCollapsibles.Clear();

            // do NOT reset dirty flag when Available group is selected, it will be handled by DrawAvailablePluginList()
            if (groupInfo.GroupKind != PluginCategoryManager.GroupKind.Available)
            {
                this.categoryManager.ResetContentDirty();
            }
        }

        switch (groupInfo.GroupKind)
        {
            case PluginCategoryManager.GroupKind.DevTools:
                // this one is never sorted and remains in hardcoded order from group ctor
                switch (this.categoryManager.CurrentCategoryKind)
                {
                    case PluginCategoryManager.CategoryKind.DevInstalled:
                        this.DrawInstalledPluginList(InstalledPluginListFilter.Dev);
                        break;

                    case PluginCategoryManager.CategoryKind.IconTester:
                        this.DrawImageTester();
                        break;

                    default:
                        ImGui.Text("You found a mysterious category. Please keep it to yourself."u8);
                        break;
                }

                break;
            case PluginCategoryManager.GroupKind.Installed:
                switch (this.categoryManager.CurrentCategoryKind)
                {
                    case PluginCategoryManager.CategoryKind.All:
                        this.DrawInstalledPluginList(InstalledPluginListFilter.None);
                        break;

                    case PluginCategoryManager.CategoryKind.IsTesting:
                        this.DrawInstalledPluginList(InstalledPluginListFilter.Testing);
                        break;

                    case PluginCategoryManager.CategoryKind.UpdateablePlugins:
                        this.DrawInstalledPluginList(InstalledPluginListFilter.Updateable);
                        break;

                    case PluginCategoryManager.CategoryKind.PluginProfiles:
                        this.profileManagerWidget.Draw();
                        break;

                    default:
                        ImGui.Text("You found a secret category. Please feel a sense of pride and accomplishment."u8);
                        break;
                }

                break;
            case PluginCategoryManager.GroupKind.Changelog:
                switch (this.categoryManager.CurrentCategoryKind)
                {
                    case PluginCategoryManager.CategoryKind.All:
                        this.DrawChangelogList(true, true);
                        break;

                    case PluginCategoryManager.CategoryKind.DalamudChangelogs:
                        this.DrawChangelogList(true, false);
                        break;

                    case PluginCategoryManager.CategoryKind.PluginChangelogs:
                        this.DrawChangelogList(false, true);
                        break;

                    default:
                        ImGui.Text("You found a quiet category. Please don't wake it up."u8);
                        break;
                }

                break;
            default:
                if (Service<DalamudConfiguration>.Get().UseSoilPluginManager)
                    this.DrawAvailablePluginListSoil();
                else
                    this.DrawAvailablePluginList();
                break;
        }

        ImGui.PopStyleVar();
    }

    private void DrawImageTester()
    {
        var sectionSize = ImGuiHelpers.GlobalScale * 66;
        var startCursor = ImGui.GetCursorPos();

        ImGui.PushStyleColor(ImGuiCol.Button, true ? new Vector4(0.5f, 0.5f, 0.5f, 0.1f) : Vector4.Zero);

        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.5f, 0.5f, 0.5f, 0.2f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.5f, 0.5f, 0.5f, 0.35f));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0);

        ImGui.Button($"###pluginTesterCollapsibleBtn", new Vector2(ImGui.GetWindowWidth() - (ImGuiHelpers.GlobalScale * 35), sectionSize));

        ImGui.PopStyleVar();

        ImGui.PopStyleColor(3);

        ImGui.SetCursorPos(startCursor);

        var hasIcon = this.testerIcon?.IsCompletedSuccessfully is true;

        var iconTex = this.imageCache.DefaultIcon;
        if (hasIcon) iconTex = this.testerIcon.Result;

        var iconSize = ImGuiHelpers.ScaledVector2(64, 64);

        var cursorBeforeImage = ImGui.GetCursorPos();
        ImGui.Image(iconTex.Handle, iconSize);
        ImGui.SameLine();

        if (this.testerError)
        {
            ImGui.SetCursorPos(cursorBeforeImage);
            ImGui.Image(this.imageCache.TroubleIcon.Handle, iconSize);
            ImGui.SameLine();
        }
        else if (this.testerUpdateAvailable)
        {
            ImGui.SetCursorPos(cursorBeforeImage);
            ImGui.Image(this.imageCache.UpdateIcon.Handle, iconSize);
            ImGui.SameLine();
        }

        ImGuiHelpers.ScaledDummy(5);
        ImGui.SameLine();

        var cursor = ImGui.GetCursorPos();
        // Name
        ImGui.Text("My Cool Plugin"u8);

        // Download count
        var downloadCountText = Locs.PluginBody_AuthorWithDownloadCount("Plugin Enjoyer", 69420);

        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey3, downloadCountText);

        cursor.Y += ImGui.GetTextLineHeightWithSpacing();
        ImGui.SetCursorPos(cursor);

        // Description
        ImGui.TextWrapped("This plugin does very many great things."u8);

        startCursor.Y += sectionSize;
        ImGui.SetCursorPos(startCursor);

        ImGuiHelpers.ScaledDummy(5);

        ImGui.Indent();

        // Description
        ImGui.TextWrapped("This is a description.\nIt has multiple lines.\nTruly descriptive."u8);

        ImGuiHelpers.ScaledDummy(5);

        // Controls
        var disabled = this.updateStatus == OperationStatus.InProgress || this.installStatus == OperationStatus.InProgress;

        var versionString = "1.0.0.0";

        if (disabled)
        {
            ImGuiComponents.DisabledButton(Locs.PluginButton_InstallVersion(versionString));
        }
        else
        {
            var buttonText = Locs.PluginButton_InstallVersion(versionString);
            ImGui.Button($"{buttonText}##{buttonText}testing");
        }

        this.DrawVisitRepoUrlButton("https://google.com", true);

        if (this.testerImages != null)
        {
            ImGuiHelpers.ScaledDummy(5);

            const float thumbFactor = 2.7f;

            var scrollBarSize = 15;
            ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, scrollBarSize);
            ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, Vector4.Zero);

            var width = ImGui.GetWindowWidth();

            if (ImGui.BeginChild(
                    "pluginTestingImageScrolling"u8,
                    new Vector2(width - (70 * ImGuiHelpers.GlobalScale), (PluginImageCache.PluginImageHeight / thumbFactor) + scrollBarSize),
                    false,
                    ImGuiWindowFlags.HorizontalScrollbar |
                    ImGuiWindowFlags.NoScrollWithMouse |
                    ImGuiWindowFlags.NoBackground))
            {
                if (this.testerImages != null && this.testerImages is { Length: > 0 })
                {
                    for (var i = 0; i < this.testerImages.Length; i++)
                    {
                        var popupId = $"pluginTestingImage{i}";
                        var imageTask = this.testerImages[i];
                        if (imageTask == null)
                            continue;

                        if (!imageTask.IsCompleted)
                        {
                            ImGui.Text("Loading..."u8);
                            continue;
                        }

                        if (imageTask.Exception is not null)
                        {
                            ImGui.Text(imageTask.Exception.ToString());
                            continue;
                        }

                        var image = imageTask.Result;

                        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 0);
                        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
                        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Vector2.Zero);

                        if (ImGui.BeginPopup(popupId))
                        {
                            if (ImGui.ImageButton(image.Handle, new Vector2(image.Width, image.Height)))
                                ImGui.CloseCurrentPopup();

                            ImGui.EndPopup();
                        }

                        ImGui.PopStyleVar(3);

                        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Vector2.Zero);

                        float xAct = image.Width;
                        float yAct = image.Height;
                        float xMax = PluginImageCache.PluginImageWidth;
                        float yMax = PluginImageCache.PluginImageHeight;

                        // scale image if undersized
                        if (xAct < xMax && yAct < yMax)
                        {
                            var scale = Math.Min(xMax / xAct, yMax / yAct);
                            xAct *= scale;
                            yAct *= scale;
                        }

                        var size = ImGuiHelpers.ScaledVector2(xAct / thumbFactor, yAct / thumbFactor);
                        if (ImGui.ImageButton(image.Handle, size))
                            ImGui.OpenPopup(popupId);

                        ImGui.PopStyleVar();

                        if (i < this.testerImages.Length - 1)
                        {
                            ImGui.SameLine();
                            ImGuiHelpers.ScaledDummy(5);
                            ImGui.SameLine();
                        }
                    }
                }
            }

            ImGui.EndChild();

            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            ImGui.Unindent();
        }

        ImGuiHelpers.ScaledDummy(20);

        static void CheckImageSize(Task<IDalamudTextureWrap>? imageTask, int maxWidth, int maxHeight, bool requireSquare)
        {
            if (imageTask == null)
                return;

            if (!imageTask.IsCompleted)
            {
                ImGui.Text("Loading..."u8);
                return;
            }

            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);

            if (imageTask.Exception is { } exc)
            {
                ImGui.Text(exc.ToString());
            }
            else
            {
                var image = imageTask.Result;
                if (image.Width > maxWidth || image.Height > maxHeight)
                {
                    ImGui.Text(
                        $"Image is larger than the maximum allowed resolution ({image.Width}x{image.Height} > {maxWidth}x{maxHeight})");
                }

                if (requireSquare && image.Width != image.Height)
                    ImGui.Text($"Image must be square! Current size: {image.Width}x{image.Height}");
            }

            ImGui.PopStyleColor();
        }

        ImGui.InputText("Icon Path"u8, ref this.testerIconPath, 1000);
        if (this.testerIcon != null)
            CheckImageSize(this.testerIcon, PluginImageCache.PluginIconWidth, PluginImageCache.PluginIconHeight, true);
        ImGui.InputText("Image 1 Path"u8, ref this.testerImagePaths[0], 1000);
        if (this.testerImages?.Length > 0)
            CheckImageSize(this.testerImages[0], PluginImageCache.PluginImageWidth, PluginImageCache.PluginImageHeight, false);
        ImGui.InputText("Image 2 Path"u8, ref this.testerImagePaths[1], 1000);
        if (this.testerImages?.Length > 1)
            CheckImageSize(this.testerImages[1], PluginImageCache.PluginImageWidth, PluginImageCache.PluginImageHeight, false);
        ImGui.InputText("Image 3 Path"u8, ref this.testerImagePaths[2], 1000);
        if (this.testerImages?.Length > 2)
            CheckImageSize(this.testerImages[2], PluginImageCache.PluginImageWidth, PluginImageCache.PluginImageHeight, false);
        ImGui.InputText("Image 4 Path"u8, ref this.testerImagePaths[3], 1000);
        if (this.testerImages?.Length > 3)
            CheckImageSize(this.testerImages[3], PluginImageCache.PluginImageWidth, PluginImageCache.PluginImageHeight, false);
        ImGui.InputText("Image 5 Path"u8, ref this.testerImagePaths[4], 1000);
        if (this.testerImages?.Length > 4)
            CheckImageSize(this.testerImages[4], PluginImageCache.PluginImageWidth, PluginImageCache.PluginImageHeight, false);

        var tm = Service<TextureManager>.Get();
        if (ImGui.Button("Load"u8))
        {
            try
            {
                if (this.testerIcon != null)
                {
                    this.testerIcon.Dispose();
                    this.testerIcon = null;
                }

                if (!this.testerIconPath.IsNullOrEmpty())
                {
                    this.testerIcon = tm.Shared.GetFromFile(this.testerIconPath).RentAsync();
                }

                this.testerImages = new Task<IDalamudTextureWrap>?[this.testerImagePaths.Length];

                for (var i = 0; i < this.testerImagePaths.Length; i++)
                {
                    if (this.testerImagePaths[i].IsNullOrEmpty())
                        continue;

                    _ = this.testerImages[i]?.ToContentDisposedTask();
                    this.testerImages[i] = tm.Shared.GetFromFile(this.testerImagePaths[i]).RentAsync();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not load plugin images for testing.");
            }
        }

        ImGui.Checkbox("Failed"u8, ref this.testerError);
        ImGui.Checkbox("Has Update"u8, ref this.testerUpdateAvailable);
    }

    private bool DrawPluginListLoading()
    {
        var pluginManager = Service<PluginManager>.Get();

        var ready = pluginManager.PluginsReady && pluginManager.ReposReady;

        if (!ready)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.TabBody_LoadingPlugins);
        }

        var repos = pluginManager.Repos;
        foreach (var repo in repos)
        {
            if (repo.State == PluginRepositoryState.Fail)
            {
                this.DrawFailedRepos(repos);
                break;
            }
        }

        return ready;
    }

    // One line per failed repository, joined with \n into one text, as the LINQ Aggregate built it.
    private void DrawFailedRepos(List<PluginRepository> repos)
    {
        var failText = Locs.TabBody_DownloadFailed;
        var text = this.failedReposText.Clear();
        var first = true;
        foreach (var repo in repos)
        {
            if (repo.State != PluginRepositoryState.Fail)
                continue;

            if (!first)
                text.Append("\n");
            text.Append(failText).Append(" (").Append(repo.PluginMasterUrl).Append(")");
            first = false;
        }

        if (!first)
            ImGui.TextColored(ImGuiColors.DalamudRed, text.Text);
    }

    // The context menu is the installed plugin's when plugin is set, else availableManifest's; no delegate, so no allocation per row.
    private bool DrawPluginCollapsingHeader(
        string label, LocalPlugin? plugin, IPluginManifest manifest, PluginHeaderFlags flags,
        PluginTestingOptIn? testingOptIn, RemotePluginManifest? availableManifest, int index)
    {
        var isOpen = this.openPluginCollapsibles.Contains(index);

        var sectionSize = ImGuiHelpers.GlobalScale * 66;

        ImGui.Separator();

        const ImGuiWindowFlags childFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        var childSize = new Vector2(ImGui.GetContentRegionAvail().X, sectionSize);

        // Same id text as before; a null Guid? used to format as nothing. Runs for every row in the list, visible or not.
        using var pluginChild = plugin != null
                                    ? ImRaii.ChildUnboxed($"plugin_child_{label}_{plugin.EffectiveWorkingPluginId}_{manifest.InternalName}", childSize, false, childFlags)
                                    : ImRaii.ChildUnboxed($"plugin_child_{label}__{manifest.InternalName}", childSize, false, childFlags);
        if (!pluginChild.Success)
        {
            return isOpen;
        }

        var startCursor = ImGui.GetCursorPos();

        if (flags.HasFlag(PluginHeaderFlags.IsTesting))
        {
            void DrawCautionTape(Vector2 position, Vector2 size, float stripeWidth, float skewAmount)
            {
                var wdl = ImGui.GetWindowDrawList();

                var windowPos = ImGui.GetWindowPos();
                var scroll = new Vector2(ImGui.GetScrollX(), ImGui.GetScrollY());

                var adjustedPosition = windowPos + position - scroll;

                var yellow = ImGui.ColorConvertFloat4ToU32(new Vector4(1.0f, 0.9f, 0.0f, 0.10f));
                var numStripes = (int)(size.X / stripeWidth) + (int)(size.Y / skewAmount) + 1;  // +1 to cover partial stripe

                for (var i = 0; i < numStripes; i++)
                {
                    var x0 = adjustedPosition.X + i * stripeWidth;
                    var x1 = x0 + stripeWidth;
                    var y0 = adjustedPosition.Y;
                    var y1 = y0 + size.Y;

                    var p0 = new Vector2(x0, y0);
                    var p1 = new Vector2(x1, y0);
                    var p2 = new Vector2(x1 - skewAmount, y1);
                    var p3 = new Vector2(x0 - skewAmount, y1);

                    if (i % 2 != 0)
                        continue;

                    wdl.AddQuadFilled(p0, p1, p2, p3, yellow);
                }
            }

            DrawCautionTape(startCursor + new Vector2(0, 1), new Vector2(ImGui.GetWindowWidth(), sectionSize + ImGui.GetStyle().ItemSpacing.Y), ImGuiHelpers.GlobalScale * 40, 20);
        }

        ImGui.PushStyleColor(ImGuiCol.Button, isOpen ? new Vector4(0.5f, 0.5f, 0.5f, 0.1f) : Vector4.Zero);

        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.5f, 0.5f, 0.5f, 0.2f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.5f, 0.5f, 0.5f, 0.35f));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0);

        ImGui.SetCursorPos(startCursor);

        if (ImGui.Button($"###plugin{index}CollapsibleBtn", new Vector2(ImGui.GetContentRegionAvail().X, sectionSize + ImGui.GetStyle().ItemSpacing.Y)))
        {
            if (isOpen)
            {
                this.openPluginCollapsibles.Remove(index);
            }
            else
            {
                this.openPluginCollapsibles.Add(index);
            }

            isOpen = !isOpen;
        }

        if (plugin != null)
            this.DrawInstalledPluginContextMenu(plugin, testingOptIn);
        else if (availableManifest != null)
            this.DrawAvailablePluginContextMenu(availableManifest);

        ImGui.PopStyleVar();

        ImGui.PopStyleColor(3);

        ImGui.SetCursorPos(startCursor);

        var pluginDisabled = plugin is { IsWantedByAnyProfile: false };

        var iconSize = ImGuiHelpers.ScaledVector2(64, 64);
        var cursorBeforeImage = ImGui.GetCursorPos();
        var rectOffset = ImGui.GetWindowContentRegionMin() + ImGui.GetWindowPos();

        var overlayAlpha = 1.0f;
        if (ImGui.IsRectVisible(rectOffset + cursorBeforeImage, rectOffset + cursorBeforeImage + iconSize))
        {
            var iconTex = this.imageCache.DefaultIcon;
            var hasIcon = this.imageCache.TryGetIcon(plugin, manifest, flags.HasFlag(PluginHeaderFlags.IsThirdParty), out var cachedIconTex, out var loadedSince);
            if (hasIcon && cachedIconTex != null)
            {
                iconTex = cachedIconTex;
            }

            const float fadeTime = 0.3f;
            var iconAlpha = 1f;

            if (loadedSince.HasValue)
            {
                float EaseOutCubic(float t) => 1 - MathF.Pow(1 - t, 3);

                var secondsSinceLoad = (float)DateTime.Now.Subtract(loadedSince.Value).TotalSeconds;
                var fadeTo = pluginDisabled || flags.HasFlag(PluginHeaderFlags.IsInstallableOutdated) ? 0.4f : 1f;

                float Interp(float to) => Math.Clamp(EaseOutCubic(Math.Min(secondsSinceLoad, fadeTime) / fadeTime) * to, 0, 1);
                iconAlpha = Interp(fadeTo);
                overlayAlpha = Interp(1f);
            }

            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, iconAlpha);
            ImGui.Image(iconTex.Handle, iconSize);
            ImGui.PopStyleVar();

            ImGui.SameLine();
            ImGui.SetCursorPos(cursorBeforeImage);
        }

        var isLoaded = plugin is { IsLoaded: true };

        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, overlayAlpha);
        if (flags.HasFlag(PluginHeaderFlags.UpdateAvailable))
            ImGui.Image(this.imageCache.UpdateIcon.Handle, iconSize);
        else if ((flags.HasFlag(PluginHeaderFlags.HasTrouble) && !pluginDisabled) || flags.HasFlag(PluginHeaderFlags.IsOrphan) || flags.HasFlag(PluginHeaderFlags.IsIncompatible))
            ImGui.Image(this.imageCache.TroubleIcon.Handle, iconSize);
        else if (flags.HasFlag(PluginHeaderFlags.IsInstallableOutdated))
            ImGui.Image(this.imageCache.OutdatedInstallableIcon.Handle, iconSize);
        else if (pluginDisabled)
            ImGui.Image(this.imageCache.DisabledIcon.Handle, iconSize);
        /* NOTE: Replaced by the checkmarks for now, let's see if that is fine
        else if (isLoaded && isThirdParty)
            ImGui.Image(this.imageCache.ThirdInstalledIcon.ImGuiHandle, iconSize);
        else if (isThirdParty)
            ImGui.Image(this.imageCache.ThirdIcon.ImGuiHandle, iconSize);
        */
        else if (isLoaded)
            ImGui.Image(this.imageCache.InstalledIcon.Handle, iconSize);
        else
            ImGui.Dummy(iconSize);
        ImGui.PopStyleVar();

        ImGui.SameLine();

        ImGuiHelpers.ScaledDummy(5);
        ImGui.SameLine();

        var cursor = ImGui.GetCursorPos();

        // Name
        ImGui.Text(label);

        // Verified Checkmark or dev plugin wrench
        {
            ImGui.SameLine();
            ImGui.Text(" "u8);
            ImGui.SameLine();

            var verifiedOutlineColor = KnownColor.White.Vector() with { W = 0.75f };
            var unverifiedOutlineColor = KnownColor.Black.Vector();
            var verifiedIconColor = KnownColor.RoyalBlue.Vector() with { W = 0.75f };
            var unverifiedIconColor = KnownColor.Orange.Vector();
            var devIconOutlineColor = KnownColor.White.Vector();
            var devIconColor = KnownColor.MediumOrchid.Vector();

            if (plugin is LocalDevPlugin)
                this.DrawFontawesomeIconOutlined(FontAwesomeIcon.Wrench, devIconOutlineColor, devIconColor);
            else if (!flags.HasFlag(PluginHeaderFlags.IsThirdParty))
                this.DrawFontawesomeIconOutlined(FontAwesomeIcon.CheckCircle, verifiedOutlineColor, verifiedIconColor);
            else
                this.DrawFontawesomeIconOutlined(FontAwesomeIcon.ExclamationCircle, unverifiedOutlineColor, unverifiedIconColor);
        }

        // Download count
        var downloadCountText = this.rowText.GetAuthorLine(
            (object?)plugin ?? manifest,
            manifest.Author,
            manifest.DownloadCount,
            BuildAuthorLine);

        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey3, downloadCountText);

        if (flags.HasFlag(PluginHeaderFlags.IsNew))
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.TankBlue, this.rowText.GetShared(ref this.newTagText, static () => Locs.PluginTitleMod_New));
        }

        cursor.Y += ImGui.GetTextLineHeightWithSpacing();
        ImGui.SetCursorPos(cursor);

        // Outdated warning
        if (flags.HasFlag(PluginHeaderFlags.IsIncompatible))
        {
            var bodyText = $"插件 API 版本 ({plugin?.APILevel ?? 0}) 與 Dalamud API 版本 ({PluginManager.DalamudApiLevel}) 不符合，無法使用" + " ";
            if (flags.HasFlag(PluginHeaderFlags.UpdateAvailable))
                bodyText += "\n存在可用更新，可以嘗試更新後再試";
            else
                bodyText += "\n請靜待插件或框架 API 版本相匹配";
            
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed))
                ImGui.TextWrapped(bodyText);
        }
        else if (plugin is { IsBanned: true })
        {
            // Banned warning
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);

            var bodyText = plugin.BanReason.IsNullOrEmpty()
                               ? Locs.PluginBody_Banned
                               : Locs.PluginBody_BannedReason(plugin.BanReason);
            bodyText += " ";

            if (flags.HasFlag(PluginHeaderFlags.UpdateAvailable))
                bodyText += "\n" + Locs.PluginBody_Outdated_CanNowUpdate;
            else
                bodyText += Locs.PluginBody_Outdated_WaitForUpdate;

            ImGui.TextWrapped(bodyText);

            ImGui.PopStyleColor();
        }
        else if (plugin is { IsOrphaned: true })
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextWrapped(Locs.PluginBody_Orphaned);
            ImGui.PopStyleColor();
        }
        else if (plugin is { IsDecommissioned: true, IsThirdParty: false })
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextWrapped(Locs.PluginBody_NoServiceOfficial);
            ImGui.PopStyleColor();
        }
        else if (plugin is { IsDecommissioned: true, IsThirdParty: true })
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);

            ImGui.TextWrapped(
                flags.HasFlag(PluginHeaderFlags.MainRepoCrossUpdate)
                    ? Locs.PluginBody_NoServiceThirdCrossUpdate
                    : Locs.PluginBody_NoServiceThird);

            ImGui.PopStyleColor();
        }
        else if (plugin != null && !plugin.CheckPolicy())
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextWrapped(Locs.PluginBody_Policy);
            ImGui.PopStyleColor();
        }
        else if (plugin is { State: PluginState.LoadError or PluginState.DependencyResolutionFailed })
        {
            // Load failed warning
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextWrapped(Locs.PluginBody_LoadFailed);
            ImGui.PopStyleColor();
        }

        ImGui.SetCursorPosX(cursor.X);

        // Description
        if (plugin is null or { IsOutdated: false, IsBanned: false } && !flags.HasFlag(PluginHeaderFlags.HasTrouble))
        {
            if (!string.IsNullOrWhiteSpace(manifest.Punchline))
            {
                ImGui.TextWrapped(manifest.Punchline);
            }
            else if (!string.IsNullOrWhiteSpace(manifest.Description))
            {
                const int punchlineLen = 200;
                ImGui.TextWrapped(PluginRowTextCache.FirstLine(manifest.Description, punchlineLen));
            }
        }

        startCursor.Y += sectionSize;
        ImGui.SetCursorPos(startCursor);

        return isOpen;
    }

    private void DrawChangelog(IChangelogEntry log)
    {
        ImGui.Separator();

        var startCursor = ImGui.GetCursorPos();

        var iconSize = ImGuiHelpers.ScaledVector2(64, 64);
        var cursorBeforeImage = ImGui.GetCursorPos();
        var rectOffset = ImGui.GetWindowContentRegionMin() + ImGui.GetWindowPos();
        if (ImGui.IsRectVisible(rectOffset + cursorBeforeImage, rectOffset + cursorBeforeImage + iconSize))
        {
            IDalamudTextureWrap icon;
            if (log is PluginChangelogEntry pluginLog)
            {
                icon = this.imageCache.DefaultIcon;
                var hasIcon = this.imageCache.TryGetIcon(pluginLog.Plugin, pluginLog.Plugin.Manifest, pluginLog.Plugin.IsThirdParty, out var cachedIconTex, out _);
                if (hasIcon && cachedIconTex != null)
                {
                    icon = cachedIconTex;
                }
            }
            else
            {
                icon = this.imageCache.CorePluginIcon;
            }

            ImGui.Image(icon.Handle, iconSize);
        }
        else
        {
            ImGui.Dummy(iconSize);
        }

        ImGui.SameLine();

        ImGuiHelpers.ScaledDummy(5);

        ImGui.SameLine();
        var cursor = ImGui.GetCursorPos();
        ImGui.Text(log.Title);

        // This version is on the repository but is not what the user is running. That is
        // scan-at-a-glance information, so it goes on the row rather than into a tooltip -
        // and it reuses the marker the installed-plugin list already uses for the same fact.
        if (log is PluginChangelogEntry { IsAvailableUpdate: true })
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudOrange, Locs.PluginTitleMod_HasUpdate);
        }

        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey3, $" v{log.Version}");
        if (log.Author != null)
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudGrey3, Locs.PluginBody_AuthorWithoutDownloadCount(log.Author));
        }

        if (log.Date != DateTime.MinValue)
        {
            var whenText = log.Date.LocRelativePastLong();
            var whenSize = ImGui.CalcTextSize(whenText);
            ImGui.SameLine(ImGui.GetWindowWidth() - whenSize.X - (25 * ImGuiHelpers.GlobalScale));
            ImGui.TextColored(ImGuiColors.DalamudGrey3, whenText);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Published on " + log.Date.LocAbsolute());
        }

        cursor.Y += ImGui.GetTextLineHeightWithSpacing();
        ImGui.SetCursorPos(cursor);

        ImGui.TextWrapped(log.Text);

        var endCursor = ImGui.GetCursorPos();

        var sectionSize = Math.Max(
            66 * ImGuiHelpers.GlobalScale, // min size due to icons
            endCursor.Y - startCursor.Y);

        startCursor.Y += sectionSize;
        ImGui.SetCursorPos(startCursor);
    }

    private void DrawAvailablePlugin(RemotePluginManifest manifest, int index)
    {
        var configuration = Service<DalamudConfiguration>.Get();
        var pluginManager = Service<PluginManager>.Get();

        var canUseTesting = pluginManager.CanUseTesting(manifest);
        var useTesting = pluginManager.UseTesting(manifest);
        var wasSeen = this.WasPluginSeen(manifest.InternalName);

        var effectiveApiLevel = useTesting ? manifest.TestingDalamudApiLevel.Value : manifest.DalamudApiLevel;
        var isOutdated = effectiveApiLevel < PluginManager.DalamudApiLevel;

        var isIncompatible = manifest.MinimumDalamudVersion != null &&
                             manifest.MinimumDalamudVersion > Util.AssemblyVersionParsed;

        var enableInstallButton = this.updateStatus != OperationStatus.InProgress &&
                                  this.installStatus != OperationStatus.InProgress &&
                                  !isOutdated &&
                                  !isIncompatible;

        // Check for valid versions
        if ((useTesting && manifest.TestingAssemblyVersion == null) || manifest.AssemblyVersion == null)
        {
            // Without a valid version, quit
            return;
        }

        // Title modifiers, in the order they are appended to the name
        var mods = AvailableTitleMods.None;

        // Testing
        if (useTesting)
            mods |= AvailableTitleMods.TestingVersion;
        else if (manifest.IsTestingExclusive)
            mods |= AvailableTitleMods.TestingExclusive;
        else if (canUseTesting)
            mods |= AvailableTitleMods.TestingAvailable;

        if (isIncompatible)
            mods |= AvailableTitleMods.Incompatible;

        var label = this.rowText.GetLabel(manifest, manifest.Name, (int)mods, static (name, m) => BuildAvailableTitle(name, (AvailableTitleMods)m));

        var isThirdParty = manifest.SourceRepo.IsThirdParty;

        ImGui.PushID($"available{index}{manifest.InternalName}");

        var flags = PluginHeaderFlags.None;
        if (isThirdParty)
            flags |= PluginHeaderFlags.IsThirdParty;
        if (!wasSeen)
            flags |= PluginHeaderFlags.IsNew;
        if (isOutdated)
            flags |= PluginHeaderFlags.IsInstallableOutdated;
        if (useTesting || manifest.IsTestingExclusive)
            flags |= PluginHeaderFlags.IsTesting;
        if (isIncompatible)
            flags |= PluginHeaderFlags.IsIncompatible;

        if (this.DrawPluginCollapsingHeader(label, null, manifest, flags, null, manifest, index))
        {
            if (!wasSeen)
                configuration.SeenPluginInternalName.Add(manifest.InternalName);

            ImGuiHelpers.ScaledDummy(5);

            ImGui.Indent();

            // Installable from
            var repoText = Locs.PluginBody_Plugin3rdPartyRepo(manifest.SourceRepo.PluginMasterUrl);
            ImGui.TextColored(ImGuiColors.DalamudGrey3, repoText);

            ImGuiHelpers.ScaledDummy(2);

            // Description
            if (!string.IsNullOrWhiteSpace(manifest.Description))
            {
                ImGui.TextWrapped(manifest.Description);
            }

            ImGuiHelpers.ScaledDummy(5);

            var versionString = useTesting
                                    ? $"{manifest.TestingAssemblyVersion}"
                                    : $"{manifest.AssemblyVersion}";

            if (pluginManager.SafeMode)
            {
                ImGuiComponents.DisabledButton(Locs.PluginButton_SafeMode);
            }
            else if (!enableInstallButton)
            {
                ImGuiComponents.DisabledButton(Locs.PluginButton_InstallVersion(versionString));
            }
            else if (PluginInstallerLookup.FindSameNameOtherSource(this.pluginListInstalled, manifest) is { } clash)
            {
                ImGuiComponents.DisabledButton(Locs.PluginButton_InstallVersion(versionString));
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    ImGui.SetTooltip(Locs.PluginButtonToolTip_SameNameOtherSource(
                                         FleetCompat.DescribeSource(clash.Manifest.InstalledFromUrl, clash.Manifest.RepoUrl)));
                }
            }
            else
            {
                using var color = ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed.Darken(0.3f).Fade(0.4f));
                var buttonText = Locs.PluginButton_InstallVersion(versionString);
                if (ImGui.Button($"{buttonText}##{buttonText}{index}"))
                {
                    this.StartInstall(manifest, useTesting);
                }
            }

            ImGui.SameLine();
            ImGuiHelpers.ScaledDummy(10);
            ImGui.SameLine();

            if (this.DrawVisitRepoUrlButton(manifest.RepoUrl, true))
            {
                ImGui.SameLine();
                ImGuiHelpers.ScaledDummy(3);
            }

            if (!manifest.SourceRepo.IsThirdParty && manifest.AcceptsFeedback && !isOutdated)
            {
                ImGui.SameLine();
                this.DrawSendFeedbackButton(manifest, false, true);
            }

            ImGuiHelpers.ScaledDummy(5);

            if (this.DrawPluginImages(null, manifest, isThirdParty, index))
                ImGuiHelpers.ScaledDummy(5);

            ImGui.Unindent();
        }

        ImGui.PopID();
    }

    // Runs for every row, every frame; the menu body has lambdas capturing the manifest, so it lives in its own method.
    private void DrawAvailablePluginContextMenu(RemotePluginManifest manifest)
    {
        if (ImGui.BeginPopupContextItem("ItemContextMenu"u8))
        {
            this.DrawAvailablePluginContextMenuItems(manifest);
            ImGui.EndPopup();
        }
    }

    private void DrawAvailablePluginContextMenuItems(RemotePluginManifest manifest)
    {
        var configuration = Service<DalamudConfiguration>.Get();
        var pluginManager = Service<PluginManager>.Get();

        var hasTestingVersionAvailable = configuration.DoPluginTest && manifest.IsAvailableForTesting;

        if (hasTestingVersionAvailable)
        {
            var clash = PluginInstallerLookup.FindSameNameOtherSource(this.pluginListInstalled, manifest) != null;
            if (ImGui.Selectable(Locs.PluginContext_InstallTestingVersion, false, clash ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None) && !clash)
            {
                EnsureHaveTestingOptIn(manifest);
                this.StartInstall(manifest, true);
            }

            ImGui.Separator();
        }

        if (ImGui.Selectable(Locs.PluginContext_MarkAllSeen))
        {
            configuration.SeenPluginInternalName.AddRange(this.pluginListAvailable.Select(x => x.InternalName));
            configuration.QueueSave();
            pluginManager.RefilterPluginMasters();
        }

        var isHidden = configuration.HiddenPluginInternalName.Contains(manifest.InternalName);
        switch (isHidden)
        {
            case false when ImGui.Selectable(Locs.PluginContext_HidePlugin):
                configuration.HiddenPluginInternalName.Add(manifest.InternalName);
                configuration.QueueSave();
                pluginManager.RefilterPluginMasters();
                break;
            case true when ImGui.Selectable(Locs.PluginContext_UnhidePlugin):
                configuration.HiddenPluginInternalName.Remove(manifest.InternalName);
                configuration.QueueSave();
                pluginManager.RefilterPluginMasters();
                break;
        }

        if (ImGui.Selectable(Locs.PluginContext_DeletePluginConfig))
        {
            this.ShowDeletePluginConfigWarningModal(manifest.Name).ContinueWith(t =>
            {
                var shouldDelete = t.Result;

                if (shouldDelete)
                {
                    Log.Debug($"Deleting config for {manifest.InternalName}");

                    this.installStatus = OperationStatus.InProgress;

                    Task.Run(() =>
                        {
                            pluginManager.PluginConfigs.Delete(manifest.InternalName);
                            var dir = pluginManager.PluginConfigs.GetDirectory(manifest.InternalName);

                            if (Directory.Exists(dir))
                                Directory.Delete(dir, true);
                        })
                        .ContinueWith(task =>
                        {
                            this.installStatus = OperationStatus.Idle;

                            this.DisplayErrorContinuation(task, Locs.ErrorModal_DeleteConfigFail(manifest.InternalName));
                        });
                }
            });
        }
    }

    private void DrawInstalledPlugin(LocalPlugin plugin, int index, RemotePluginManifest? remoteManifest, AvailablePluginUpdate? availablePluginUpdate, bool showInstalled = false)
    {
        var configuration = Service<DalamudConfiguration>.Get();
        var commandManager = Service<CommandManager>.Get();

        var testingOptIn = PluginInstallerLookup.FindTestingOptIn(configuration.PluginTestingOptIns, plugin.Manifest.InternalName);
        var trouble = false;

        // Title modifiers, in the order they are appended to the name
        var mods = InstalledTitleMods.None;

        // Testing
        if (plugin.IsTesting)
            mods |= InstalledTitleMods.TestingVersion;

        var hasTestingAvailable = PluginInstallerLookup.HasTestingAvailable(this.pluginListAvailable, plugin.InternalName);
        if (hasTestingAvailable && configuration.DoPluginTest && testingOptIn == null)
            mods |= InstalledTitleMods.TestingAvailable;

        // Freshly installed
        if (showInstalled)
            mods |= InstalledTitleMods.Installed;

        // Disabled
        if (!plugin.IsWantedByAnyProfile || !plugin.CheckPolicy())
        {
            mods |= InstalledTitleMods.Disabled;
            trouble = true;
        }

        // Load error
        if (plugin.State is PluginState.LoadError or PluginState.DependencyResolutionFailed && plugin.CheckPolicy()
            && !plugin.IsOutdated && !plugin.IsBanned && !plugin.IsOrphaned)
        {
            mods |= InstalledTitleMods.LoadError;
            trouble = true;
        }

        // Unload error
        if (plugin.State == PluginState.UnloadError)
        {
            mods |= InstalledTitleMods.UnloadError;
            trouble = true;
        }

        // Dev plugins can never update
        if (plugin.IsDev)
            availablePluginUpdate = null;

        // Update available
        if (availablePluginUpdate != null)
            mods |= InstalledTitleMods.HasUpdate;

        // Freshly updated
        var thisWasUpdated = false;
        if (this.updatedPlugins != null && !plugin.IsDev)
        {
            var update = PluginInstallerLookup.FindUpdateStatus(this.updatedPlugins, plugin.Manifest.InternalName);
            if (update != null)
            {
                if (update.Status == PluginUpdateStatus.StatusKind.Success)
                {
                    thisWasUpdated = true;
                    mods |= InstalledTitleMods.Updated;
                }
                else
                {
                    mods |= InstalledTitleMods.UpdateFailed;
                }
            }
        }

        // Outdated API level
        if (plugin.IsOutdated)
        {
            mods |= InstalledTitleMods.OutdatedError;
            trouble = true;
        }

        // Banned
        if (plugin.IsBanned)
        {
            mods |= InstalledTitleMods.BannedError;
            trouble = true;
        }

        // Out of service
        if (plugin.IsDecommissioned && !plugin.IsOrphaned)
        {
            mods |= InstalledTitleMods.NoService;
            trouble = true;
        }

        // Scheduled for deletion
        if (plugin.Manifest.ScheduledForDeletion)
            mods |= InstalledTitleMods.ScheduledForDeletion;

        var label = this.rowText.GetLabel(plugin, plugin.Manifest.Name, (int)mods, static (name, m) => BuildInstalledTitle(name, (InstalledTitleMods)m));

        ImGui.PushID($"installed{index}{plugin.Manifest.InternalName}");

        var applicableChangelog = plugin.IsTesting ? remoteManifest?.TestingChangelog : remoteManifest?.Changelog;
        var hasChangelog = !applicableChangelog.IsNullOrWhitespace();
        var didDrawApplicableChangelogInsideCollapsible = false;

        Version? availablePluginUpdateVersion = null;
        string? availableChangelog = null;
        var didDrawAvailableChangelogInsideCollapsible = false;

        if (availablePluginUpdate != null)
        {
            availablePluginUpdateVersion =
                availablePluginUpdate.UseTesting ?
                    availablePluginUpdate.UpdateManifest.TestingAssemblyVersion :
                    availablePluginUpdate.UpdateManifest.AssemblyVersion;

            availableChangelog =
                availablePluginUpdate.UseTesting ?
                    availablePluginUpdate.UpdateManifest.TestingChangelog :
                    availablePluginUpdate.UpdateManifest.Changelog;
        }

        var flags = PluginHeaderFlags.None;
        if (plugin.IsThirdParty)
            flags |= PluginHeaderFlags.IsThirdParty;
        if (trouble)
            flags |= PluginHeaderFlags.HasTrouble;
        if (availablePluginUpdate != null)
            flags |= PluginHeaderFlags.UpdateAvailable;
        if (plugin.IsOrphaned)
            flags |= PluginHeaderFlags.IsOrphan;
        if (plugin.IsTesting)
            flags |= PluginHeaderFlags.IsTesting;

        if (this.DrawPluginCollapsingHeader(label, plugin, plugin.Manifest, flags, testingOptIn, null, index))
        {
            if (!this.WasPluginSeen(plugin.Manifest.InternalName))
                configuration.SeenPluginInternalName.Add(plugin.Manifest.InternalName);

            var manifest = plugin.Manifest;

            ImGui.Indent();

            // Name
            ImGui.Text(manifest.Name);

            // Download count
            var downloadText = plugin.IsDev
                                   ? Locs.PluginBody_AuthorWithoutDownloadCount(manifest.Author)
                                   : this.rowText.GetAuthorLine(plugin, manifest.Author, manifest.DownloadCount, BuildAuthorLine);

            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudGrey3, downloadText);

            var isThirdParty = plugin.IsThirdParty;

            // Installed from
            if (plugin.IsDev)
            {
                var fileText = Locs.PluginBody_DevPluginPath(plugin.DllFile.FullName);
                ImGui.TextColored(ImGuiColors.DalamudGrey3, fileText);
            }
            else
            {
                var repoText = this.rowText.GetRepoLine(plugin, manifest.InstalledFromUrl, BuildRepoLine);
                ImGui.TextColored(ImGuiColors.DalamudGrey3, repoText);
            }

            // Description
            if (!string.IsNullOrWhiteSpace(manifest.Description))
            {
                ImGui.TextWrapped(manifest.Description);
            }

            // Working Plugin ID
            if (this.hasDevPlugins)
            {
                ImGuiHelpers.ScaledDummy(3);
                ImGui.TextColored(ImGuiColors.DalamudGrey, $"WorkingPluginId: {plugin.EffectiveWorkingPluginId}");
                ImGui.TextColored(ImGuiColors.DalamudGrey, $"Command prefix: {ConsoleManagerPluginUtil.GetSanitizedNamespaceName(plugin.InternalName)}");
                ImGuiHelpers.ScaledDummy(3);
            }

            // Available commands (if loaded)
            if (plugin.IsLoaded)
                this.DrawInstalledPluginCommands(plugin, commandManager);

            if (plugin is LocalDevPlugin devPlugin)
            {
                this.DrawDevPluginValidationIssues(devPlugin);
                ImGuiHelpers.ScaledDummy(5);
            }

            // Controls
            this.DrawPluginControlButton(plugin, availablePluginUpdate);
            this.DrawDevPluginButtons(plugin);
            this.DrawVisitRepoUrlButton(plugin.Manifest.RepoUrl, false);
            this.DrawDeletePluginButton(plugin);

            if (availablePluginUpdate != null && !plugin.IsDev)
            {
                ImGui.SameLine();
                this.DrawUpdateSinglePluginButton(availablePluginUpdate);
            }

            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudGrey3, $" v{plugin.EffectiveVersion}");

            ImGuiHelpers.ScaledDummy(5);

            if (this.DrawPluginImages(plugin, manifest, isThirdParty, index))
                ImGuiHelpers.ScaledDummy(5);

            ImGui.Unindent();

            if (hasChangelog)
            {
                if (ImGui.TreeNode(Locs.PluginBody_CurrentChangeLog(plugin.EffectiveVersion)))
                {
                    didDrawApplicableChangelogInsideCollapsible = true;
                    this.DrawInstalledPluginChangelog(applicableChangelog);
                    ImGui.TreePop();
                }
            }

            if (!availableChangelog.IsNullOrWhitespace() && ImGui.TreeNode(Locs.PluginBody_UpdateChangeLog(availablePluginUpdateVersion)))
            {
                this.DrawInstalledPluginChangelog(availableChangelog);
                ImGui.TreePop();
                didDrawAvailableChangelogInsideCollapsible = true;
            }
        }

        if (thisWasUpdated &&
            hasChangelog &&
            !didDrawApplicableChangelogInsideCollapsible)
        {
            this.DrawInstalledPluginChangelog(applicableChangelog);
        }

        if (this.categoryManager.CurrentCategoryKind == PluginCategoryManager.CategoryKind.UpdateablePlugins &&
            !availableChangelog.IsNullOrWhitespace() &&
            !didDrawAvailableChangelogInsideCollapsible)
        {
            this.DrawInstalledPluginChangelog(availableChangelog);
        }

        ImGui.PopID();
    }

    private void DrawInstalledPluginCommands(LocalPlugin plugin, CommandManager commandManager)
    {
        var commands = this.commandLists.GetOrCreateValue(plugin).Get(commandManager, plugin.Manifest.InternalName);

        var any = false;
        foreach (var command in commands)
        {
            if (!command.Info.ShowInHelp)
                continue;

            if (!any)
                ImGui.Dummy(ImGuiHelpers.ScaledVector2(10f, 10f));
            any = true;
            ImGui.TextWrapped($"{command.Command} → {command.Info.HelpMessage}");
        }

        if (any)
            ImGuiHelpers.ScaledDummy(3);
    }

    /// <summary>An installed plugin's title: its name and the modifiers, appended in the order the installer always used.</summary>
    /// <param name="name">The name.</param>
    /// <param name="mods">The modifiers.</param>
    /// <returns>The title.</returns>
#pragma warning disable SA1202, SA1204
    internal static string BuildInstalledTitle(string name, InstalledTitleMods mods)
#pragma warning restore SA1202, SA1204
    {
        var label = name;
        if (mods.HasFlag(InstalledTitleMods.TestingVersion))
            label += Locs.PluginTitleMod_TestingVersion;
        if (mods.HasFlag(InstalledTitleMods.TestingAvailable))
            label += Locs.PluginTitleMod_TestingAvailable;
        if (mods.HasFlag(InstalledTitleMods.Installed))
            label += Locs.PluginTitleMod_Installed;
        if (mods.HasFlag(InstalledTitleMods.Disabled))
            label += Locs.PluginTitleMod_Disabled;
        if (mods.HasFlag(InstalledTitleMods.LoadError))
            label += Locs.PluginTitleMod_LoadError;
        if (mods.HasFlag(InstalledTitleMods.UnloadError))
            label += Locs.PluginTitleMod_UnloadError;
        if (mods.HasFlag(InstalledTitleMods.HasUpdate))
            label += Locs.PluginTitleMod_HasUpdate;
        if (mods.HasFlag(InstalledTitleMods.Updated))
            label += Locs.PluginTitleMod_Updated;
        if (mods.HasFlag(InstalledTitleMods.UpdateFailed))
            label += Locs.PluginTitleMod_UpdateFailed;
        if (mods.HasFlag(InstalledTitleMods.OutdatedError))
            label += Locs.PluginTitleMod_OutdatedError;
        if (mods.HasFlag(InstalledTitleMods.BannedError))
            label += Locs.PluginTitleMod_BannedError;
        if (mods.HasFlag(InstalledTitleMods.NoService))
            label += Locs.PluginTitleMod_NoService;
        if (mods.HasFlag(InstalledTitleMods.ScheduledForDeletion))
            label += Locs.PluginTitleMod_ScheduledForDeletion;
        return label;
    }

    /// <summary>An installable plugin's title: its name and the modifiers, appended in the order the installer always used.</summary>
    /// <param name="name">The name.</param>
    /// <param name="mods">The modifiers.</param>
    /// <returns>The title.</returns>
#pragma warning disable SA1202, SA1204
    internal static string BuildAvailableTitle(string name, AvailableTitleMods mods)
#pragma warning restore SA1202, SA1204
    {
        var label = name;
        if (mods.HasFlag(AvailableTitleMods.TestingVersion))
            label += Locs.PluginTitleMod_TestingVersion;
        if (mods.HasFlag(AvailableTitleMods.TestingExclusive))
            label += Locs.PluginTitleMod_TestingExclusive;
        if (mods.HasFlag(AvailableTitleMods.TestingAvailable))
            label += Locs.PluginTitleMod_TestingAvailable;
        if (mods.HasFlag(AvailableTitleMods.Incompatible))
            label += Locs.PluginTitleMod_Incompatible;
        return label;
    }

    private void OnLocalizationChanged(string langCode) => this.rowText.InvalidateLocalized();

    private void DrawInstalledPluginChangelog(string changelog)
    {
        ImGuiHelpers.ScaledDummy(5);

        ImGui.PushStyleColor(ImGuiCol.ChildBg, this.changelogBgColor);
        ImGui.PushStyleColor(ImGuiCol.Text, this.changelogTextColor);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(7, 5));

        if (ImGui.BeginChild("##changelog"u8, new Vector2(-1, 100), true, ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoNavInputs | ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.Text("Changelog:"u8);
            ImGuiHelpers.ScaledDummy(2);
            ImGui.TextWrapped(changelog!);
        }

        ImGui.EndChild();

        ImGui.PopStyleVar();
        ImGui.PopStyleColor(2);
    }

    // Runs for every row, every frame; the menu body has lambdas capturing the plugin, so it lives in its own method.
    private void DrawInstalledPluginContextMenu(LocalPlugin plugin, PluginTestingOptIn? optIn)
    {
        if (ImGui.BeginPopupContextItem("InstalledItemContextMenu"u8))
        {
            this.DrawInstalledPluginContextMenuItems(plugin, optIn);
            ImGui.EndPopup();
        }
    }

    private unsafe void DrawInstalledPluginContextMenuItems(LocalPlugin plugin, PluginTestingOptIn? optIn)
    {
        var pluginManager = Service<PluginManager>.Get();
        var configuration = Service<DalamudConfiguration>.Get();

        if (configuration.DoPluginTest)
        {
            var repoManifest = this.pluginListAvailable.FirstOrDefault(x => x.InternalName == plugin.Manifest.InternalName);
            if (repoManifest?.IsTestingExclusive == true)
                ImGui.BeginDisabled();

            if (ImGui.MenuItem(Locs.PluginContext_TestingOptIn, optIn != null))
            {
                if (optIn != null)
                {
                    configuration.PluginTestingOptIns!.Remove(optIn);

                    if (plugin.Manifest.TestingAssemblyVersion > repoManifest?.AssemblyVersion)
                    {
                        this.testingWarningModalOnNextFrame = true;
                    }
                }
                else
                {
                    EnsureHaveTestingOptIn(plugin.Manifest);
                }

                configuration.QueueSave();
                _ = pluginManager.ReloadPluginMastersAsync();
            }

            if (repoManifest?.IsTestingExclusive == true)
                ImGui.EndDisabled();
        }

        if (ImGui.MenuItem(Locs.PluginContext_DeletePluginConfigReload))
        {
            this.ShowDeletePluginConfigWarningModal(plugin.Manifest.Name, optIn != null).ContinueWith(t =>
            {
                var shouldDelete = t.Result;

                if (shouldDelete)
                {
                    Log.Debug($"Deleting config for {plugin.Manifest.InternalName}");

                    this.installStatus = OperationStatus.InProgress;

                    Task.Run(() => pluginManager.DeleteConfigurationAsync(plugin))
                        .ContinueWith(task =>
                        {
                            this.installStatus = OperationStatus.Idle;

                            this.DisplayErrorContinuation(task, Locs.ErrorModal_DeleteConfigFail(plugin.Manifest.InternalName));
                        });
                }
            });
        }
    }

    private void DrawPluginControlButton(LocalPlugin plugin, AvailablePluginUpdate? availableUpdate)
    {
        var notifications = Service<NotificationManager>.Get();
        var pluginManager = Service<PluginManager>.Get();
        var profileManager = Service<ProfileManager>.Get();
        var config = Service<DalamudConfiguration>.Get();

        var applicableForProfiles = plugin.Manifest.SupportsProfiles /*&& !plugin.IsDev*/;
        var wantingProfileCount = profileManager.CountProfilesWanting(plugin.EffectiveWorkingPluginId, out var firstWantingProfile);
        var isInSingleProfile = wantingProfileCount == 1;
        var isDefaultPlugin = profileManager.IsInDefaultProfile(plugin.EffectiveWorkingPluginId);

        // Disable everything if the updater is running or another plugin is operating
        var disabled = this.updateStatus == OperationStatus.InProgress || this.installStatus == OperationStatus.InProgress;

        // Disable everything if the plugin is outdated
        disabled = disabled || (plugin.IsOutdated && !pluginManager.LoadAllApiLevels && !plugin.IsDev) || plugin.IsBanned;

        // Disable everything if the plugin is orphaned
        // Control will immediately be disabled once the plugin is disabled
        disabled = disabled || (plugin.IsOrphaned && !plugin.IsLoaded);

        // Disable everything if the plugin failed to load
        // Now handled by the first case below
        // disabled = disabled || plugin.State == PluginState.LoadError || plugin.State == PluginState.DependencyResolutionFailed;

        // Disable everything if we're loading plugins
        disabled = disabled || plugin.State == PluginState.Loading || plugin.State == PluginState.Unloading;

        // Disable everything if we're applying profiles
        disabled = disabled || profileManager.IsBusy;

        var toggleId = plugin.Manifest.InternalName;
        var isLoadedAndUnloadable = plugin.State is PluginState.Loaded or PluginState.DependencyResolutionFailed;

        // StyleModelV1.DalamudStandard.Push();

        if (ImGui.BeginPopup($"###pluginProfileChooser{plugin.Manifest.InternalName}"))
        {
            this.DrawPluginProfileChooser(plugin, profileManager);
            ImGui.EndPopup();
        }

        var inMultipleProfiles = !isDefaultPlugin && !isInSingleProfile;
        var inSingleNonDefaultProfileWhichIsDisabled =
            isInSingleProfile && !firstWantingProfile!.IsEnabled;

        if (plugin.State is PluginState.UnloadError or PluginState.LoadError or PluginState.DependencyResolutionFailed && !plugin.IsDev && !plugin.IsOutdated)
        {
            ImGuiComponents.DisabledToggleButton(toggleId, false);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_LoadUnloadFailed);
        }
        else if (this.enableDisableStatus == OperationStatus.InProgress && this.enableDisableWorkingPluginId == plugin.EffectiveWorkingPluginId)
        {
            ImGuiComponents.DisabledToggleButton(toggleId, this.loadingIndicatorKind == LoadingIndicatorKind.EnablingSingle);
        }
        else if (disabled || inMultipleProfiles || inSingleNonDefaultProfileWhichIsDisabled || pluginManager.SafeMode)
        {
            ImGuiComponents.DisabledToggleButton(toggleId, isLoadedAndUnloadable);

            if (pluginManager.SafeMode && ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_SafeMode);
            else if (inMultipleProfiles && ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_NeedsToBeInSingleProfile);
            else if (inSingleNonDefaultProfileWhichIsDisabled && ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_SingleProfileDisabled(firstWantingProfile!.Name));
        }
        else
        {
            if (ImGuiComponents.ToggleButton(toggleId, ref isLoadedAndUnloadable))
            {
                this.TogglePluginFromInstaller(plugin, availableUpdate, firstWantingProfile, isLoadedAndUnloadable, notifications);
            }
        }

        // StyleModelV1.DalamudStandard.Pop();

        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(15, 0);

        if (plugin.State == PluginState.Loaded)
        {
            // Only if the plugin isn't broken.
            this.DrawOpenPluginSettingsButton(plugin);

            ImGui.SameLine();
            ImGuiHelpers.ScaledDummy(5, 0);
        }

        if (applicableForProfiles && config.ProfilesEnabled)
        {
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Toolbox))
            {
                ImGui.OpenPopup($"###pluginProfileChooser{plugin.Manifest.InternalName}");
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_PickProfiles);
        }
        else if (!applicableForProfiles && config.ProfilesEnabled)
        {
            ImGui.SameLine();

            ImGui.BeginDisabled();
            ImGuiComponents.IconButton(FontAwesomeIcon.Toolbox);
            ImGui.EndDisabled();

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_ProfilesNotSupported);
        }
    }

    // What a click on an installed plugin's toggle does; kept out of DrawPluginControlButton for its lambdas.
    // The profile is the first that wanted the plugin when the row was drawn; none throws as First() did.
    private void TogglePluginFromInstaller(
        LocalPlugin plugin, AvailablePluginUpdate? availableUpdate, Profile? firstWantingProfile, bool isLoadedAndUnloadable,
        NotificationManager notifications)
    {
        var applicableProfile = firstWantingProfile ?? throw new InvalidOperationException("Sequence contains no elements");
        Log.Verbose("Switching {InternalName} in {Profile} to {State}",
                    plugin.InternalName, applicableProfile, isLoadedAndUnloadable);

        try
        {
            // Reload the devPlugin manifest if it's a dev plugin
            // The plugin might rely on changed values in the manifest
            if (plugin is LocalDevPlugin devPlugin)
            {
                devPlugin.ReloadManifest();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not reload DevPlugin manifest");
        }

        // NOTE: We don't use the profile manager to actually handle loading/unloading here,
        // because that might cause us to show an error if a plugin we don't actually care about
        // fails to load/unload. Instead, we just do it ourselves and then update the profile.
        // There is probably a smarter way to handle this, but it's probably more code.
        if (!isLoadedAndUnloadable)
        {
            this.enableDisableStatus = OperationStatus.InProgress;
            this.loadingIndicatorKind = LoadingIndicatorKind.DisablingSingle;
            this.enableDisableWorkingPluginId = plugin.EffectiveWorkingPluginId;

            Task.Run(async () =>
            {
                await plugin.UnloadAsync();
                await applicableProfile.AddOrUpdateAsync(
                    plugin.EffectiveWorkingPluginId, plugin.Manifest.InternalName, false, false);

                notifications.AddNotification(Locs.Notifications_PluginDisabled(plugin.Manifest.Name), Locs.Notifications_PluginDisabledTitle, NotificationType.Success);
            }).ContinueWith(t =>
            {
                this.enableDisableStatus = OperationStatus.Complete;
                this.DisplayErrorContinuation(t, Locs.ErrorModal_UnloadFail(plugin.Name));
            });
        }
        else
        {
            async Task Enabler()
            {
                this.enableDisableStatus = OperationStatus.InProgress;
                this.loadingIndicatorKind = LoadingIndicatorKind.EnablingSingle;
                this.enableDisableWorkingPluginId = plugin.EffectiveWorkingPluginId;

                await applicableProfile.AddOrUpdateAsync(plugin.EffectiveWorkingPluginId, plugin.Manifest.InternalName, true, false);
                await plugin.LoadAsync(PluginLoadReason.Installer);

                notifications.AddNotification(Locs.Notifications_PluginEnabled(plugin.Manifest.Name), Locs.Notifications_PluginEnabledTitle, NotificationType.Success);
            }

            var continuation = (Task t) =>
            {
                this.enableDisableStatus = OperationStatus.Complete;
                this.DisplayErrorContinuation(t, Locs.ErrorModal_LoadFail(plugin.Name));
            };

            if (availableUpdate != default && !availableUpdate.InstalledPlugin.IsDev)
            {
                this.ShowUpdateModal(plugin).ContinueWith(async t =>
                {
                    var shouldUpdate = t.Result;

                    if (shouldUpdate)
                    {
                        // We need to update the profile right here, because PM will not enable the plugin otherwise
                        await applicableProfile.AddOrUpdateAsync(plugin.EffectiveWorkingPluginId, plugin.Manifest.InternalName, true, false);
                        await this.UpdateSinglePlugin(availableUpdate);
                    }
                    else
                    {
                        _ = Task.Run(Enabler).ContinueWith(continuation);
                    }
                });
            }
            else
            {
                _ = Task.Run(Enabler).ContinueWith(continuation);
            }
        }
    }

    // The profile chooser popup of an installed plugin row; its lambdas capture the plugin, so it lives outside
    // DrawPluginControlButton, which runs every frame for every open row.
    private void DrawPluginProfileChooser(LocalPlugin plugin, ProfileManager profileManager)
    {
        var didAny = false;

        foreach (var profile in profileManager.Profiles.Where(x => !x.IsDefaultProfile))
        {
            var inProfile = profile.WantsPlugin(plugin.EffectiveWorkingPluginId) != null;
            if (ImGui.Checkbox($"###profilePick{profile.Guid}{plugin.Manifest.InternalName}", ref inProfile))
            {
                if (inProfile)
                {
                    Task.Run(() => profile.AddOrUpdateAsync(plugin.EffectiveWorkingPluginId, plugin.Manifest.InternalName, true))
                        .ContinueWith(this.DisplayErrorContinuation, Locs.Profiles_CouldNotAdd);
                }
                else
                {
                    Task.Run(() => profile.RemoveAsync(plugin.EffectiveWorkingPluginId))
                        .ContinueWith(this.DisplayErrorContinuation, Locs.Profiles_CouldNotRemove);
                }
            }

            ImGui.SameLine();

            ImGui.Text(profile.Name);

            didAny = true;
        }

        if (!didAny)
            ImGui.TextColored(ImGuiColors.DalamudGrey, Locs.Profiles_None);

        ImGui.Separator();

        if (ImGuiComponents.IconButton(FontAwesomeIcon.Times))
        {
            // TODO: Work this out
            Task.Run(() => profileManager.DefaultProfile.AddOrUpdateAsync(plugin.EffectiveWorkingPluginId, plugin.Manifest.InternalName, plugin.IsLoaded, false))
                .GetAwaiter().GetResult();
            foreach (var profile in profileManager.Profiles.Where(x => !x.IsDefaultProfile && x.Plugins.Any(y => y.InternalName == plugin.Manifest.InternalName)))
            {
                Task.Run(() => profile.RemoveAsync(plugin.EffectiveWorkingPluginId, false))
                    .GetAwaiter().GetResult();
            }

            Task.Run(profileManager.ApplyAllWantStatesAsync)
                .ContinueWith(this.DisplayErrorContinuation, Locs.ErrorModal_ProfileApplyFail);
        }

        ImGui.SameLine();
        ImGui.Text(Locs.Profiles_RemoveFromAll);
    }

    private async Task<bool> UpdateSinglePlugin(AvailablePluginUpdate update)
    {
        var pluginManager = Service<PluginManager>.Get();

        this.installStatus = OperationStatus.InProgress;
        this.loadingIndicatorKind = LoadingIndicatorKind.UpdatingSingle;

        var operation = Task.Run(async () => await pluginManager.UpdateSinglePluginAsync(update, true, false));
        var progress = this.NewOperationNotification(
            Locs.Notifications_UpdatingTitle, Locs.Notifications_Updating(update.UpdateManifest.Name), null, update.UpdateManifest.InternalName);

        return await progress.FollowAsync(operation)
                         .ContinueWith(_ =>
                         {
                             var task = operation;

                             // There is no need to set as Complete for an individual plugin installation
                             this.installStatus = OperationStatus.Idle;
                             progress.TryFinish(() => DescribeSingleUpdateOutcome(task, update));

                             if (task.IsCompletedSuccessfully && IsUpdateFailure(task.Result))
                             {
                                 this.ShowErrorModal(
                                     Locs.ErrorModal_SingleUpdateFail(update.UpdateManifest.Name, PluginUpdateStatus.LocalizeUpdateStatusKind(task.Result.Status)));
                                 return false;
                             }

                             return this.DisplayErrorContinuation(task, Locs.ErrorModal_SingleUpdateFail(update.UpdateManifest.Name, "Exception"));
                         });
    }

    private void DrawUpdateSinglePluginButton(AvailablePluginUpdate update)
    {
        if (Service<PluginManager>.Get().IsPluginOperationInFlight(update.UpdateManifest.InternalName))
        {
            ImGuiComponents.DisabledButton(FontAwesomeIcon.Download);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("這個插件正在安裝或更新，等它完成後再按。");
            return;
        }

        if (ImGuiComponents.IconButton(FontAwesomeIcon.Download))
        {
            Task.Run(() => this.UpdateSinglePlugin(update));
        }

        if (ImGui.IsItemHovered())
        {
            var updateVersion = update.UseTesting
                                    ? update.UpdateManifest.TestingAssemblyVersion
                                    : update.UpdateManifest.AssemblyVersion;
            ImGui.SetTooltip(Locs.PluginButtonToolTip_UpdateSingle(updateVersion.ToString()));
        }
    }

    private void DrawOpenPluginSettingsButton(LocalPlugin plugin)
    {
        var hasMainUi = plugin.DalamudInterface?.LocalUiBuilder.HasMainUi ?? false;
        var hasConfig = plugin.DalamudInterface?.LocalUiBuilder.HasConfigUi ?? false;
        if (hasMainUi)
        {
            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowUpRightFromSquare, Locs.PluginButton_OpenUi))
            {
                try
                {
                    plugin.DalamudInterface.LocalUiBuilder.OpenMain();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Error during OpenMain(): {plugin.Name}");
                }
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(Locs.PluginButtonToolTip_OpenUi);
            }
        }

        if (hasConfig)
        {
            if (hasMainUi)
            {
                ImGui.SameLine();
                ImGuiHelpers.ScaledDummy(5, 0);
            }

            ImGui.SameLine();
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Cog, Locs.PluginButton_OpenSettings))
            {
                try
                {
                    plugin.DalamudInterface.LocalUiBuilder.OpenConfig();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Error during OpenConfig: {plugin.Name}");
                }
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(Locs.PluginButtonToolTip_OpenConfiguration);
            }
        }
    }

    private void DrawSendFeedbackButton(IPluginManifest manifest, bool isTesting, bool big)
    {
        var clicked = big ?
                          ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Comment, Locs.FeedbackModal_Title) :
                          ImGuiComponents.IconButton(FontAwesomeIcon.Comment);

        if (clicked)
        {
            this.feedbackPlugin = manifest;
            this.feedbackModalOnNextFrame = true;
            this.feedbackIsTesting = isTesting;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(Locs.FeedbackModal_Title);
        }
    }

    private void DrawDevPluginValidationIssues(LocalDevPlugin devPlugin)
    {
        if (!devPlugin.IsLoaded)
        {
            ImGui.TextColoredWrapped(ImGuiColors.DalamudGrey, "You have to load this plugin to see validation issues."u8);
        }
        else
        {
            var problems = PluginValidator.CheckForProblems(devPlugin);
            if (problems.Count == 0)
            {
                ImGui.PushFont(InterfaceManager.IconFont);
                ImGui.Text(FontAwesomeIcon.Check.ToIconString());
                ImGui.PopFont();
                ImGui.SameLine();
                ImGui.TextColoredWrapped(ImGuiColors.HealerGreen, "No validation issues found in this plugin!"u8);
            }
            else
            {
                var numValidProblems = problems.Count(
                    problem => devPlugin.DismissedValidationProblems.All(name => name != problem.GetType().Name));
                var shouldBother = numValidProblems > 0;
                var validationIssuesText = shouldBother ?
                    $"Found {problems.Count} validation issue{(problems.Count > 1 ? "s" : string.Empty)} in this plugin!" :
                    $"{problems.Count} dismissed validation issue{(problems.Count > 1 ? "s" : string.Empty)} in this plugin.";

                using var col = ImRaii.PushColor(ImGuiCol.Text, shouldBother ? ImGuiColors.DalamudOrange : ImGuiColors.DalamudGrey);
                using var tree = ImRaii.TreeNode($"{validationIssuesText}###validationIssueCollapsible");
                if (tree.Success)
                {
                    foreach (var problem in problems)
                    {
                        var thisProblemIsDismissed = devPlugin.DismissedValidationProblems.Contains(problem.GetType().Name);

                        if (!thisProblemIsDismissed)
                        {
                            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite))
                            {
                                if (ImGuiComponents.IconButton(
                                        $"##dismissValidationIssue{problem.GetType().Name}",
                                        FontAwesomeIcon.TimesCircle))
                                {
                                    devPlugin.DismissedValidationProblems.Add(problem.GetType().Name);
                                    Service<DalamudConfiguration>.Get().QueueSave();
                                }

                                if (ImGui.IsItemHovered())
                                {
                                    ImGui.SetTooltip("Dismiss this issue"u8);
                                }
                            }

                            ImGui.SameLine();
                        }

                        var iconColor = problem.Severity switch
                        {
                            PluginValidator.ValidationSeverity.Fatal => ImGuiColors.DalamudRed,
                            PluginValidator.ValidationSeverity.Warning => ImGuiColors.DalamudOrange,
                            PluginValidator.ValidationSeverity.Information => ImGuiColors.TankBlue,
                            _ => ImGuiColors.DalamudGrey,
                        };

                        using (ImRaii.PushColor(ImGuiCol.Text, iconColor))
                        using (ImRaii.PushFont(InterfaceManager.IconFont))
                        {
                            switch (problem.Severity)
                            {
                                case PluginValidator.ValidationSeverity.Fatal:
                                    ImGui.Text(FontAwesomeIcon.TimesCircle.ToIconString());
                                    break;
                                case PluginValidator.ValidationSeverity.Warning:
                                    ImGui.Text(FontAwesomeIcon.ExclamationTriangle.ToIconString());
                                    break;
                                case PluginValidator.ValidationSeverity.Information:
                                    ImGui.Text(FontAwesomeIcon.InfoCircle.ToIconString());
                                    break;
                                default:
                                    throw new ArgumentOutOfRangeException();
                            }
                        }

                        ImGui.SameLine();

                        using (ImRaii.PushColor(ImGuiCol.Text, thisProblemIsDismissed ? ImGuiColors.DalamudGrey : ImGuiColors.DalamudWhite))
                        {
                            ImGui.TextWrapped(problem.GetLocalizedDescription());
                        }
                    }
                }
            }
        }
    }

    private void DrawDevPluginButtons(LocalPlugin localPlugin)
    {
        ImGui.SameLine();

        var configuration = Service<DalamudConfiguration>.Get();

        if (localPlugin is LocalDevPlugin plugin)
        {
            var isInDefaultProfile =
                Service<ProfileManager>.Get().IsInDefaultProfile(localPlugin.EffectiveWorkingPluginId);

            // https://colorswall.com/palette/2868/
            var greenColor = new Vector4(0x5C, 0xB8, 0x5C, 0xFF) / 0xFF;
            var redColor = new Vector4(0xD9, 0x53, 0x4F, 0xFF) / 0xFF;

            // Load on boot
            using (ImRaii.Disabled(!isInDefaultProfile))
            {
                ImGui.PushStyleColor(ImGuiCol.Button, plugin.StartOnBoot ? greenColor : redColor);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, plugin.StartOnBoot ? greenColor : redColor);

                ImGui.SameLine();
                if (ImGuiComponents.IconButton(FontAwesomeIcon.PowerOff))
                {
                    plugin.StartOnBoot ^= true;
                    configuration.QueueSave();
                }

                ImGui.PopStyleColor(2);

                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(isInDefaultProfile ? Locs.PluginButtonToolTip_StartOnBoot : Locs.PluginButtonToolTip_NeedsToBeInDefault);
                }
            }

            // Automatic reload
            ImGui.PushStyleColor(ImGuiCol.Button, plugin.AutomaticReload ? greenColor : redColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, plugin.AutomaticReload ? greenColor : redColor);

            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.SyncAlt))
            {
                plugin.AutomaticReload ^= true;
                configuration.QueueSave();
            }

            ImGui.PopStyleColor(2);

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(Locs.PluginButtonToolTip_AutomaticReloading);
            }

            // Error Notifications
            ImGui.PushStyleColor(ImGuiCol.Button, plugin.NotifyForErrors ? greenColor : redColor);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, plugin.NotifyForErrors ? greenColor : redColor);

            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Bolt))
            {
                plugin.NotifyForErrors ^= true;
                configuration.QueueSave();
            }

            ImGui.PopStyleColor(2);

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(Locs.PluginButtonToolTip_NotifyForErrors);
            }
        }
    }

    private void DrawDeletePluginButton(LocalPlugin plugin)
    {
        /*var unloaded = plugin.State == PluginState.Unloaded || plugin.State == PluginState.LoadError;

        // When policy check fails, the plugin is never loaded
        var showButton = unloaded && (plugin.IsDev || plugin.IsOutdated || plugin.IsBanned || plugin.IsOrphaned || !plugin.CheckPolicy());

        if (!showButton)
            return;*/

        var pluginManager = Service<PluginManager>.Get();
        
        ImGui.SameLine();
        if (plugin.State == PluginState.Loaded)
        {
            ImGui.PushFont(InterfaceManager.IconFont);
            ImGuiComponents.DisabledButton(FontAwesomeIcon.TrashAlt.ToIconString());
            ImGui.PopFont();

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(plugin.State == PluginState.Loaded
                                     ? Locs.PluginButtonToolTip_DeletePluginLoaded
                                     : Locs.PluginButtonToolTip_DeletePluginRestricted);
            }
        }
        else
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.TrashAlt))
            {
                try
                {
                    if (plugin.IsDev)
                    {
                        plugin.DllFile.Delete();
                    }
                    else
                    {
                        plugin.ScheduleDeletion(!plugin.Manifest.ScheduledForDeletion);
                    }
                    
                    pluginManager.RemovePlugin(plugin);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Plugin installer threw an error during removal of {plugin.Name}");

                    this.ShowErrorModal(Locs.ErrorModal_DeleteFail(plugin.Name));
                }
            }

            if (ImGui.IsItemHovered())
            {
                string tooltipMessage;
                if (plugin.Manifest.ScheduledForDeletion)
                {
                    tooltipMessage = Locs.PluginButtonToolTip_DeletePluginScheduledCancel;
                }
                else if (plugin.State is PluginState.Unloaded or PluginState.DependencyResolutionFailed)
                {
                    tooltipMessage = Locs.PluginButtonToolTip_DeletePlugin;
                }
                else
                {
                    tooltipMessage = Locs.PluginButtonToolTip_DeletePluginScheduled;
                }

                ImGui.SetTooltip(tooltipMessage);
            }
        }
    }

    private bool DrawVisitRepoUrlButton(string? repoUrl, bool big)
    {
        if (!string.IsNullOrEmpty(repoUrl) && repoUrl.StartsWith("https://"))
        {
            ImGui.SameLine();

            var clicked = big ?
                              ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Globe, "Open website") :
                              ImGuiComponents.IconButton(FontAwesomeIcon.Globe);
            if (clicked)
            {
                try
                {
                    _ = Process.Start(new ProcessStartInfo()
                    {
                        FileName = repoUrl,
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"Could not open repoUrl: {repoUrl}");
                }
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Locs.PluginButtonToolTip_VisitPluginUrl);

            return true;
        }

        return false;
    }

    private bool DrawPluginImages(LocalPlugin? plugin, IPluginManifest manifest, bool isThirdParty, int index)
    {
        var hasImages = this.imageCache.TryGetImages(plugin, manifest, isThirdParty, out var imageTextures);
        if (!hasImages || Array.TrueForAll(imageTextures, static x => x == null))
            return false;

        const float thumbFactor = 2.7f;

        var scrollBarSize = 15;
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, scrollBarSize);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, Vector4.Zero);

        var width = ImGui.GetWindowWidth();

        if (ImGui.BeginChild($"plugin{index}ImageScrolling", new Vector2(width - (70 * ImGuiHelpers.GlobalScale), (PluginImageCache.PluginImageHeight / thumbFactor) + scrollBarSize), false, ImGuiWindowFlags.HorizontalScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoBackground))
        {
            for (var i = 0; i < imageTextures.Length; i++)
            {
                var image = imageTextures[i];
                if (image == null)
                    continue;

                ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 0);
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Vector2.Zero);

                if (ImGui.BeginPopup($"plugin{index}image{i}"))
                {
                    if (ImGui.ImageButton(image.Handle, new Vector2(image.Width, image.Height)))
                        ImGui.CloseCurrentPopup();

                    ImGui.EndPopup();
                }

                ImGui.PopStyleVar(3);

                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Vector2.Zero);

                float xAct = image.Width;
                float yAct = image.Height;
                float xMax = PluginImageCache.PluginImageWidth;
                float yMax = PluginImageCache.PluginImageHeight;

                // scale image if undersized
                if (xAct < xMax && yAct < yMax)
                {
                    var scale = Math.Min(xMax / xAct, yMax / yAct);
                    xAct *= scale;
                    yAct *= scale;
                }

                var size = ImGuiHelpers.ScaledVector2(xAct / thumbFactor, yAct / thumbFactor);
                if (ImGui.ImageButton(image.Handle, size))
                    ImGui.OpenPopup($"plugin{index}image{i}");

                ImGui.PopStyleVar();

                if (i < imageTextures.Length - 1)
                {
                    ImGui.SameLine();
                    ImGuiHelpers.ScaledDummy(5);
                    ImGui.SameLine();
                }
            }
        }

        ImGui.EndChild();

        ImGui.PopStyleVar();
        ImGui.PopStyleColor();

        return true;
    }

    // What Locs.TabBody_NoMoreResultsFor(searchText) gives; formatted again only when the text or the template changes.
    private string GetNoMoreResultsText()
    {
        var template = Locs.TabBody_NoMoreResultsForTemplate;
        if (this.noMoreResultsText == null || !ReferenceEquals(template, this.noMoreResultsTemplate) ||
            !string.Equals(this.searchText, this.noMoreResultsQuery, StringComparison.Ordinal))
        {
            this.noMoreResultsText = template.Format(this.searchText);
            this.noMoreResultsTemplate = template;
            this.noMoreResultsQuery = this.searchText;
        }

        return this.noMoreResultsText;
    }

    private bool IsManifestFiltered(IPluginManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(this.searchText))
            return false;

        return GetManifestSearchScore(manifest) < 100;
    }

    private static string[] SplitSearchTerms(string searchText)
    {
        var searchQuery = searchText.Trim().ToLowerInvariant();
        var searchTerms = searchQuery.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        return searchTerms;
    }

    private int GetManifestSearchScore(IPluginManifest manifest)
    {
        var text = this.searchText;
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        // Called for every manifest on every frame while a search is typed; split only when the text changes.
        var searchTerms = this.searchTermSet;
        if (searchTerms == null || !string.Equals(searchTerms.Source, text, StringComparison.Ordinal))
            this.searchTermSet = searchTerms = new SearchTermSet(text, SplitSearchTerms(text));

        if (searchTerms.Terms.Length == 0) return 0;

        var totalScore = 0;

        // 基于各种元数据字段计算匹配分数，权重递减
        totalScore += CalculateMatchScore(searchTerms, manifest.Name,         weight: 200);
        totalScore += CalculateMatchScore(searchTerms, manifest.InternalName, weight: 180);
        totalScore += CalculateMatchScore(searchTerms, manifest.Author,       weight: 150);
        totalScore += CalculateMatchScore(searchTerms, manifest.Punchline,    weight: 120);
        totalScore += CalculateMatchScore(searchTerms, manifest.Description,  weight: 100);

        if (manifest.Tags != null)
        {
            foreach (var tag in manifest.Tags)
                totalScore += CalculateMatchScore(searchTerms, tag, weight: 100);
        }

        // 完全没匹配到的结果应该返回一个负分，确保它们排在最后
        if (totalScore == 0) return -100;
        return totalScore;
    }

    private int CalculateMatchScore(SearchTermSet searchTerms, string? target, int weight, bool requireFullMatch = false)
    {
        if (string.IsNullOrWhiteSpace(target))
            return 0;

        // Same characters as target.Trim().ToLowerInvariant(), lowered into a stack or pooled buffer instead of a new string.
        var trimmed = target.AsSpan().Trim();
        char[]? rented = null;
        var buffer = trimmed.Length <= 256 ? stackalloc char[256] : (rented = ArrayPool<char>.Shared.Rent(trimmed.Length));
        trimmed.ToLowerInvariant(buffer);
        ReadOnlySpan<char> targetLower = buffer[..trimmed.Length];
        var score = 0;

        for (var i = 0; i < searchTerms.Terms.Length; i++)
        {
            var term = searchTerms.Terms[i];
            if (term.Length < 2) continue; // 忽略过短的搜索词

            if (requireFullMatch)
            {
                if (targetLower.SequenceEqual(term.AsSpan()))
                    score += weight;
            }
            else
            {
                // 完全匹配给予最高分
                if (targetLower.SequenceEqual(term.AsSpan()))
                    score += weight * 2;
                // 作为单词起始给予高分（适用于英文和拼音搜索）
                else if (targetLower.StartsWith(term, StringComparison.OrdinalIgnoreCase) ||
                        targetLower.Contains(searchTerms.SpacePrefixed[i], StringComparison.OrdinalIgnoreCase))
                    score += (int)(weight * 1.5);
                // 包含搜索词给予基础分
                else if (targetLower.Contains(term, StringComparison.OrdinalIgnoreCase))
                    score += weight;
                
                // 对中文搜索特别优化：中文通常没有单词边界，所以部分匹配也很重要
                if (searchTerms.HasHanScript[i] && targetLower.IndexOf(term.AsSpan()) >= 0)
                    score += (int)(weight * 1.3);
            }
        }

        // 对于长搜索词给予额外加分（4个字符以上）
        foreach (var term in searchTerms.Terms)
        {
            if (term.Length >= 4 && targetLower.IndexOf(term.AsSpan()) >= 0)
                score += 50;
        }

        if (rented != null)
            ArrayPool<char>.Shared.Return(rented);

        return score;
    }

    private static bool ContainsHanScript(string text)
    {
        // 检查字符串中是否包含汉字
        foreach (char c in text)
        {
            if ((c >= 0x4E00 && c <= 0x9FFF) || // CJK统一汉字
                (c >= 0x3400 && c <= 0x4DBF))   // CJK扩展A
                return true;
        }
        return false;
    }

    private (bool IsInstalled, LocalPlugin Plugin) IsManifestInstalled(IPluginManifest? manifest)
    {
        if (manifest == null) return (false, default);

        var plugin = this.pluginListInstalled.FirstOrDefault(plugin => plugin.Manifest.InternalName == manifest.InternalName);
        var isInstalled = plugin != default;

        return (isInstalled, plugin);
    }

    private void OnAvailablePluginsChanged()
    {
        var pluginManager = Service<PluginManager>.Get();
        var configuration = Service<DalamudConfiguration>.Get();

        lock (this.listLock)
        {
            // By removing installed plugins only when the available plugin list changes (basically when the window is
            // opened), plugins that have been newly installed remain in the available plugin list as installed.
            this.pluginListAvailable = pluginManager.AvailablePlugins.ToList();
            this.pluginListUpdatable = pluginManager.UpdatablePlugins.ToList();
            this.ResortPlugins();
        }

        // The changelog list is derived from the lists we just replaced, so it is now stale.
        // Dropping the task marks it for rebuild on the next frame that draws the page.
        this.dalamudChangelogRefreshTask = null;

        this.hasHiddenPlugins = this.pluginListAvailable.Any(x => configuration.HiddenPluginInternalName.Contains(x.InternalName));

        this.UpdateCategoriesOnPluginsChange();
    }

    private void OnInstalledPluginsChanged()
    {
        var pluginManager = Service<PluginManager>.Get();
        using var pmLock = pluginManager.GetSyncScope();

        lock (this.listLock)
        {
            this.pluginListInstalled = pluginManager.InstalledPlugins.ToList();
            this.pluginListUpdatable = pluginManager.UpdatablePlugins.ToList();
            this.hasDevPlugins = this.pluginListInstalled.Any(plugin => plugin.IsDev);
            this.ResortPlugins();
        }

        // Same as above: an install/update/removal invalidates the changelog list.
        this.dalamudChangelogRefreshTask = null;

        this.UpdateCategoriesOnPluginsChange();
    }

    private void ResortPlugins()
    {
        switch (this.sortKind)
        {
            case PluginSortKind.Alphabetical:
                this.pluginListAvailable.Sort((p1, p2) => p1.Name.CompareTo(p2.Name));
                this.pluginListInstalled.Sort((p1, p2) => p1.Manifest.Name.CompareTo(p2.Manifest.Name));
                break;
            case PluginSortKind.DownloadCount:
                this.pluginListAvailable.Sort((p1, p2) => p2.DownloadCount.CompareTo(p1.DownloadCount));
                this.pluginListInstalled.Sort((p1, p2) => p2.Manifest.DownloadCount.CompareTo(p1.Manifest.DownloadCount));
                break;
            case PluginSortKind.LastUpdate:
                this.pluginListAvailable.Sort((p1, p2) => p2.LastUpdate.CompareTo(p1.LastUpdate));
                this.pluginListInstalled.Sort((p1, p2) =>
                {
                    // We need to get remote manifests here, as the local manifests will have the time when the current version is installed,
                    // not the actual time of the last update, as the plugin may be pending an update
                    IPluginManifest? p2Considered = this.pluginListAvailable.FirstOrDefault(x => x.InternalName == p2.InternalName);
                    p2Considered ??= p2.Manifest;

                    IPluginManifest? p1Considered = this.pluginListAvailable.FirstOrDefault(x => x.InternalName == p1.InternalName);
                    p1Considered ??= p1.Manifest;

                    return p2Considered.LastUpdate.CompareTo(p1Considered.LastUpdate);
                });
                break;
            case PluginSortKind.NewOrNot:
                this.pluginListAvailable.Sort((p1, p2) => this.WasPluginSeen(p1.InternalName)
                                                              .CompareTo(this.WasPluginSeen(p2.InternalName)));
                this.pluginListInstalled.Sort((p1, p2) => this.WasPluginSeen(p1.Manifest.InternalName)
                                                              .CompareTo(this.WasPluginSeen(p2.Manifest.InternalName)));
                break;
            case PluginSortKind.NotInstalled:
                this.pluginListAvailable.Sort((p1, p2) => this.pluginListInstalled.Any(x => x.Manifest.InternalName == p1.InternalName)
                                                              .CompareTo(this.pluginListInstalled.Any(x => x.Manifest.InternalName == p2.InternalName)));
                this.pluginListInstalled.Sort((p1, p2) => p1.Manifest.Name.CompareTo(p2.Manifest.Name)); // Makes no sense for installed plugins
                break;
            case PluginSortKind.EnabledDisabled:
                this.pluginListAvailable.Sort((p1, p2) =>
                {
                    bool IsEnabled(PluginManifest manifest)
                    {
                        return this.pluginListInstalled.Any(x => x.Manifest.InternalName == manifest.InternalName);
                    }

                    return IsEnabled(p2).CompareTo(IsEnabled(p1));
                });
                this.pluginListInstalled.Sort((p1, p2) => (p2.State == PluginState.Loaded).CompareTo(p1.State == PluginState.Loaded));
                break;
            case PluginSortKind.ProfileOrNot:
                this.pluginListAvailable.Sort((p1, p2) => p1.Name.CompareTo(p2.Name));

                var profman = Service<ProfileManager>.Get();
                this.pluginListInstalled.Sort((p1, p2) => profman.IsInDefaultProfile(p1.EffectiveWorkingPluginId).CompareTo(profman.IsInDefaultProfile(p2.EffectiveWorkingPluginId)));
                break;
            case PluginSortKind.SearchScore:
                this.pluginListAvailable = this.pluginListAvailable.OrderByDescending(this.GetManifestSearchScore).ThenBy(m => m.Name).ToList();
                this.pluginListInstalled = this.pluginListInstalled.OrderByDescending(p => this.GetManifestSearchScore(p.Manifest)).ThenBy(m => m.Name).ToList();
                break;
            default:
                throw new InvalidEnumArgumentException("Unknown plugin sort type.");
        }
    }

    private bool WasPluginSeen(string internalName) =>
        Service<DalamudConfiguration>.Get().SeenPluginInternalName.Contains(internalName);

    private Task ShowErrorModal(string message)
    {
        this.errorModalMessage = message;
        this.errorModalDrawing = true;
        this.errorModalOnNextFrame = true;
        this.errorModalTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return this.errorModalTaskCompletionSource.Task;
    }

    private Task<bool> ShowUpdateModal(LocalPlugin plugin)
    {
        this.updateModalOnNextFrame = true;
        this.updateModalPlugin = plugin;
        this.updateModalTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return this.updateModalTaskCompletionSource.Task;
    }

    private void UpdateCategoriesOnSearchChange(string? previousSearchText)
    {
        if (string.IsNullOrEmpty(this.searchText))
        {
            this.categoryManager.SetCategoryHighlightsForPlugins(Array.Empty<RemotePluginManifest>());

            // Reset here for good measure, as we're returning from a search
            this.openPluginCollapsibles.Clear();
        }
        else
        {
            var pluginsMatchingSearch = this.pluginListAvailable.Where(rm => !this.IsManifestFiltered(rm)).ToArray();

            // Check if the search results are different, and clear the open collapsibles if they are
            if (previousSearchText != null)
            {
                var previousSearchResults = this.pluginListAvailable.Where(rm => !this.IsManifestFiltered(rm)).ToArray();
                if (!previousSearchResults.SequenceEqual(pluginsMatchingSearch))
                    this.openPluginCollapsibles.Clear();
            }

            this.categoryManager.SetCategoryHighlightsForPlugins(pluginsMatchingSearch);
        }
    }

    private void UpdateCategoriesOnPluginsChange()
    {
        this.categoryManager.BuildCategories(this.pluginListAvailable);
        this.UpdateCategoriesOnSearchChange(null);
    }

    private void DrawFontawesomeIconOutlined(FontAwesomeIcon icon, Vector4 outline, Vector4 iconColor)
    {
        var positionOffset = ImGuiHelpers.ScaledVector2(0.0f, 1.0f);
        var cursorStart = ImGui.GetCursorPos() + positionOffset;
        ImGui.PushFont(InterfaceManager.IconFont);

        ImGui.PushStyleColor(ImGuiCol.Text, outline);
        for (var x = -1; x <= 1; x++)
        {
            for (var y = -1; y <= 1; y++)
            {
                if (x is 0 && y is 0) continue;

                ImGui.SetCursorPos(cursorStart + new Vector2(x, y));
                ImGui.Text(icon.ToIconString());
            }
        }

        ImGui.PopStyleColor();

        ImGui.PushStyleColor(ImGuiCol.Text, iconColor);
        ImGui.SetCursorPos(cursorStart);
        ImGui.Text(icon.ToIconString());
        ImGui.PopStyleColor();

        ImGui.PopFont();

        ImGui.SetCursorPos(ImGui.GetCursorPos() - positionOffset);
    }

    // Animates a tooltip when hovering over the ImGui Item before this call.
    private void VerifiedCheckmarkFadeTooltip(string source, string tooltip)
    {
        const float fadeInStartDelay = 250.0f;

        var isHoveringSameItem = this.verifiedCheckmarkHoveredPlugin == source;

        // If we just started a hover, start the timer
        if (ImGui.IsItemHovered() && !this.tooltipFadeInStopwatch.IsRunning)
        {
            this.verifiedCheckmarkHoveredPlugin = source;
            this.tooltipFadeInStopwatch.Restart();
        }

        // If we were last hovering this plugins item and are no longer hovered over that item, reset the timer
        if (!ImGui.IsItemHovered() && isHoveringSameItem)
        {
            this.verifiedCheckmarkHoveredPlugin = string.Empty;
            this.tooltipFadeInStopwatch.Stop();
            this.tooltipFadeEasing.Reset();
        }

        // If we have been hovering this item for > fadeInStartDelay milliseconds, fade in tooltip over fadeInTime milliseconds
        if (ImGui.IsItemHovered() && isHoveringSameItem && this.tooltipFadeInStopwatch.ElapsedMilliseconds >= fadeInStartDelay)
        {
            if (!this.tooltipFadeEasing.IsRunning)
                this.tooltipFadeEasing.Start();

            this.tooltipFadeEasing.Update();
            var fadePercent = this.tooltipFadeEasing.EasedPoint.X;
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.Text] with { W = fadePercent });
            ImGui.PushStyleColor(ImGuiCol.FrameBg, ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg] with { W = fadePercent });
            ImGui.SetTooltip(tooltip);
            ImGui.PopStyleColor(2);
        }
    }

    [SuppressMessage("StyleCop.CSharp.OrderingRules", "SA1201:Elements should appear in the correct order", Justification = "Disregard here")]
    [SuppressMessage("StyleCop.CSharp.DocumentationRules", "SA1600:Elements should be documented", Justification = "Locs")]
    internal static class Locs
    {
        #region Window Title
        public static string WindowTitle => Loc.Localize("InstallerHeader", "Plugin Installer");
        public static string WindowTitleMod_Testing => Loc.Localize("InstallerHeaderTesting", " (TESTING)");
        #endregion

        #region Header
        public static string Header_Hint => Loc.Localize("InstallerHint", "This window allows you to install and remove Dalamud plugins.\nThey are made by the community.");
        public static string Header_SearchPlaceholder => Loc.Localize("InstallerSearch", "Search");
        #endregion

        #region SortBy
        public static string SortBy_SearchScore => Loc.Localize("InstallerSearchScore", "Search score");

        public static string SortBy_Alphabetical => Loc.Localize("InstallerAlphabetical", "Alphabetical");

        public static string SortBy_DownloadCounts => Loc.Localize("InstallerDownloadCount", "Download Count");

        public static string SortBy_LastUpdate => Loc.Localize("InstallerLastUpdate", "Last Update");

        public static string SortBy_NewOrNot => Loc.Localize("InstallerNewOrNot", "New or not");

        public static string SortBy_NotInstalled => Loc.Localize("InstallerNotInstalled", "Not Installed");

        public static string SortBy_EnabledDisabled => Loc.Localize("InstallerEnabledDisabled", "Enabled/Disabled");

        public static string SortBy_ProfileOrNot => Loc.Localize("InstallerProfileOrNot", "In a collection");

        public static string SortBy_Label => Loc.Localize("InstallerSortBy", "Sort By");
        #endregion

        #region Tab body
        public static string TabBody_LoadingPlugins => Loc.Localize("InstallerLoading", "Loading plugins...");

        public static string TabBody_DownloadFailed => Loc.Localize("InstallerDownloadFailed", "Download failed.");

        public static string TabBody_SafeMode => Loc.Localize("InstallerSafeMode", "Dalamud is running in Plugin Safe Mode, restart to activate plugins.");

        public static string TabBody_NoPluginsTesting => Loc.Localize("InstallerNoPluginsTesting", "You aren't testing any plugins at the moment!\nYou can opt in to testing versions in the plugin context menu.");

        public static string TabBody_NoPluginsInstalled =>
            string.Format(Loc.Localize("InstallerNoPluginsInstalled", "You don't have any plugins installed yet!\nYou can install them from the \"{0}\" tab."), PluginCategoryManager.Locs.Category_All);

        public static string TabBody_NoPluginsAvailable => Loc.Localize("InstallerNoPluginsAvailable", "No plugins are available at the moment.");

        public static string TabBody_NoPluginsUpdateable => Loc.Localize("InstallerNoPluginsUpdate", "No plugins have updates available at the moment.");

        public static string TabBody_NoPluginsDev => Loc.Localize("InstallerNoPluginsDev", "You don't have any dev plugins. Add them from the settings.");
        #endregion

        #region Search text
        public static string TabBody_SearchNoMatching => Loc.Localize("InstallerNoMatching", "No plugins were found matching your search.");

        public static string TabBody_SearchNoCompatible => Loc.Localize("InstallerNoCompatible", "No compatible plugins were found :( Please restart your game and try again.");

        public static string TabBody_SearchNoInstalled => Loc.Localize("InstallerNoInstalled", "No plugins are currently installed. You can install them from the \"All Plugins\" tab.");

        public static string TabBody_NoMoreResultsForTemplate => Loc.Localize("InstallerNoMoreResultsForQuery", "No more search results for \"{0}\".");

        public static string TabBody_NoMoreResultsFor(string query) => TabBody_NoMoreResultsForTemplate.Format(query);

        public static string TabBody_ChangelogNone => Loc.Localize("InstallerNoChangelog", "None of your installed plugins have a changelog.");

        public static string TabBody_ChangelogError => Loc.Localize("InstallerChangelogError", "Could not download changelogs.");
        #endregion

        #region Plugin title text
        public static string PluginTitleMod_Installed => Loc.Localize("InstallerInstalled", " (installed)");

        public static string PluginTitleMod_Disabled => Loc.Localize("InstallerDisabled", " (disabled)");

        public static string PluginTitleMod_NoService => Loc.Localize("InstallerNoService", " (decommissioned)");

        public static string PluginTitleMod_Unloaded => Loc.Localize("InstallerUnloaded", " (unloaded)");

        public static string PluginTitleMod_HasUpdate => Loc.Localize("InstallerHasUpdate", " (has update)");

        public static string PluginTitleMod_Updated => Loc.Localize("InstallerUpdated", " (updated)");

        public static string PluginTitleMod_TestingVersion => Loc.Localize("InstallerTestingVersion", " (testing version)");

        public static string PluginTitleMod_TestingExclusive => Loc.Localize("InstallerTestingExclusive", " (testing exclusive)");

        public static string PluginTitleMod_TestingAvailable => Loc.Localize("InstallerTestingAvailable", " (has testing version)");

        public static string PluginTitleMod_Incompatible => Loc.Localize("InstallerTitleModIncompatible", " (incompatible)");

        public static string PluginTitleMod_DevPlugin => Loc.Localize("InstallerDevPlugin", " (dev plugin)");

        public static string PluginTitleMod_UpdateFailed => Loc.Localize("InstallerUpdateFailed", " (update failed)");

        public static string PluginTitleMod_LoadError => Loc.Localize("InstallerLoadError", " (load error)");

        public static string PluginTitleMod_UnloadError => Loc.Localize("InstallerUnloadError", " (unload error)");

        public static string PluginTitleMod_OutdatedError => Loc.Localize("InstallerOutdatedError", " (outdated)");

        public static string PluginTitleMod_BannedError => Loc.Localize("InstallerBannedError", " (automatically disabled)");

        public static string PluginTitleMod_OrphanedError => Loc.Localize("InstallerOrphanedError", " (unknown repository)");

        public static string PluginTitleMod_ScheduledForDeletion => Loc.Localize("InstallerScheduledForDeletion", " (scheduled for deletion)");

        public static string PluginTitleMod_New => Loc.Localize("InstallerNewPlugin ", " New!");
        #endregion

        #region Plugin context menu
        public static string PluginContext_TestingOptIn => Loc.Localize("InstallerTestingOptIn", "Receive plugin testing versions");

        public static string PluginContext_InstallTestingVersion => Loc.Localize("InstallerInstallTestingVersion", "Install testing version");

        public static string PluginContext_MarkAllSeen => Loc.Localize("InstallerMarkAllSeen", "Mark all as seen");

        public static string PluginContext_HidePlugin => Loc.Localize("InstallerHidePlugin", "Hide from installer");

        public static string PluginContext_UnhidePlugin => Loc.Localize("InstallerUnhidePlugin", "Unhide from installer");

        public static string PluginContext_DeletePluginConfig => Loc.Localize("InstallerDeletePluginConfig", "Reset plugin data");

        public static string PluginContext_DeletePluginConfigReload => Loc.Localize("InstallerDeletePluginConfigReload", "Reset plugin data and reload");
        #endregion

        #region Plugin body
        public static string PluginBody_AuthorWithoutDownloadCount(string author) => Loc.Localize("InstallerAuthorWithoutDownloadCount", " by {0}").Format(author);

        public static string PluginBody_AuthorWithDownloadCount(string author, long count) => Loc.Localize("InstallerAuthorWithDownloadCount", " by {0} ({1} downloads)").Format(author, count.ToString("N0"));

        public static string PluginBody_AuthorWithDownloadCountUnavailable(string author) => Loc.Localize("InstallerAuthorWithDownloadCountUnavailable", " by {0}").Format(author);

        public static string PluginBody_CurrentChangeLog(Version version) => Loc.Localize("InstallerCurrentChangeLog", "Changelog (v{0})").Format(version);

        public static string PluginBody_UpdateChangeLog(Version version) => Loc.Localize("InstallerUpdateChangeLog", "Available update changelog (v{0})").Format(version);

        public static string PluginBody_DevPluginPath(string path) => Loc.Localize("InstallerDevPluginPath", "From {0}").Format(path);

        public static string PluginBody_Plugin3rdPartyRepo(string url) => Loc.Localize("InstallerPlugin3rdPartyRepo", "From custom plugin repository {0}").Format(url);

        public static string PluginBody_Outdated => Loc.Localize("InstallerOutdatedPluginBody ", "This plugin is outdated and incompatible.");

        public static string PluginBody_Incompatible => Loc.Localize("InstallerIncompatiblePluginBody ", "This plugin is incompatible with your version of Dalamud. Please attempt to restart your game.");

        public static string PluginBody_Outdated_WaitForUpdate => Loc.Localize("InstallerOutdatedWaitForUpdate", "Please wait for it to be updated by its author.");

        public static string PluginBody_Outdated_CanNowUpdate => Loc.Localize("InstallerOutdatedCanNowUpdate", "An update is available for installation.");

        public static string PluginBody_Orphaned => Loc.Localize("InstallerOrphanedPluginBody ", "This plugin's source repository is no longer available. You may need to reinstall it from its repository, or re-add the repository.");

        public static string PluginBody_NoServiceOfficial => Loc.Localize("InstallerNoServiceOfficialPluginBody", "This plugin is no longer being maintained. It will still work, but there will be no further updates and you can't reinstall it.");

        public static string PluginBody_NoServiceThird => Loc.Localize("InstallerNoServiceThirdPluginBody", "This plugin is no longer being serviced by its source repo. You may have to look for an updated version in another repo.");

        public static string PluginBody_NoServiceThirdCrossUpdate => Loc.Localize("InstallerNoServiceThirdCrossUpdatePluginBody", "This plugin is no longer being serviced by its source repo. An update is available and will update it to a version from the official repository.");

        public static string PluginBody_LoadFailed => Loc.Localize("InstallerLoadFailedPluginBody ", "This plugin failed to load. Please contact the author for more information.");

        public static string PluginBody_Banned => Loc.Localize("InstallerBannedPluginBody ", "This plugin was automatically disabled due to incompatibilities and is not available.");

        public static string PluginBody_Policy => Loc.Localize("InstallerPolicyPluginBody ", "Plugin loads for this type of plugin were manually disabled.");

        public static string PluginBody_BannedReason(string message) =>
            Loc.Localize("InstallerBannedPluginBodyReason ", "This plugin was automatically disabled: {0}").Format(message);
        #endregion

        #region Plugin buttons
        public static string PluginButton_InstallVersion(string version) => Loc.Localize("InstallerInstall", "Install v{0}").Format(version);

        public static string PluginButton_Working => Loc.Localize("InstallerWorking", "Working");

        public static string PluginButton_Disable => Loc.Localize("InstallerDisable", "Disable");

        public static string PluginButton_Load => Loc.Localize("InstallerLoad", "Load");

        public static string PluginButton_Unload => Loc.Localize("InstallerUnload", "Unload");

        public static string PluginButton_SafeMode => Loc.Localize("InstallerSafeModeButton", "Can't change in safe mode");

        public static string PluginButton_OpenUi => Loc.Localize("InstallerOpenPluginUi", "Open");

        public static string PluginButton_OpenSettings => Loc.Localize("InstallerOpenPluginSettings", "Settings");
        #endregion

        #region Plugin button tooltips
        public static string PluginButtonToolTip_OpenUi => Loc.Localize("InstallerTooltipOpenUi", "Open this plugin's interface");

        public static string PluginButtonToolTip_OpenConfiguration => Loc.Localize("InstallerTooltipOpenConfig", "Open this plugin's settings");

        public static string PluginButtonToolTip_PickProfiles => Loc.Localize("InstallerPickProfiles", "Pick collections for this plugin");

        public static string PluginButtonToolTip_ProfilesNotSupported => Loc.Localize("InstallerProfilesNotSupported", "This plugin does not support collections");

        public static string PluginButtonToolTip_StartOnBoot => Loc.Localize("InstallerStartOnBoot", "Start on boot");

        public static string PluginButtonToolTip_AutomaticReloading => Loc.Localize("InstallerAutomaticReloading", "Automatic reloading");

        public static string PluginButtonToolTip_NotifyForErrors => Loc.Localize("InstallerNotifyForErrors", "Show Dalamud notifications when this plugin is creating errors");

        public static string PluginButtonToolTip_DeletePlugin => Loc.Localize("InstallerDeletePlugin ", "Delete plugin");

        public static string PluginButtonToolTip_DeletePluginRestricted => Loc.Localize("InstallerDeletePluginRestricted", "Cannot delete right now - please restart the game.");

        public static string PluginButtonToolTip_DeletePluginScheduled => Loc.Localize("InstallerDeletePluginScheduled", "Delete plugin on next restart");

        public static string PluginButtonToolTip_DeletePluginScheduledCancel => Loc.Localize("InstallerDeletePluginScheduledCancel", "Cancel scheduled deletion");

        public static string PluginButtonToolTip_SameNameOtherSource(string source) => Loc.Localize("InstallerSameNameOtherSource", "已從其他插件倉庫安裝同名插件，兩者不相容；請先停用並刪除那一份。\n來源：{0}").Format(source);

        public static string PluginButtonToolTip_DeletePluginLoaded => Loc.Localize("InstallerDeletePluginLoaded", "Disable this plugin before deleting it.");

        public static string PluginButtonToolTip_VisitPluginUrl => Loc.Localize("InstallerVisitPluginUrl", "Visit plugin URL");

        public static string PluginButtonToolTip_UpdateSingle(string version) => Loc.Localize("InstallerUpdateSingle", "Update to {0}").Format(version);

        public static string PluginButtonToolTip_LoadUnloadFailed => Loc.Localize("InstallerLoadUnloadFailedTooltip", "Plugin load/unload failed, please restart your game and try again.");

        public static string PluginButtonToolTip_NeedsToBeInDefault => Loc.Localize("InstallerUnloadNeedsToBeInDefault", "This plugin is in one or more collections. If you want to enable or disable it, please do so by enabling or disabling the collections it is in.\nIf you want to manage it manually, remove it from all collections.");

        public static string PluginButtonToolTip_NeedsToBeInSingleProfile => Loc.Localize("InstallerUnloadNeedsToBeInSingleProfile", "This plugin is in more than one collection. If you want to enable or disable it, please do so by enabling or disabling the collections it is in.\nIf you want to manage it here, make sure it is only in a single collection.");

        public static string PluginButtonToolTip_SafeMode => Loc.Localize("InstallerButtonSafeModeTooltip", "Cannot enable plugins in safe mode.");

        public static string PluginButtonToolTip_SingleProfileDisabled(string name) => Loc.Localize("InstallerSingleProfileDisabled", "The collection '{0}' which contains this plugin is disabled.\nPlease enable it in the collections manager to toggle the plugin individually.").Format(name);
        #endregion

        #region Notifications
        public static string Notifications_PluginInstalledTitle => Loc.Localize("NotificationsPluginInstalledTitle", "Plugin installed!");

        public static string Notifications_PluginInstalled(string name) => Loc.Localize("NotificationsPluginInstalled", "'{0}' was successfully installed.").Format(name);

        public static string Notifications_PluginNotInstalledTitle => Loc.Localize("NotificationsPluginNotInstalledTitle", "Plugin not installed!");

        public static string Notifications_PluginNotInstalled(string name) => Loc.Localize("NotificationsPluginNotInstalled", "'{0}' failed to install.").Format(name);

        public static string Notifications_NoUpdatesFoundTitle => Loc.Localize("NotificationsNoUpdatesFoundTitle", "No updates found!");

        public static string Notifications_NoUpdatesFound => Loc.Localize("NotificationsNoUpdatesFound", "No updates were found.");

        public static string Notifications_UpdatesInstalledTitle => Loc.Localize("NotificationsUpdatesInstalledTitle", "Updates installed!");

        public static string Notifications_UpdatesInstalled(List<PluginUpdateStatus> updates)
            => Loc.Localize("NotificationsUpdatesInstalled", "Updates for {0} of your plugins were installed.\n\n{1}")
                  .Format(updates.Count, string.Join(", ", updates.Select(x => x.InternalName)));

        // Entries keyed AutoUpdate* reuse the auto-updater's keys and fallbacks, so its existing translations apply here too.
        public static string Notifications_UpdatingTitle => Loc.Localize("AutoUpdateUpdatingPlugins", "Updating plugins...");

        public static string Notifications_Updating(string name) => Loc.Localize("AutoUpdateUpdating", "Updating {0}...").Format(name);

        public static string Notifications_UpdatesFailedTitle => Loc.Localize("AutoUpdateUpdatesFailed", "Updates failed!");

        public static string Notifications_UpdatesFailed => Loc.Localize("AutoUpdateUpdatesFailedContent", "Some plugins failed to update. Please check the plugin installer for more information.");

        public static string Notifications_FailedPlugins(IEnumerable<string> names) => Loc.Localize("AutoUpdateFailedPlugins", "Failed plugin(s): {0}").Format(string.Join(", ", names));

        public static string Notifications_UpdatesPartialTitle => Loc.Localize("InstallerNotificationUpdatesPartialTitle", "部分插件更新失敗！");

        public static string Notifications_InstallingTitle => Loc.Localize("InstallerNotificationInstallingTitle", "正在安裝插件...");

        public static string Notifications_Installing(string name) => Loc.Localize("InstallerNotificationInstalling", "正在安裝 {0}...").Format(name);

        public static string Notifications_PluginAlreadyUpToDate(string name) => Loc.Localize("InstallerNotificationPluginAlreadyUpToDate", "{0} 已是最新版本，不需要更新。").Format(name);

        public static string Notifications_PluginDisabledTitle => Loc.Localize("NotificationsPluginDisabledTitle", "Plugin disabled!");

        public static string Notifications_PluginDisabled(string name) => Loc.Localize("NotificationsPluginDisabled", "'{0}' was disabled.").Format(name);

        public static string Notifications_PluginEnabledTitle => Loc.Localize("NotificationsPluginEnabledTitle", "Plugin enabled!");

        public static string Notifications_PluginEnabled(string name) => Loc.Localize("NotificationsPluginEnabled", "'{0}' was enabled.").Format(name);
        #endregion

        #region Footer
        public static string FooterButton_UpdatePlugins => Loc.Localize("InstallerUpdatePlugins", "Update plugins");

        public static string FooterButton_UpdateSafeMode => Loc.Localize("InstallerUpdateSafeMode", "Can't update in safe mode");

        public static string FooterButton_InProgress => Loc.Localize("InstallerInProgress", "Install in progress...");

        public static string FooterButton_NoUpdates => Loc.Localize("InstallerNoUpdates", "No updates found!");

        public static string FooterButton_UpdateComplete(int count) => Loc.Localize("InstallerUpdateComplete", "{0} plugins updated!").Format(count);

        public static string FooterButton_Settings => Loc.Localize("InstallerSettings", "Settings");

        public static string FooterButton_ScanDevPlugins => Loc.Localize("InstallerScanDevPlugins", "Scan Dev Plugins");

        public static string FooterButton_Close => Loc.Localize("InstallerClose", "Close");
        #endregion

        #region Update modal
        public static string UpdateModal_Title => Loc.Localize("UpdateQuestionModal", "Update Available");

        public static string UpdateModal_UpdateAvailable(string name) => Loc.Localize("UpdateModalUpdateAvailable", "An update for \"{0}\" is available.\nDo you want to update it before enabling?\nUpdates will fix bugs and incompatibilities, and may add new features.").Format(name);

        public static string UpdateModal_Yes => Loc.Localize("UpdateModalYes", "Update plugin");

        public static string UpdateModal_No => Loc.Localize("UpdateModalNo", "Just enable");
        #endregion

        #region Error modal
        public static string ErrorModal_Title => Loc.Localize("InstallerError", "Installer Error");

        public static string ErrorModal_InstallContactAuthor => Loc.Localize(
            "InstallerContactAuthor",
            "Please restart your game and try again. If this error occurs again, please contact the plugin author.");

        public static string ErrorModal_InstallFail(string name) => Loc.Localize("InstallerInstallFail", "Failed to install plugin {0}.\n{1}").Format(name, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_SingleUpdateFail(string name, string why) => Loc.Localize("InstallerSingleUpdateFail", "Failed to update plugin {0} ({1}).\n{2}").Format(name, why, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_DeleteConfigFail(string name) => Loc.Localize("InstallerDeleteConfigFail", "Failed to reset the plugin {0}.\n\nThe plugin may not support this action. You can try deleting the configuration manually while the game is shut down - please see the FAQ.").Format(name);

        public static string ErrorModal_EnableFail(string name) => Loc.Localize("InstallerEnableFail", "Failed to enable plugin {0}.\n{1}").Format(name, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_DisableFail(string name) => Loc.Localize("InstallerDisableFail", "Failed to disable plugin {0}.\n{1}").Format(name, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_UnloadFail(string name) => Loc.Localize("InstallerUnloadFail", "Failed to unload plugin {0}.\n{1}").Format(name, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_LoadFail(string name) => Loc.Localize("InstallerLoadFail", "Failed to load plugin {0}.\n{1}").Format(name, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_DeleteFail(string name) => Loc.Localize("InstallerDeleteFail", "Failed to delete plugin {0}.\n{1}").Format(name, ErrorModal_InstallContactAuthor);

        public static string ErrorModal_UpdaterFatal => Loc.Localize("InstallerUpdaterFatal", "Failed to update plugins.\nPlease restart your game and try again. If this error occurs again, please complain.");

        public static string ErrorModal_ProfileApplyFail => Loc.Localize("InstallerProfileApplyFail", "Failed to process collections.\nPlease restart your game and try again. If this error occurs again, please complain.");

        public static string ErrorModal_UpdaterFail(int failCount) => Loc.Localize("InstallerUpdaterFail", "Failed to update {0} plugins.\nPlease restart your game and try again. If this error occurs again, please complain.").Format(failCount);

        public static string ErrorModal_UpdaterFailPartial(int successCount, int failCount) => Loc.Localize("InstallerUpdaterFailPartial", "Updated {0} plugins, failed to update {1}.\nPlease restart your game and try again. If this error occurs again, please complain.").Format(successCount, failCount);

        public static string ErrorModal_HintBlame(string plugins) => Loc.Localize("InstallerErrorPluginInfo", "\n\nThe following plugins caused these issues:\n\n{0}\nYou may try removing these plugins manually and reinstalling them.").Format(plugins);

        // public static string ErrorModal_Hint => Loc.Localize("InstallerErrorHint", "The plugin installer ran into an issue or the plugin is incompatible.\nPlease restart the game and report this error on our discord.");
        #endregion

        #region Feedback Modal
        public static string FeedbackModal_Title => Loc.Localize("InstallerFeedback", "Send Feedback");

        public static string FeedbackModal_Text(string pluginName) => Loc.Localize("InstallerFeedbackInfo", "You can send feedback to the developer of \"{0}\" here.").Format(pluginName);

        public static string FeedbackModal_HasUpdate => Loc.Localize("InstallerFeedbackHasUpdate", "A new version of this plugin is available, please update before reporting bugs.");

        public static string FeedbackModal_ContactAnonymous => Loc.Localize("InstallerFeedbackContactAnonymous", "Submit feedback anonymously");

        public static string FeedbackModal_ContactAnonymousWarning => Loc.Localize("InstallerFeedbackContactAnonymousWarning", "No response will be forthcoming.\nUntick \"{0}\" and provide contact information if you need help.").Format(FeedbackModal_ContactAnonymous);

        public static string FeedbackModal_ContactInformation => Loc.Localize("InstallerFeedbackContactInfo", "Contact information");

        public static string FeedbackModal_ContactInformationHelp => Loc.Localize("InstallerFeedbackContactInfoHelp", "Discord usernames and e-mail addresses are accepted.\nIf you submit a Discord username, please join our discord server so that we can reach out to you easier.");

        public static string FeedbackModal_ContactInformationWarning => Loc.Localize("InstallerFeedbackContactInfoWarning", "Do not submit in-game character names.");

        public static string FeedbackModal_ContactInformationRequired => Loc.Localize("InstallerFeedbackContactInfoRequired", "Contact information has not been provided. We require contact information to respond to questions, or to request additional information to troubleshoot problems.");

        public static string FeedbackModal_ContactInformationDiscordButton => Loc.Localize("ContactInformationDiscordButton", "Join XIVLauncher & Dalamud Discord");

        public static string FeedbackModal_ContactInformationDiscordUrl => Loc.Localize("ContactInformationDiscordUrl", "https://goat.place/");

        public static string FeedbackModal_IncludeLastError => Loc.Localize("InstallerFeedbackIncludeLastError", "Include last error message");

        public static string FeedbackModal_IncludeLastErrorHint => Loc.Localize("InstallerFeedbackIncludeLastErrorHint", "This option can give the plugin developer useful feedback on what exactly went wrong.");

        public static string FeedbackModal_Hint => Loc.Localize("InstallerFeedbackHint", "All plugin developers will be able to see your feedback.\nPlease never include any personal or revealing information.\nIf you chose to include the last error message, information like your Windows username may be included.\n\nThe collected feedback is not stored on our end and immediately relayed to Discord.");

        public static string FeedbackModal_NotificationSuccess => Loc.Localize("InstallerFeedbackNotificationSuccess", "Your feedback was sent successfully!");

        public static string FeedbackModal_NotificationError => Loc.Localize("InstallerFeedbackNotificationError", "Your feedback could not be sent.");
        #endregion

        #region Testing Warning Modal
        public static string TestingWarningModal_Title => Loc.Localize("InstallerTestingWarning", "Warning###InstallerTestingWarning");

        public static string TestingWarningModal_DowngradeBody => Loc.Localize("InstallerTestingWarningDowngradeBody", "Take care! If you opt out of testing for a plugin, you will remain on the testing version until it is deleted and reinstalled, or the non-testing version of the plugin is updated.\nKeep in mind that you may lose the settings for this plugin if you downgrade manually.");
        #endregion

        #region Delete Plugin Config Warning Modal
        public static string DeletePluginConfigWarningModal_Title => Loc.Localize("InstallerDeletePluginConfigWarning", "Warning###InstallerDeletePluginConfigWarning");

        public static string DeletePluginConfigWarningModal_ExplainTesting() => Loc.Localize("InstallerDeletePluginConfigWarningExplainTesting", "Do not select this option if you are only trying to disable testing!");

        public static string DeletePluginConfigWarningModal_Body(string pluginName) => Loc.Localize("InstallerDeletePluginConfigWarningBody", "Are you sure you want to delete all data and configuration for {0}?\nYou will lose all of your settings for this plugin.").Format(pluginName);

        public static string DeletePluginConfirmWarningModal_Yes => Loc.Localize("InstallerDeletePluginConfigWarningYes", "Yes");

        public static string DeletePluginConfirmWarningModal_No => Loc.Localize("InstallerDeletePluginConfigWarningNo", "No");
        #endregion

        #region Plugin Update chatbox
        public static string PluginUpdateHeader_Chatbox => Loc.Localize("DalamudPluginUpdates", "Updates:");
        #endregion

        #region Error modal buttons
        public static string ErrorModalButton_Ok => Loc.Localize("OK", "OK");
        #endregion

        #region Other
        public static string SafeModeDisclaimer => Loc.Localize("SafeModeDisclaimer", "You enabled safe mode, no plugins will be loaded.\nYou may delete plugins from the \"Installed plugins\" tab.\nSimply restart your game to disable safe mode.");
        #endregion

        #region Profiles
        public static string Profiles_CouldNotAdd =>
            Loc.Localize("InstallerProfilesCouldNotAdd", "Couldn't add plugin to this collection.");

        public static string Profiles_CouldNotRemove =>
            Loc.Localize("InstallerProfilesCouldNotRemove", "Couldn't remove plugin from this collection.");

        public static string Profiles_None => Loc.Localize("InstallerProfilesNone", "No collections! Go add some in \"Plugin Collections\"!");

        public static string Profiles_RemoveFromAll =>
            Loc.Localize("InstallerProfilesRemoveFromAll", "Remove from all collections");

        #endregion

        #region VerifiedCheckmark

        public static string VerifiedCheckmark_VerifiedTooltip =>
            Loc.Localize("VerifiedCheckmarkVerifiedTooltip", "This plugin has been reviewed by the Dalamud team.\n" +
                                                             "It follows our technical and safety criteria, and adheres to our guidelines.");

        public static string VerifiedCheckmark_UnverifiedTooltip =>
            Loc.Localize("VerifiedCheckmarkUnverifiedTooltip", "This plugin has not been reviewed by the Dalamud team.\n" +
                                                               "We cannot take any responsibility for custom plugins and repositories.\n" +
                                                               "Please make absolutely sure that you only install plugins from developers you trust.\n\n" +
                                                               "You will not receive support for plugins installed from custom repositories on the XIVLauncher & Dalamud server.");
        #endregion
    }

    /// <summary>The split search terms for one search text, with the per-term values the scorer needs.</summary>
    private sealed class SearchTermSet
    {
        public SearchTermSet(string source, string[] terms)
        {
            this.Source = source;
            this.Terms = terms;
            this.SpacePrefixed = new string[terms.Length];
            this.HasHanScript = new bool[terms.Length];
            for (var i = 0; i < terms.Length; i++)
            {
                this.SpacePrefixed[i] = " " + terms[i];
                this.HasHanScript[i] = ContainsHanScript(terms[i]);
            }
        }

        public string Source { get; }

        public string[] Terms { get; }

        public string[] SpacePrefixed { get; }

        public bool[] HasHanScript { get; }
    }
}
