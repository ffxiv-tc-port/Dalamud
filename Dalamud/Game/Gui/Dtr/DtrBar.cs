using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

using Dalamud.Configuration.Internal;
using Dalamud.Game.Addon.Events;
using Dalamud.Game.Addon.Events.EventDataTypes;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.IoC;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Dalamud.Game.Gui.Dtr;

/// <summary>
/// Class used to interface with the server info bar.
/// </summary>
[ServiceManager.EarlyLoadedService]
internal sealed unsafe class DtrBar : IInternalDisposableService, IDtrBar
{
    private const uint BaseNodeId = 1000;
    private const float DefaultRowHeight = 24;
    private const float HiddenNodeX = -10000;

    private static readonly ModuleLog Log = new("DtrBar");

    [ServiceManager.ServiceDependency]
    private readonly Framework framework = Service<Framework>.Get();

    [ServiceManager.ServiceDependency]
    private readonly GameGui gameGui = Service<GameGui>.Get();

    [ServiceManager.ServiceDependency]
    private readonly DalamudConfiguration configuration = Service<DalamudConfiguration>.Get();

    [ServiceManager.ServiceDependency]
    private readonly AddonEventManager uiEventManager = Service<AddonEventManager>.Get();

    [ServiceManager.ServiceDependency]
    private readonly AddonLifecycle addonLifecycle = Service<AddonLifecycle>.Get();

    private readonly AddonLifecycleEventListener dtrPostDrawListener;
    private readonly AddonLifecycleEventListener dtrPostRequestedUpdateListener;
    private readonly AddonLifecycleEventListener dtrPreFinalizeListener;

    private readonly ReaderWriterLockSlim entriesLock = new();
    private readonly List<DtrBarEntry> entries = [];

    private readonly Dictionary<uint, List<IAddonEventHandle>> eventHandles = new();

    private ImmutableList<IReadOnlyDtrBarEntry>? entriesReadOnlyCopy;

    private Utf8String* emptyString;

    private uint runningNodeIds = BaseNodeId;
    private float entryStartPos = float.NaN;

    // Framework thread only. Feeds the one-time diagnostic in RecreateNodes.
    private bool finalizedSinceRecreate;
    private bool staleNodesLogged;

    // Written by Update, read by FixCollision; both run on the framework thread.
    private int layoutRowCount;
    private float layoutWidestRowWidth;
    private float layoutRowPitch;
    private bool screenSizeUnavailable;

    // The bar's collision node vertical span as the game set it, and what we last wrote over it (NaN = nothing).
    private float collisionNativeY;
    private ushort collisionNativeHeight;
    private float collisionAppliedY = float.NaN;
    private ushort collisionAppliedHeight;

    [ServiceManager.ServiceConstructor]
    private DtrBar()
    {
        this.dtrPostDrawListener = new AddonLifecycleEventListener(AddonEvent.PostDraw, "_DTR", this.FixCollision);
        this.dtrPostRequestedUpdateListener = new AddonLifecycleEventListener(AddonEvent.PostRequestedUpdate, "_DTR", this.FixCollision);
        this.dtrPreFinalizeListener = new AddonLifecycleEventListener(AddonEvent.PreFinalize, "_DTR", this.PreFinalize);

        this.addonLifecycle.RegisterListener(this.dtrPostDrawListener);
        this.addonLifecycle.RegisterListener(this.dtrPostRequestedUpdateListener);
        this.addonLifecycle.RegisterListener(this.dtrPreFinalizeListener);

        this.framework.Update += this.Update;

        this.configuration.DtrOrder ??= [];
        this.configuration.DtrIgnore ??= [];
        this.configuration.QueueSave();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IReadOnlyDtrBarEntry> Entries
    {
        get
        {
            var erc = this.entriesReadOnlyCopy;
            if (erc is null)
            {
                this.entriesLock.EnterReadLock();
                this.entriesReadOnlyCopy = erc = [..this.entries];
                this.entriesLock.ExitReadLock();
            }

            return erc;
        }
    }

    /// <summary>
    /// Get a DTR bar entry.
    /// This allows you to add your own text, and users to sort it.
    /// </summary>
    /// <param name="plugin">Plugin that owns the DTR bar, or <c>null</c> if owned by Dalamud.</param>
    /// <param name="title">A user-friendly name for sorting.</param>
    /// <param name="text">The text the entry shows.</param>
    /// <returns>The entry object used to update, hide and remove the entry.</returns>
    /// <exception cref="ArgumentException">Thrown when an entry with the specified title exists.</exception>
    public IDtrBarEntry Get(LocalPlugin? plugin, string title, SeString? text = null)
    {
        this.entriesLock.EnterUpgradeableReadLock();

        foreach (var existingEntry in this.entries)
        {
            if (existingEntry.Title == title)
            {
                if (existingEntry.ShouldBeRemoved)
                {
                    if (plugin == existingEntry.OwnerPlugin)
                    {
                        Log.Debug(
                            "Reviving entry: {what}; owner: {plugin}({pluginId})",
                            title,
                            plugin?.InternalName,
                            plugin?.EffectiveWorkingPluginId);
                    }
                    else
                    {
                        Log.Debug(
                            "Reviving entry: {what}; old owner: {old}({oldId}); new owner: {new}({newId})",
                            title,
                            existingEntry.OwnerPlugin?.InternalName,
                            existingEntry.OwnerPlugin?.EffectiveWorkingPluginId,
                            plugin?.InternalName,
                            plugin?.EffectiveWorkingPluginId);
                        existingEntry.OwnerPlugin = plugin;
                    }

                    existingEntry.ShouldBeRemoved = false;
                }

                this.entriesLock.ExitUpgradeableReadLock();
                if (plugin == existingEntry.OwnerPlugin)
                    return existingEntry;

                Log.Debug(
                    "Entry already has a different owner: {what}; owner: {old}({oldId}); requester: {new}({newId})",
                    title,
                    existingEntry.OwnerPlugin?.InternalName,
                    existingEntry.OwnerPlugin?.EffectiveWorkingPluginId,
                    plugin?.InternalName,
                    plugin?.EffectiveWorkingPluginId);
                throw new ArgumentException("An entry with the same title already exists.");
            }
        }

        this.entriesLock.EnterWriteLock();
        var entry = new DtrBarEntry(this.configuration, title, null) { Text = text, OwnerPlugin = plugin };
        this.entries.Add(entry);
        Log.Debug(
            "Adding entry: {what}; owner: {owner}({id})",
            title,
            plugin?.InternalName,
            plugin?.EffectiveWorkingPluginId);

        // Add the entry to the end of the order list, if it's not there already.
        var dtrOrder = this.configuration.DtrOrder ??= [];
        if (!dtrOrder.Contains(entry.Title))
            dtrOrder.Add(entry.Title);
        this.ApplySortUnsafe(dtrOrder);

        this.entriesReadOnlyCopy = null;
        this.entriesLock.ExitWriteLock();

        this.entriesLock.ExitUpgradeableReadLock();
        return entry;
    }

    /// <inheritdoc/>
    public IDtrBarEntry Get(string title, SeString? text = null) => this.Get(null, title, text);

    /// <summary>
    /// Removes a DTR bar entry from the system.
    /// </summary>
    /// <param name="plugin">Plugin that owns the DTR bar, or <c>null</c> if owned by Dalamud.</param>
    /// <param name="title">Title of the entry to remove, or <c>null</c> to remove all entries under the plugin.</param>
    /// <remarks>Remove operation is not immediate. If you try to add right after removing, the operation may fail.
    /// </remarks>
    public void Remove(LocalPlugin? plugin, string? title)
    {
        this.entriesLock.EnterUpgradeableReadLock();

        foreach (var entry in this.entries)
        {
            if ((title is null || entry.Title == title) && (plugin is null || entry.OwnerPlugin == plugin))
            {
                if (!entry.Added)
                {
                    Log.Debug("Removing entry immediately because it is not added yet: {what}", entry.Title);
                    this.entriesLock.EnterWriteLock();
                    this.RemoveEntry(entry);
                    this.entries.Remove(entry);
                    this.entriesReadOnlyCopy = null;
                    this.entriesLock.ExitWriteLock();
                }
                else if (!entry.ShouldBeRemoved)
                {
                    Log.Debug("Queueing entry for removal: {what}", entry.Title);
                    entry.Remove();
                }
                else
                {
                    Log.Debug("Entry is already marked for removal: {what}", entry.Title);
                }

                break;
            }
        }

        this.entriesLock.ExitUpgradeableReadLock();
    }

    /// <inheritdoc/>
    public void Remove(string title) => this.Remove(null, title);

    /// <inheritdoc/>
    void IInternalDisposableService.DisposeService()
    {
        this.addonLifecycle.UnregisterListener(this.dtrPostDrawListener);
        this.addonLifecycle.UnregisterListener(this.dtrPostRequestedUpdateListener);
        this.addonLifecycle.UnregisterListener(this.dtrPreFinalizeListener);

        this.framework.RunOnFrameworkThread(
            () =>
            {
                this.entriesLock.EnterWriteLock();
                foreach (var entry in this.entries)
                    this.RemoveEntry(entry);
                this.entries.Clear();
                this.entriesReadOnlyCopy = null;
                this.entriesLock.ExitWriteLock();

                this.RestoreCollisionSpan();
            }).Wait();

        this.framework.Update -= this.Update;

        if (this.emptyString != null)
        {
            this.emptyString->Dtor();
            this.emptyString = null;
        }
    }

    /// <summary>
    /// Remove native resources for the specified entry.
    /// </summary>
    /// <param name="toRemove">The resources to remove.</param>
    internal void RemoveEntry(DtrBarEntry toRemove)
    {
        this.RemoveNode(toRemove);

        if (toRemove.Storage != null)
        {
            toRemove.Storage->Dtor(true);
            toRemove.Storage = null;
        }

        toRemove.AppliedText = null;
    }

    /// <summary>
    /// Check whether an entry with the specified title exists.
    /// </summary>
    /// <param name="title">The title to check for.</param>
    /// <returns>Whether an entry with that title is registered.</returns>
    internal bool HasEntry(string title)
    {
        var found = false;

        this.entriesLock.EnterReadLock();
        for (var i = 0; i < this.entries.Count && !found; i++)
            found = this.entries[i].Title == title;
        this.entriesLock.ExitReadLock();

        return found;
    }

    /// <summary>
    /// Dirty the DTR bar entry with the specified title.
    /// </summary>
    /// <param name="title">Title of the entry to dirty.</param>
    /// <returns>Whether the entry was found.</returns>
    internal bool MakeDirty(string title)
    {
        var found = false;

        this.entriesLock.EnterReadLock();
        for (var i = 0; i < this.entries.Count && !found; i++)
        {
            found = this.entries[i].Title == title;
            if (found)
            {
                this.entries[i].Dirty = true;
                this.entries[i].AppliedText = null;
            }
        }

        this.entriesLock.ExitReadLock();

        return found;
    }

    /// <summary>
    /// Reapply the DTR entry ordering from <see cref="DalamudConfiguration"/>.
    /// </summary>
    internal void ApplySort()
    {
        this.entriesLock.EnterWriteLock();
        this.ApplySortUnsafe(this.configuration.DtrOrder ??= []);
        this.entriesLock.ExitWriteLock();
    }

    private void ApplySortUnsafe(List<string> dtrOrder)
    {
        // Sort the current entry list, based on the order in the configuration.
        var positions = dtrOrder
                        .Select(entry => (entry, index: dtrOrder.IndexOf(entry)))
                        .ToDictionary(x => x.entry, x => x.index);

        this.entries.Sort((x, y) =>
        {
            var xPos = positions.TryGetValue(x.Title, out var xIndex) ? xIndex : int.MaxValue;
            var yPos = positions.TryGetValue(y.Title, out var yIndex) ? yIndex : int.MaxValue;
            return xPos.CompareTo(yPos);
        });
        this.entriesReadOnlyCopy = null;
    }

    private AtkUnitBase* GetDtr() => this.gameGui.GetAddonByName("_DTR").Struct;

    private void Update(IFramework unused)
    {
        var dtr = this.GetDtr();
        if (dtr == null || dtr->RootNode == null || dtr->RootNode->ChildNode == null) return;

        // The collision node on the DTR element is always the width of its content
        if (dtr->UldManager.NodeList == null) return;

        // If we have an unmodified DTR but still have entries, we need to
        // work to reset our state.
        if (!this.CheckForDalamudNodes(dtr))
            this.RecreateNodes();

        var collisionNode = dtr->GetNodeById(17);
        if (collisionNode == null) return;

        // We haven't calculated the native size yet, so we don't know where to start positioning.
        if (float.IsNaN(this.entryStartPos)) return;

        var wrap = this.configuration.DtrWrapWhenTooLong;
        var rowLimit = wrap ? this.ComputeRowLimit(dtr) : float.PositiveInfinity;
        var rowPitch = wrap ? this.ComputeRowPitch(dtr) : 0f;
        var cursor = default(DtrRowCursor);

        this.entriesLock.EnterUpgradeableReadLock();
        for (var i = 0; i < this.entries.Count; i++)
        {
            var data = this.entries[i];
            if (data.ShouldBeRemoved)
            {
                Log.Debug("Removing entry from Framework.Update: {what}", data.Title);
                this.entriesLock.EnterWriteLock();
                this.entries.RemoveAt(i);
                this.RemoveEntry(data);
                this.entriesReadOnlyCopy = null;
                this.entriesLock.ExitWriteLock();
                i--;
                continue;
            }

            if (!data.Added)
                data.Added = this.AddNode(data);

            if (!data.Added || data.TextNode is null) // TextNode check is unnecessary, but just in case.
                continue;

            var isHide = !data.Shown || data.UserHidden;
            var node = data.TextNode;
            var nodeHidden = !node->IsVisible();

            if (!isHide)
            {
                if (nodeHidden)
                    node->ToggleVisibility(true);

                var text = data.Text;
                if (data is { Added: true, TextNode: not null } && text is not null && (data.Dirty || nodeHidden))
                {
                    // Plugins that set the same text every frame would otherwise re-encode and re-measure every frame.
                    if (nodeHidden)
                        data.AppliedText = null;

                    var encoded = data.EncodeIfChanged(text);
                    if (encoded is not null)
                    {
                        if (data.Storage == null)
                        {
                            data.Storage = Utf8String.CreateEmpty();
                        }

                        data.Storage->SetString(encoded);
                        node->SetText(data.Storage->StringPtr);

                        ushort w = 0, h = 0;
                        node->GetTextDrawSize(&w, &h, node->NodeText.StringPtr);
                        node->SetWidth(w);
                        data.AppliedText = encoded;
                    }
                }

                var elementWidth = data.TextNode->Width + this.configuration.DtrSpacing;
                var offset = DtrBarLayout.Place(ref cursor, elementWidth, rowLimit);
                var y = 2 + (cursor.Row * rowPitch);

                if (this.configuration.DtrSwapDirection)
                    data.TextNode->SetPositionFloat(this.entryStartPos + offset + this.configuration.DtrSpacing, y);
                else
                    data.TextNode->SetPositionFloat(this.entryStartPos - offset - elementWidth, y);
            }
            else if (!nodeHidden)
            {
                // If we want the node hidden, shift it up, to prevent collision conflicts
                node->SetYFloat(-collisionNode->Height * dtr->RootNode->ScaleX);

                // Rows wrapped upwards can sit exactly where hidden nodes are parked; move them sideways too.
                if (wrap)
                    node->SetXFloat(HiddenNodeX);
                node->ToggleVisibility(false);
            }

            data.Dirty = false;
        }

        this.entriesLock.ExitUpgradeableReadLock();

        this.layoutRowCount = cursor.RowCount;
        this.layoutWidestRowWidth = cursor.WidestRowUsed;
        this.layoutRowPitch = rowPitch;
    }

    /// <summary>
    /// Row limit in bar units: the user's maximum width, tightened by the room left before the screen edge.
    /// </summary>
    private float ComputeRowLimit(AtkUnitBase* dtr)
    {
        var root = dtr->RootNode;
        var scale = root->ScaleX;
        var room = float.NaN;
        if (scale > 0)
        {
            var startOnScreen = root->X + (this.entryStartPos * scale);
            if (!this.configuration.DtrSwapDirection)
            {
                room = startOnScreen / scale;
            }
            else
            {
                var screenWidth = this.GetScreenSize().X;
                if (screenWidth > 0)
                    room = (screenWidth - startOnScreen) / scale;
            }
        }

        return DtrBarLayout.RowLimit(this.configuration.DtrWrapWidth, room);
    }

    /// <summary>
    /// Signed Y distance between rows in bar units; negative when rows stack upwards.
    /// </summary>
    private float ComputeRowPitch(AtkUnitBase* dtr)
    {
        // The native height, not the current one: FixCollision grows the node to cover every row.
        float height = this.collisionNativeHeight > 0 ? this.collisionNativeHeight : DefaultRowHeight;

        var root = dtr->RootNode;
        var centerY = root->Y + (root->Height * root->ScaleY / 2);
        return DtrBarLayout.WrapUpwards(centerY, this.GetScreenSize().Y) ? -height : height;
    }

    /// <summary>
    /// Game screen size, or zero when unknown. Never throws: a failed lookup disables it for the session.
    /// </summary>
    private System.Numerics.Vector2 GetScreenSize()
    {
        if (this.screenSizeUnavailable)
            return default;

        try
        {
            // Device.Instance() is a pointer slot that stays null until the graphics device exists.
            var device = Device.Instance();
            return device == null ? default : new System.Numerics.Vector2(device->Width, device->Height);
        }
        catch (Exception ex)
        {
            this.screenSizeUnavailable = true;
            Log.Warning(ex, "Screen size unavailable; server info bar wrapping falls back to the configured width and rows below the bar");
            return default;
        }
    }

    private void FixCollision(AddonEvent eventType, AddonArgs addonInfo)
    {
        var addon = addonInfo.Addon.Struct;
        if (addon->RootNode is null || addon->UldManager.NodeList is null) return;

        float minX = addon->RootNode->Width;
        var additionalWidth = 0;
        AtkResNode* collisionNode = null;

        for (var index = 0; index < addon->UldManager.NodeListCount; index++)
        {
            var node = addon->UldManager.NodeList[index];

            // NodeListCount only bounds the array; individual slots may still be null.
            // Dereferencing one is an AccessViolation, which cannot be caught.
            if (node == null) continue;

            if (node->IsVisible())
            {
                var nodeId = node->NodeId;
                var nodeType = node->Type;

                if (nodeType == NodeType.Collision)
                {
                    collisionNode = node;
                }
                else if (nodeId >= BaseNodeId)
                {
                    // Dalamud-created node
                    additionalWidth += node->Width + this.configuration.DtrSpacing;
                }
                else if ((nodeType == NodeType.Res || (ushort)nodeType >= 1000) &&
                         (node->ChildNode == null || node->ChildNode->IsVisible()))
                {
                    // Native top-level node. These are are either res nodes or button components.
                    // Both the node and its child (if it has one) must be visible for the node to be counted.
                    minX = MathF.Min(minX, node->X);
                }
            }
        }

        if (collisionNode == null) return;

        // Entry nodes outside this node never see the cursor: the game hit-tests an addon's window
        // collision node before its child nodes. So with extra rows it spans the widest row and all rows.
        var rowCount = this.configuration.DtrWrapWhenTooLong ? this.layoutRowCount : 0;
        if (rowCount > 1)
            additionalWidth = (int)MathF.Ceiling(this.layoutWidestRowWidth);

        this.UpdateCollisionSpan(collisionNode, rowCount);

        var nativeWidth = addon->RootNode->Width - (int)minX;
        var targetX = minX - (this.configuration.DtrSwapDirection ? 0 : additionalWidth);
        var targetWidth = (ushort)(nativeWidth + additionalWidth);

        if (collisionNode->Width != targetWidth || Math.Abs(collisionNode->X - targetX) > 0.0001)
        {
            collisionNode->SetWidth(targetWidth);
            collisionNode->SetXFloat(targetX);
        }

        // If we are drawing backwards, we should start from the right side of the native nodes.
        this.entryStartPos = this.configuration.DtrSwapDirection ? minX + nativeWidth : minX;
    }

    private void PreFinalize(AddonEvent type, AddonArgs args)
    {
        this.finalizedSinceRecreate = true;
        this.entryStartPos = float.NaN;
        this.layoutRowCount = 0;
        this.collisionAppliedY = float.NaN;
    }

    /// <summary>
    /// Grow the bar's collision node vertically over every row, or put the game's span back with one row.
    /// Without wrapping this never writes: the node's current span is taken as native and kept.
    /// </summary>
    private void UpdateCollisionSpan(AtkResNode* collisionNode, int rowCount)
    {
        // Anything other than what we last wrote is the game's own value.
        if (float.IsNaN(this.collisionAppliedY) ||
            collisionNode->Height != this.collisionAppliedHeight ||
            Math.Abs(collisionNode->Y - this.collisionAppliedY) > 0.0001)
        {
            this.collisionNativeY = collisionNode->Y;
            this.collisionNativeHeight = collisionNode->Height;
            this.collisionAppliedY = float.NaN;
        }

        var (y, height) = DtrBarLayout.CollisionSpan(this.collisionNativeY, this.collisionNativeHeight, this.layoutRowPitch, rowCount);
        if (collisionNode->Height != height || Math.Abs(collisionNode->Y - y) > 0.0001)
        {
            collisionNode->SetHeight(height);
            collisionNode->SetYFloat(y);
        }

        var isNative = height == this.collisionNativeHeight && Math.Abs(y - this.collisionNativeY) <= 0.0001;
        this.collisionAppliedY = isNative ? float.NaN : y;
        this.collisionAppliedHeight = height;
    }

    /// <summary>
    /// Put collision node 17's span back to the game's value if we changed it. Framework thread only.
    /// </summary>
    private void RestoreCollisionSpan()
    {
        if (float.IsNaN(this.collisionAppliedY)) return;

        var dtr = this.GetDtr();
        if (dtr == null || dtr->RootNode == null || dtr->UldManager.NodeList == null) return;

        var collisionNode = dtr->GetNodeById(17);
        if (collisionNode != null &&
            collisionNode->Height == this.collisionAppliedHeight &&
            Math.Abs(collisionNode->Y - this.collisionAppliedY) <= 0.0001)
        {
            collisionNode->SetHeight(this.collisionNativeHeight);
            collisionNode->SetYFloat(this.collisionNativeY);
        }

        this.collisionAppliedY = float.NaN;
    }

    /// <summary>
    /// Checks if there are any Dalamud nodes in the DTR.
    /// </summary>
    /// <returns>True if there are nodes with an ID > 1000.</returns>
    private bool CheckForDalamudNodes(AtkUnitBase* dtr)
    {
        for (var i = 0; i < dtr->UldManager.NodeListCount; i++)
        {
            var node = dtr->UldManager.NodeList[i];

            // NodeListCount only bounds the array; individual slots may still be null.
            if (node == null) continue;

            if (node->NodeId > 1000)
                return true;
        }

        return false;
    }

    private void RecreateNodes()
    {
        this.runningNodeIds = BaseNodeId;
        var finalized = this.finalizedSinceRecreate;
        this.finalizedSinceRecreate = false;
        var dropped = 0;

        // The old nodes hung off the previous _DTR, which may already be freed: forget them without reading,
        // unlinking or destroying them. If that addon were still alive this only leaves a stray node, never a crash.
        this.entriesLock.EnterReadLock();
        this.eventHandles.Clear();
        foreach (var entry in this.entries)
        {
            entry.Added = false;
            if (entry.TextNode != null)
            {
                entry.TextNode = null;
                dropped++;
            }
        }

        this.entriesLock.ExitReadLock();

        if (dropped > 0 && !this.staleNodesLogged)
        {
            this.staleNodesLogged = true;
            Log.Information(
                "_DTR was rebuilt; skipped {Count} old entry nodes without touching them (_DTR finalize seen: {Finalized}). Logged once per session",
                dropped,
                finalized);
        }
    }

    private bool AddNode(DtrBarEntry data)
    {
        var dtr = this.GetDtr();
        if (dtr == null || dtr->RootNode == null || dtr->UldManager.NodeList == null) return false;

        var node = data.TextNode = this.MakeNode(++this.runningNodeIds);

        this.eventHandles.TryAdd(node->NodeId, new List<IAddonEventHandle>());
        this.eventHandles[node->NodeId].AddRange(new List<IAddonEventHandle>
        {
            this.uiEventManager.AddEvent(AddonEventManager.DalamudInternalKey, (nint)dtr, (nint)node, AddonEventType.MouseOver, this.DtrEventHandler),
            this.uiEventManager.AddEvent(AddonEventManager.DalamudInternalKey, (nint)dtr, (nint)node, AddonEventType.MouseOut, this.DtrEventHandler),
            this.uiEventManager.AddEvent(AddonEventManager.DalamudInternalKey, (nint)dtr, (nint)node, AddonEventType.MouseClick, this.DtrEventHandler),
        });

        var lastChild = dtr->RootNode->ChildNode;
        while (lastChild->PrevSiblingNode != null) lastChild = lastChild->PrevSiblingNode;
        Log.Verbose($"Found last sibling: {(ulong)lastChild:X}");
        lastChild->PrevSiblingNode = (AtkResNode*)node;
        node->ParentNode = lastChild->ParentNode;
        node->NextSiblingNode = lastChild;

        dtr->RootNode->ChildCount = (ushort)(dtr->RootNode->ChildCount + 1);
        Log.Verbose("Set last sibling of DTR and updated child count");

        dtr->UldManager.UpdateDrawNodeList();
        dtr->UpdateCollisionNodeList(false);
        Log.Verbose("Updated node draw list");

        data.Dirty = true;
        data.AppliedText = null;
        return true;
    }

    private void RemoveNode(DtrBarEntry data)
    {
        var dtr = this.GetDtr();
        var node = data.TextNode;
        if (dtr == null || dtr->RootNode == null || dtr->UldManager.NodeList == null || node == null) return;

        if (this.eventHandles.TryGetValue(node->NodeId, out var eventHandles))
        {
            eventHandles.ForEach(handle => this.uiEventManager.RemoveEvent(AddonEventManager.DalamudInternalKey, handle));
            eventHandles.Clear();
        }
        else
        {
            Log.Warning("Could not find AtkResNode with NodeId {nodeId} in eventHandles", node->NodeId);
        }

        var tmpPrevNode = node->PrevSiblingNode;
        var tmpNextNode = node->NextSiblingNode;

        // if (tmpNextNode != null)
        tmpNextNode->PrevSiblingNode = tmpPrevNode;
        if (tmpPrevNode != null)
            tmpPrevNode->NextSiblingNode = tmpNextNode;
        node->Destroy(true);
        data.TextNode = null;

        dtr->RootNode->ChildCount = (ushort)(dtr->RootNode->ChildCount - 1);
        Log.Verbose("Set last sibling of DTR and updated child count");
        dtr->UldManager.UpdateDrawNodeList();
        dtr->UpdateCollisionNodeList(false);
        Log.Verbose("Updated node draw list");
    }

    private AtkTextNode* MakeNode(uint nodeId)
    {
        var newTextNode = IMemorySpace.GetUISpace()->Create<AtkTextNode>(); // AtkUldManager.CreateAtkTextNode();
        if (newTextNode == null)
        {
            Log.Debug("Failed to allocate memory for AtkTextNode");
            return null;
        }

        newTextNode->NodeId = nodeId;
        newTextNode->Type = NodeType.Text;
        newTextNode->NodeFlags = NodeFlags.AnchorLeft | NodeFlags.AnchorTop | NodeFlags.Enabled | NodeFlags.RespondToMouse | NodeFlags.HasCollision | NodeFlags.EmitsEvents;
        newTextNode->DrawFlags = 12;
        newTextNode->SetWidth(22);
        newTextNode->SetHeight(22);
        newTextNode->SetPositionFloat(-200, 2);

        newTextNode->LineSpacing = 12;
        newTextNode->AlignmentFontType = 5;
        newTextNode->FontSize = 14;
        newTextNode->TextFlags = TextFlags.Edge;

        if (this.emptyString == null)
            this.emptyString = Utf8String.FromString(" ");

        newTextNode->SetText(this.emptyString->StringPtr);

        newTextNode->TextColor = new ByteColor { R = 255, G = 255, B = 255, A = 255 };
        newTextNode->EdgeColor = new ByteColor { R = 142, G = 106, B = 12, A = 255 };

        return newTextNode;
    }

    private void DtrEventHandler(AddonEventType atkEventType, AddonEventData eventData)
    {
        var addon = (AtkUnitBase*)eventData.AddonPointer;
        var node = (AtkResNode*)eventData.NodeTargetPointer;

        DtrBarEntry? dtrBarEntry = null;
        this.entriesLock.EnterReadLock();
        foreach (var entry in this.entries)
        {
            if (entry.TextNode == node)
                dtrBarEntry = entry;
        }

        this.entriesLock.ExitReadLock();

        if (dtrBarEntry is { Tooltip: not null })
        {
            switch (atkEventType)
            {
                case AddonEventType.MouseOver:
                    AtkStage.Instance()->TooltipManager.ShowTooltip(addon->Id, node, dtrBarEntry.Tooltip.EncodeWithNullTerminator());
                    break;

                case AddonEventType.MouseOut:
                    AtkStage.Instance()->TooltipManager.HideTooltip(addon->Id);
                    break;
            }
        }

        if (dtrBarEntry is { OnClick: not null })
        {
            switch (atkEventType)
            {
                case AddonEventType.MouseOver:
                    this.uiEventManager.SetCursor(AddonCursorType.Clickable);
                    break;

                case AddonEventType.MouseOut:
                    this.uiEventManager.ResetCursor();
                    break;

                case AddonEventType.MouseClick:
                    dtrBarEntry.OnClick?.Invoke(DtrInteractionEvent.FromMouseEvent(new AddonMouseEventData(eventData)));
                    break;
            }
        }
    }
}

/// <summary>
/// Plugin-scoped version of a AddonEventManager service.
/// </summary>
[PluginInterface]
[ServiceManager.ScopedService]
#pragma warning disable SA1015
[ResolveVia<IDtrBar>]
#pragma warning restore SA1015
internal sealed class DtrBarPluginScoped : IInternalDisposableService, IDtrBar
{
    private readonly LocalPlugin plugin;

    [ServiceManager.ServiceDependency]
    private readonly DtrBar dtrBarService = Service<DtrBar>.Get();

    [ServiceManager.ServiceConstructor]
    private DtrBarPluginScoped(LocalPlugin plugin) => this.plugin = plugin;

    /// <inheritdoc/>
    public IReadOnlyList<IReadOnlyDtrBarEntry> Entries => this.dtrBarService.Entries;

    /// <inheritdoc/>
    void IInternalDisposableService.DisposeService() => this.dtrBarService.Remove(this.plugin, null);

    /// <inheritdoc/>
    public IDtrBarEntry Get(string title, SeString? text = null) => this.dtrBarService.Get(this.plugin, title, text);

    /// <inheritdoc/>
    public void Remove(string title) => this.dtrBarService.Remove(this.plugin, title);
}
