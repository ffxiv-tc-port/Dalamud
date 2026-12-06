using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;

using CheapLoc;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Asserts;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Internal;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing.Persistence;
using Dalamud.Logging.Internal;
using Dalamud.Utility.Internal;

using FFXIVClientStructs.FFXIV.Client.UI;

using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

namespace Dalamud.Interface.Windowing;

/// <summary>
/// Base class you can use to implement an ImGui window for use with the built-in <see cref="WindowSystem"/>.
/// </summary>
public abstract class Window
{
    private const float FadeInOutTime = 0.072f;
    private const string AdditionsPopupName = "WindowSystemContextActions";
    private const string ErrorPanelIdSuffix = "##DalamudWindowError";

    private static readonly ModuleLog Log = new("WindowSystem");

    private static bool wasEscPressedLastFrame = false;

    private readonly TitleBarButton additionsButton;
    private readonly List<TitleBarButton> allButtons = [];

    private bool internalLastIsOpen = false;
    private bool internalIsOpen = false;
    private bool internalIsPinned = false;
    private bool internalIsClickthrough = false;
    private bool didPushInternalAlpha = false;
    private float? internalAlpha = null;
    private bool nextFrameBringToFront = false;

    private bool hasInitializedFromPreset = false;
    private PresetModel.PresetWindow? presetWindow;
    private bool presetDirty = false;

    private bool pushedFadeInAlpha = false;
    private float fadeInTimer = 0f;
    private float fadeOutTimer = 0f;
    private IDrawListTextureWrap? fadeOutTexture = null;
    private Vector2 fadeOutSize = Vector2.Zero;
    private Vector2 fadeOutOrigin = Vector2.Zero;
    private string? fadeOutWindowName;

    private static readonly TimeSpan DrawErrorAutoRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DrawErrorAutoRetrySuppressWindow = TimeSpan.FromSeconds(10);

    private bool hasError = false;
    private Exception? lastError;
    private DateTime lastErrorAt = DateTime.MinValue;
    private bool autoRetrySuppressed = false;
    private bool drawConditionsFailed = false;

    /// <summary>
    /// Initializes a new instance of the <see cref="Window"/> class.
    /// </summary>
    /// <param name="name">The name/ID of this window.
    /// If you have multiple windows with the same name, you will need to
    /// append a unique ID to it by specifying it after "###" behind the window title.
    /// </param>
    /// <param name="flags">The <see cref="ImGuiWindowFlags"/> of this window.</param>
    /// <param name="forceMainWindow">Whether this window should be limited to the main game window.</param>
    protected Window(string name, ImGuiWindowFlags flags = ImGuiWindowFlags.None, bool forceMainWindow = false)
    {
        this.WindowName = name;
        this.Flags = flags;
        this.ForceMainWindow = forceMainWindow;

        this.additionsButton = new()
        {
            Icon = FontAwesomeIcon.Bars,
            IconOffset = new Vector2(2.5f, 1),
            Click = _ =>
            {
                this.internalIsClickthrough = false;
                this.presetDirty = true;
                ImGui.OpenPopup(AdditionsPopupName);
            },
            Priority = int.MinValue,
            AvailableClickthrough = true,
        };
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Window"/> class.
    /// </summary>
    /// <param name="name">The name/ID of this window.
    /// If you have multiple windows with the same name, you will need to
    /// append a unique ID to it by specifying it after "###" behind the window title.
    /// </param>
    protected Window(string name)
        : this(name, ImGuiWindowFlags.None)
    {
    }

    /// <summary>
    /// Flags to control window behavior.
    /// </summary>
    [Flags]
    internal enum WindowDrawFlags
    {
        /// <summary>
        /// Nothing.
        /// </summary>
        None = 0,

        /// <summary>
        /// Enable window opening/closing sound effects.
        /// </summary>
        UseSoundEffects = 1 << 0,

        /// <summary>
        /// Hook into the game's focus management.
        /// </summary>
        UseFocusManagement = 1 << 1,

        /// <summary>
        /// Enable the built-in "additional options" menu on the title bar.
        /// </summary>
        UseAdditionalOptions = 1 << 2,

        /// <summary>
        /// Do not draw non-critical animations.
        /// </summary>
        IsReducedMotion = 1 << 3,
    }

    /// <summary>
    /// Gets or sets the namespace of the window.
    /// </summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// Gets or sets the name of the window.
    /// If you have multiple windows with the same name, you will need to
    /// append an unique ID to it by specifying it after "###" behind the window title.
    /// </summary>
    public string WindowName { get; set; }

    /// <summary>
    /// Gets a value indicating whether the window is focused.
    /// </summary>
    public bool IsFocused { get; private set; }

    /// <summary>
    /// Gets or sets a value indicating whether this window is to be closed with a hotkey, like Escape, and keep game addons open in turn if it is closed.
    /// </summary>
    public bool RespectCloseHotkey { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether this window should not generate sound effects when opening and closing.
    /// </summary>
    public bool DisableWindowSounds { get; set; } = false;

    /// <summary>
    /// Gets or sets a value representing the sound effect id to be played when the window is opened.
    /// </summary>
    public uint OnOpenSfxId { get; set; } = 23u;

    /// <summary>
    /// Gets or sets a value representing the sound effect id to be played when the window is closed.
    /// </summary>
    public uint OnCloseSfxId { get; set; } = 24u;

    /// <summary>
    /// Gets or sets a value indicating whether this window should not fade in and out, regardless of the users'
    /// preference.
    /// </summary>
    public bool DisableFadeInFadeOut { get; set; } = false;

    /// <summary>
    /// Gets or sets the position of this window.
    /// </summary>
    public Vector2? Position { get; set; }

    /// <summary>
    /// Gets or sets the condition that defines when the position of this window is set.
    /// </summary>
    public ImGuiCond PositionCondition { get; set; }

    /// <summary>
    /// Gets or sets the size of the window. The size provided will be scaled by the global scale.
    /// </summary>
    public Vector2? Size { get; set; }

    /// <summary>
    /// Gets or sets the condition that defines when the size of this window is set.
    /// </summary>
    public ImGuiCond SizeCondition { get; set; }

    /// <summary>
    /// Gets or sets the size constraints of the window. The size constraints provided will be scaled by the global scale.
    /// </summary>
    public WindowSizeConstraints? SizeConstraints { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this window is collapsed.
    /// </summary>
    public bool? Collapsed { get; set; }

    /// <summary>
    /// Gets or sets the condition that defines when the collapsed state of this window is set.
    /// </summary>
    public ImGuiCond CollapsedCondition { get; set; }

    /// <summary>
    /// Gets or sets the window flags.
    /// </summary>
    public ImGuiWindowFlags Flags { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this ImGui window will be forced to stay inside the main game window.
    /// </summary>
    public bool ForceMainWindow { get; set; }

    /// <summary>
    /// Gets or sets this window's background alpha value.
    /// </summary>
    public float? BgAlpha { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this ImGui window should display a close button in the title bar.
    /// </summary>
    public bool ShowCloseButton { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether this window should offer to be pinned via the window's titlebar context menu.
    /// </summary>
    public bool AllowPinning { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether this window should offer to be made click-through via the window's titlebar context menu.
    /// </summary>
    public bool AllowClickthrough { get; set; } = true;

    /// <summary>
    /// Gets a value indicating whether this window is pinned.
    /// </summary>
    public bool IsPinned => this.internalIsPinned;

    /// <summary>
    /// Gets a value indicating whether this window is click-through.
    /// </summary>
    public bool IsClickthrough => this.internalIsClickthrough;

    /// <summary>
    /// Gets or sets a list of available title bar buttons.
    ///
    /// If <see cref="AllowPinning"/> or <see cref="AllowClickthrough"/> are set to true, and this features is not
    /// disabled globally by the user, an internal title bar button to manage these is added when drawing, but it will
    /// not appear in this collection. If you wish to remove this button, set both of these values to false.
    /// </summary>
    public List<TitleBarButton> TitleBarButtons { get; set; } = new();

    /// <summary>
    /// Gets or sets a value indicating whether this window will stay open.
    /// </summary>
    public bool IsOpen
    {
        get => this.internalIsOpen;
        set => this.internalIsOpen = value;
    }

    private bool CanShowCloseButton => this.ShowCloseButton && !this.internalIsClickthrough;

    /// <summary>
    /// Toggle window is open state.
    /// </summary>
    public void Toggle()
    {
        this.IsOpen ^= true;
    }

    /// <summary>
    /// Bring this window to the front.
    /// </summary>
    public void BringToFront()
    {
        if (!this.IsOpen)
            return;

        this.nextFrameBringToFront = true;
    }

    /// <summary>
    /// Code to always be executed before the open-state of the window is checked.
    /// </summary>
    public virtual void PreOpenCheck()
    {
    }

    /// <summary>
    /// Additional conditions for the window to be drawn, regardless of its open-state.
    /// </summary>
    /// <returns>
    /// True if the window should be drawn, false otherwise.
    /// </returns>
    /// <remarks>
    /// Not being drawn due to failing this condition will not change focus or trigger OnClose.
    /// This is checked before PreDraw, but after Update.
    /// </remarks>
    public virtual bool DrawConditions()
    {
        return true;
    }

    /// <summary>
    /// Code to be executed before conditionals are applied and the window is drawn.
    /// </summary>
    public virtual void PreDraw()
    {
        if (this.internalAlpha.HasValue)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, this.internalAlpha.Value);
            this.didPushInternalAlpha = true;
        }
    }

    /// <summary>
    /// Code to be executed after the window is drawn.
    /// </summary>
    public virtual void PostDraw()
    {
        if (this.didPushInternalAlpha)
        {
            ImGui.PopStyleVar();
            this.didPushInternalAlpha = false;
        }
    }

    /// <summary>
    /// Code to be executed every time the window renders.
    /// </summary>
    /// <remarks>
    /// In this method, implement your drawing code.
    /// You do NOT need to ImGui.Begin your window.
    /// </remarks>
    public abstract void Draw();

    /// <summary>
    /// Code to be executed when the window is opened.
    /// </summary>
    public virtual void OnOpen()
    {
    }

    /// <summary>
    /// Code to be executed when the window is closed.
    /// </summary>
    public virtual void OnClose()
    {
    }

    /// <summary>
    /// Code to be executed when the window is safe to be disposed or removed from the window system.
    /// Doing so in <see cref="OnClose"/> may result in animations not playing correctly.
    /// </summary>
    public virtual void OnSafeToRemove()
    {
    }

    /// <summary>
    /// Code to be executed every frame, even when the window is collapsed.
    /// </summary>
    public virtual void Update()
    {
    }

    /// <summary>
    /// Draw the window via ImGui.
    /// </summary>
    /// <param name="internalDrawFlags">Flags controlling window behavior.</param>
    /// <param name="persistence">Handler for window persistence data.</param>
    internal void DrawInternal(WindowDrawFlags internalDrawFlags, WindowSystemPersistence? persistence)
    {
        try
        {
            this.PreOpenCheck();
        }
        catch (Exception ex)
        {
            this.SetError(ex, nameof(this.PreOpenCheck));
        }

        var doFades = (internalDrawFlags & WindowDrawFlags.IsReducedMotion) != WindowDrawFlags.IsReducedMotion && !this.DisableFadeInFadeOut;

        if (!this.IsOpen)
        {
            if (this.internalIsOpen != this.internalLastIsOpen)
            {
                this.internalLastIsOpen = this.internalIsOpen;

                try
                {
                    this.OnClose();
                }
                catch (Exception ex)
                {
                    this.SetError(ex, nameof(this.OnClose));
                }

                this.IsFocused = false;

                if ((internalDrawFlags & WindowDrawFlags.UseSoundEffects) == WindowDrawFlags.UseSoundEffects && !this.DisableWindowSounds)
                    UIGlobals.PlaySoundEffect(this.OnCloseSfxId);
            }

            if (this.fadeOutTexture != null)
            {
                this.fadeOutTimer -= ImGui.GetIO().DeltaTime;
                if (this.fadeOutTimer <= 0f)
                {
                    this.fadeOutTexture.Dispose();
                    this.fadeOutTexture = null;

                    try
                    {
                        this.OnSafeToRemove();
                    }
                    catch (Exception ex)
                    {
                        this.SetError(ex, nameof(this.OnSafeToRemove));
                    }
                }
                else
                {
                    this.DrawFakeFadeOutWindow();
                }
            }

            this.fadeInTimer = doFades ? 0f : FadeInOutTime;
            return;
        }

        this.fadeInTimer += ImGui.GetIO().DeltaTime;
        if (this.fadeInTimer > FadeInOutTime)
            this.fadeInTimer = FadeInOutTime;

        try
        {
            this.Update();
        }
        catch (Exception ex)
        {
            this.SetError(ex, nameof(this.Update));
        }

        // While DrawConditions() itself is what threw, stop asking the window whether it wants
        // to be drawn - otherwise the error panel could never be reached and the window would
        // just silently disappear. The flag is cleared together with the error state.
        if (!this.drawConditionsFailed)
        {
            bool shouldDraw;
            try
            {
                shouldDraw = this.DrawConditions();
            }
            catch (Exception ex)
            {
                // Conservative default for a throwing condition: do not draw this frame.
                this.SetError(ex, nameof(this.DrawConditions));
                this.drawConditionsFailed = true;
                shouldDraw = false;
            }

            if (!shouldDraw)
                return;
        }

        var hasNamespace = !string.IsNullOrEmpty(this.Namespace);

        if (hasNamespace)
            ImGui.PushID(this.Namespace);

        this.PreHandlePreset(persistence);

        if (this.internalLastIsOpen != this.internalIsOpen && this.internalIsOpen)
        {
            this.internalLastIsOpen = this.internalIsOpen;

            try
            {
                this.OnOpen();
            }
            catch (Exception ex)
            {
                this.SetError(ex, nameof(this.OnOpen));
            }

            if ((internalDrawFlags & WindowDrawFlags.UseSoundEffects) == WindowDrawFlags.UseSoundEffects && !this.DisableWindowSounds)
                UIGlobals.PlaySoundEffect(this.OnOpenSfxId);
        }

        var isErrorStylePushed = false;
        var preDrawCompleted = false;
        var outerStacks = WindowStackRecovery.Capture();
        if (!this.hasError)
        {
            var preDrawStyleDepths = this.CaptureStyleStackDepths();
            try
            {
                this.PreDraw();
                preDrawCompleted = true;
            }
            catch (Exception ex)
            {
                // PreDraw() may have pushed style vars, colors or fonts before it threw. Running
                // PostDraw() afterwards would pop an unknown - possibly larger - number of them
                // and underflow ImGui's stacks, so unwind exactly what PreDraw() pushed instead
                // and skip PostDraw() entirely. Nothing else would clean these up: this build of ImGui has
                // ErrorCheckEndFrameRecover() disabled, and End()'s per-window check tolerates leaked pushes.
                WindowStackRecovery.RecoverTo(outerStacks, unwindWindowAtPoint: false);
                this.RestoreStyleStackDepths(preDrawStyleDepths);
                this.didPushInternalAlpha = false;
                this.SetError(ex, nameof(this.PreDraw));
            }
        }

        if (this.hasError)
        {
            Style.StyleModelV1.DalamudStandard.Push();
            isErrorStylePushed = true;
        }
        else
        {
            this.ApplyConditionals();
        }

        if (this.ForceMainWindow)
            ImGuiHelpers.ForceNextWindowMainViewport();

        var wasFocused = this.IsFocused;
        if (wasFocused)
        {
            var style = ImGui.GetStyle();
            var focusedHeaderColor = style.Colors[(int)ImGuiCol.TitleBgActive];
            ImGui.PushStyleColor(ImGuiCol.TitleBgCollapsed, focusedHeaderColor);
        }

        if (this.nextFrameBringToFront)
        {
            ImGui.SetNextWindowFocus();
            this.nextFrameBringToFront = false;
        }

        var flags = this.Flags;

        if (this.internalIsPinned || this.internalIsClickthrough)
        {
            flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize;
        }

        if (this.internalIsClickthrough)
        {
            flags |= ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoMouseInputs;
        }

        // If we have an error, reset all flags to default, and unlock window size.
        var beginName = this.WindowName;
        if (this.hasError)
        {
            // A window that lets mouse input through (overlays, often full screen) would become a panel of the same
            // size that catches every click; show the error in a separate window instead and leave its size alone.
            if ((flags & ImGuiWindowFlags.NoMouseInputs) != 0)
            {
                beginName = this.WindowName + ErrorPanelIdSuffix;
                var scale = ImGui.GetFontSize() / 16;
                ImGui.SetNextWindowSize(new Vector2(560, 380) * scale, ImGuiCond.FirstUseEver);
                var viewport = ImGui.GetMainViewport();
                ImGui.SetNextWindowPos(viewport.Pos + (viewport.Size / 2), ImGuiCond.FirstUseEver, new Vector2(0.5f));
                flags = ImGuiWindowFlags.NoSavedSettings;
            }
            else
            {
                flags = ImGuiWindowFlags.None;
            }

            ImGui.SetNextWindowCollapsed(false, ImGuiCond.Once);
            ImGui.SetNextWindowSizeConstraints(Vector2.Zero, Vector2.PositiveInfinity);
        }

        if (this.CanShowCloseButton ? ImGui.Begin(beginName, ref this.internalIsOpen, flags) : ImGui.Begin(beginName, flags))
        {
            var context = ImGui.GetCurrentContext();
            if (!context.IsNull)
            {
                ImGuiP.GetCurrentWindow().InheritNoInputs = this.internalIsClickthrough;
            }

            if (ImGui.GetWindowViewport().ID != ImGui.GetMainViewport().ID)
            {
                if ((flags & ImGuiWindowFlags.NoInputs) == ImGuiWindowFlags.NoInputs)
                    ImGui.GetWindowViewport().Flags |= ImGuiViewportFlags.NoInputs;
                else
                    ImGui.GetWindowViewport().Flags &= ~ImGuiViewportFlags.NoInputs;
            }

            if (this.hasError)
            {
                this.DrawErrorMessage();
            }
            else
            {
                // Draw the actual window contents
                var drawStyleDepths = this.CaptureStyleStackDepths();
                var innerStacks = WindowStackRecovery.Capture();
                try
                {
                    this.Draw();
                }
                catch (Exception ex)
                {
                    // Unwind whatever Draw() pushed or opened before it threw, so that the End() below closes this
                    // window rather than a child it left open, and the rest of the frame does not inherit it.
                    WindowStackRecovery.RecoverTo(innerStacks, unwindWindowAtPoint: true);
                    this.RestoreStyleStackDepths(drawStyleDepths);
                    this.SetError(ex, nameof(this.Draw));
                }
            }
        }

        var flagsApplicableForTitleBarIcons = (flags & ImGuiWindowFlags.NoDecoration) != ImGuiWindowFlags.NoDecoration &&
                                              (flags & ImGuiWindowFlags.NoTitleBar) != ImGuiWindowFlags.NoTitleBar;
        var showAdditions = (this.AllowPinning || this.AllowClickthrough) &&
                            (internalDrawFlags & WindowDrawFlags.UseAdditionalOptions) == WindowDrawFlags.UseAdditionalOptions &&
                            flagsApplicableForTitleBarIcons;
        var printWindow = false;
        if (showAdditions)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 1f);

            if (ImGui.BeginPopup(AdditionsPopupName, ImGuiWindowFlags.NoMove))
            {
                if (this.internalIsClickthrough)
                    ImGui.BeginDisabled();

                if (this.AllowPinning)
                {
                    var showAsPinned = this.internalIsPinned || this.internalIsClickthrough;
                    if (ImGui.Checkbox(Loc.Localize("WindowSystemContextActionPin", "Pin Window"), ref showAsPinned))
                    {
                        this.internalIsPinned = showAsPinned;
                        this.presetDirty = true;
                    }

                    ImGuiComponents.HelpMarker(
                        Loc.Localize("WindowSystemContextActionPinHint", "Pinned windows will not move or resize when you click and drag them, nor will they close when escape is pressed."));
                }

                if (this.internalIsClickthrough)
                    ImGui.EndDisabled();

                if (this.AllowClickthrough)
                {
                    if (ImGui.Checkbox(
                            Loc.Localize("WindowSystemContextActionClickthrough", "Make clickthrough"),
                            ref this.internalIsClickthrough))
                    {
                        this.presetDirty = true;
                    }

                    ImGuiComponents.HelpMarker(
                        Loc.Localize("WindowSystemContextActionClickthroughHint", "Clickthrough windows will not receive mouse input, move or resize. They are completely inert."));
                }

                var alpha = (this.internalAlpha ?? ImGui.GetStyle().Alpha) * 100f;
                if (ImGui.SliderFloat(Loc.Localize("WindowSystemContextActionAlpha", "Opacity"), ref alpha, 20f,
                                      100f))
                {
                    this.internalAlpha = Math.Clamp(alpha / 100f, 0.2f, 1f);
                    this.presetDirty = true;
                }

                ImGui.SameLine();
                if (ImGui.Button(Loc.Localize("WindowSystemContextActionReset", "Reset")))
                {
                    this.internalAlpha = null;
                    this.presetDirty = true;
                }

                ImGui.TextColored(
                    ImGuiColors.DalamudGrey,
                    Loc.Localize(
                        "WindowSystemContextActionClickthroughDisclaimer",
                        "Open this menu again by clicking the three dashes to disable clickthrough."));

                if (ImGui.Button(Loc.Localize("WindowSystemContextActionPrintWindow", "Print window")))
                    printWindow = true;

                ImGui.EndPopup();
            }

            ImGui.PopStyleVar();
        }

        if (flagsApplicableForTitleBarIcons)
        {
            this.allButtons.Clear();
            this.allButtons.EnsureCapacity(this.TitleBarButtons.Count + 1);
            this.allButtons.AddRange(this.TitleBarButtons);
            if (showAdditions)
                this.allButtons.Add(this.additionsButton);
            this.allButtons.Sort(static (a, b) => b.Priority - a.Priority);
            this.DrawTitleBarButtons();
        }

        if (wasFocused)
        {
            ImGui.PopStyleColor();
        }

        this.IsFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);

        if ((internalDrawFlags & WindowDrawFlags.UseFocusManagement) == WindowDrawFlags.UseFocusManagement && !this.internalIsPinned)
        {
            var escapeDown = Service<KeyState>.Get()[VirtualKey.ESCAPE];
            if (escapeDown && this.IsFocused && !wasEscPressedLastFrame && this.RespectCloseHotkey)
            {
                this.IsOpen = false;
                wasEscPressedLastFrame = true;
            }
            else if (!escapeDown && wasEscPressedLastFrame)
            {
                wasEscPressedLastFrame = false;
            }
        }

        this.fadeOutSize = ImGui.GetWindowSize();
        this.fadeOutOrigin = ImGui.GetWindowPos();
        var isCollapsed = ImGui.IsWindowCollapsed();
        var isDocked = ImGui.IsWindowDocked();

        ImGui.End();

        if (this.pushedFadeInAlpha)
        {
            ImGui.PopStyleVar();
            this.pushedFadeInAlpha = false;
        }

        // TODO: No fade-out if the window is collapsed. We could do this if we knew the "FullSize" of the window
        // from the internal ImGuiWindow, but I don't want to mess with that here for now. We can do this a lot
        // easier with the new bindings.
        // TODO: No fade-out if docking is enabled and the window is docked, since this makes them "unsnap".
        // Ideally we should get rid of this "fake window" thing and just insert a new drawlist at the correct spot.
        if (!this.internalIsOpen && this.fadeOutTexture == null && doFades && !isCollapsed && !isDocked)
        {
            this.fadeOutTexture = Service<TextureManager>.Get().CreateDrawListTexture(
                "WindowFadeOutTexture");
            this.fadeOutTexture.ResizeAndDrawWindow(beginName, Vector2.One);
            this.fadeOutWindowName = beginName;
            this.fadeOutTimer = FadeInOutTime;
        }

        if (printWindow)
        {
            var tex = Service<TextureManager>.Get().CreateDrawListTexture(
                Loc.Localize("WindowSystemContextActionPrintWindow", "Print window"));
            tex.ResizeAndDrawWindow(beginName, Vector2.One);
            _ = Service<DevTextureSaveMenu>.Get().ShowTextureSaveMenuAsync(
                this.WindowName,
                this.WindowName,
                Task.FromResult<IDalamudTextureWrap>(tex));
        }

        if (isErrorStylePushed)
        {
            Style.StyleModelV1.DalamudStandard.Pop();
        }
        else if (preDrawCompleted)
        {
            var postDrawStyleDepths = this.CaptureStyleStackDepths();
            try
            {
                this.PostDraw();
            }
            catch (Exception ex)
            {
                // Unwind what PostDraw() pushed before throwing, then undo the push the default
                // PreDraw() made if PostDraw() did not get as far as popping it itself.
                WindowStackRecovery.RecoverTo(outerStacks, unwindWindowAtPoint: false);
                this.RestoreStyleStackDepths(postDrawStyleDepths);
                this.UndoInternalAlphaPush();
                this.SetError(ex, nameof(this.PostDraw));
            }
        }

        this.PostHandlePreset(persistence);

        if (hasNamespace)
            ImGui.PopID();
    }

    private unsafe void ApplyConditionals()
    {
        if (this.Position.HasValue)
        {
            var pos = this.Position.Value;

            if (this.ForceMainWindow)
                pos += ImGuiHelpers.MainViewport.Pos;

            ImGui.SetNextWindowPos(pos, this.PositionCondition);
        }

        if (this.Size.HasValue)
        {
            ImGui.SetNextWindowSize(this.Size.Value * ImGuiHelpers.GlobalScale, this.SizeCondition);
        }

        if (this.Collapsed.HasValue)
        {
            ImGui.SetNextWindowCollapsed(this.Collapsed.Value, this.CollapsedCondition);
        }

        if (this.SizeConstraints.HasValue)
        {
            ImGui.SetNextWindowSizeConstraints(this.SizeConstraints.Value.MinimumSize * ImGuiHelpers.GlobalScale, this.SizeConstraints.Value.MaximumSize * ImGuiHelpers.GlobalScale);
        }

        var maxBgAlpha = this.internalAlpha ?? this.BgAlpha;
        var fadeInAlpha = this.fadeInTimer / FadeInOutTime;
        if (fadeInAlpha < 1f)
        {
            maxBgAlpha = maxBgAlpha.HasValue ?
                             Math.Clamp(maxBgAlpha.Value * fadeInAlpha, 0f, 1f) :
                             (*ImGui.GetStyleColorVec4(ImGuiCol.WindowBg)).W * fadeInAlpha;
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * fadeInAlpha);
            this.pushedFadeInAlpha = true;
        }

        if (maxBgAlpha.HasValue)
        {
            ImGui.SetNextWindowBgAlpha(maxBgAlpha.Value);
        }
    }

    private void PreHandlePreset(WindowSystemPersistence? persistence)
    {
        if (persistence == null || this.hasInitializedFromPreset)
            return;

        var id = ImGui.GetID(this.WindowName);
        this.presetWindow = persistence.GetWindow(id);

        this.hasInitializedFromPreset = true;

        // Fresh preset - don't apply anything
        if (this.presetWindow == null)
        {
            this.presetWindow = new PresetModel.PresetWindow();
            this.presetDirty = true;
            return;
        }

        this.internalIsPinned = this.presetWindow.IsPinned;
        this.internalIsClickthrough = this.presetWindow.IsClickThrough;
        this.internalAlpha = this.presetWindow.Alpha;
    }

    private void PostHandlePreset(WindowSystemPersistence? persistence)
    {
        if (persistence == null)
            return;

        Debug.Assert(this.presetWindow != null, "this.presetWindow != null");

        if (this.presetDirty)
        {
            this.presetWindow.IsPinned = this.internalIsPinned;
            this.presetWindow.IsClickThrough = this.internalIsClickthrough;
            this.presetWindow.Alpha = this.internalAlpha;

            var id = ImGui.GetID(this.WindowName);
            persistence.SaveWindow(id, this.presetWindow!);
            this.presetDirty = false;

            Log.Verbose("Saved preset for {WindowName}", this.WindowName);
        }
    }

    private unsafe void DrawTitleBarButtons()
    {
        var window = ImGuiP.GetCurrentWindow();
        var flags = window.Flags;
        var titleBarRect = window.TitleBarRect();
        ImGui.PushClipRect(ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize(), false);

        var style = ImGui.GetStyle();
        var fontSize = ImGui.GetFontSize();
        var drawList = ImGui.GetWindowDrawList();

        var padR = 0f;
        var buttonSize = ImGui.GetFontSize();

        var numNativeButtons = 0;
        if (this.CanShowCloseButton)
            numNativeButtons++;

        if ((flags & ImGuiWindowFlags.NoCollapse) != ImGuiWindowFlags.NoCollapse && style.WindowMenuButtonPosition == ImGuiDir.Right)
            numNativeButtons++;

        // If there are no native buttons, pad from the right to make some space
        if (numNativeButtons == 0)
            padR += style.FramePadding.X;

        // Pad to the left, to get out of the way of the native buttons
        padR += numNativeButtons * (buttonSize + style.ItemInnerSpacing.X);

        Vector2 GetCenter(ImRect rect) => new((rect.Min.X + rect.Max.X) * 0.5f, (rect.Min.Y + rect.Max.Y) * 0.5f);

        var numButtons = 0;
        bool DrawButton(TitleBarButton button, Vector2 pos)
        {
            var id = ImGui.GetID($"###CustomTbButton{numButtons}");
            numButtons++;

            var max = pos + new Vector2(fontSize, fontSize);
            ImRect bb = new(pos, max);
            var isClipped = !ImGuiP.ItemAdd(bb, id, null, 0);
            bool hovered, held, pressed;

            if (this.internalIsClickthrough)
            {
                // ButtonBehavior does not function if the window is clickthrough, so we have to do it ourselves
                var pad = ImGui.GetStyle().TouchExtraPadding;
                var rect = new ImRect(pos - pad, max + pad);
                hovered = rect.Contains(ImGui.GetMousePos());

                // Temporarily enable inputs
                // This will be reset on next frame, and then enabled again if it is still being hovered
                if (hovered && ImGui.GetWindowViewport().ID != ImGui.GetMainViewport().ID)
                    ImGui.GetWindowViewport().Flags &= ~ImGuiViewportFlags.NoInputs;

                // We can't use ImGui native functions here, because they don't work with clickthrough
                pressed = held = hovered && (GetKeyState(VK.VK_LBUTTON) & 0x8000) != 0;
            }
            else
            {
                pressed = ImGuiP.ButtonBehavior(bb, id, &hovered, &held, ImGuiButtonFlags.None);
            }

            if (isClipped)
                return pressed;

            // Render
            var bgCol = ImGui.GetColorU32((held && hovered) ? ImGuiCol.ButtonActive : hovered ? ImGuiCol.ButtonHovered : ImGuiCol.Button);
            var textCol = ImGui.GetColorU32(ImGuiCol.Text);
            if (hovered || held)
                drawList.AddCircleFilled(GetCenter(bb) + new Vector2(0.0f, -0.5f), (fontSize * 0.5f) + 1.0f, bgCol);

            var offset = button.IconOffset * ImGuiHelpers.GlobalScale;
            var iconChar = button.Icon.ToIconChar();
            drawList.AddText(InterfaceManager.IconFont, (float)(fontSize * 0.8), new Vector2(bb.Min.X + offset.X, bb.Min.Y + offset.Y), textCol, new ReadOnlySpan<char>(in iconChar));

            if (hovered)
            {
                var showTooltip = button.ShowTooltip;
                if (showTooltip != null)
                {
                    try
                    {
                        showTooltip();
                    }
                    catch (Exception ex)
                    {
                        this.SetError(ex, nameof(TitleBarButton.ShowTooltip));
                    }
                }
            }

            // Switch to moving the window after mouse is moved beyond the initial drag threshold
            if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left) && !this.internalIsClickthrough)
                ImGuiP.StartMouseMovingWindow(window);

            return pressed;
        }

        foreach (var button in this.allButtons)
        {
            if (this.internalIsClickthrough && !button.AvailableClickthrough)
                continue;

            Vector2 position = new(titleBarRect.Max.X - padR - buttonSize, titleBarRect.Min.Y + style.FramePadding.Y);
            padR += buttonSize + style.ItemInnerSpacing.X;

            if (DrawButton(button, position))
            {
                var click = button.Click;
                if (click != null)
                {
                    try
                    {
                        click(ImGuiMouseButton.Left);
                    }
                    catch (Exception ex)
                    {
                        this.SetError(ex, nameof(TitleBarButton.Click));
                    }
                }
            }
        }

        ImGui.PopClipRect();
    }

    private void DrawFakeFadeOutWindow()
    {
        // Draw a fake window to fade out, so that the fade out texture stays in the right place in the
        // focus order
        ImGui.SetNextWindowPos(this.fadeOutOrigin);
        ImGui.SetNextWindowSize(this.fadeOutSize);

        using var style = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        style.Push(ImGuiStyleVar.WindowBorderSize, 0);
        style.Push(ImGuiStyleVar.FrameBorderSize, 0);

        var flags = ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoNav |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoMouseInputs |
                    ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground;

        // Begin replaces the window's flags; without this, a window that is never saved (the error panel, or one created
        // with NoSavedSettings) gets an imgui.ini entry from its fade-out.
        var fadeName = this.fadeOutWindowName ?? this.WindowName;
        if (fadeName != this.WindowName || (this.Flags & ImGuiWindowFlags.NoSavedSettings) != 0)
            flags |= ImGuiWindowFlags.NoSavedSettings;

        if (ImGui.Begin(fadeName, flags))
        {
            var dl = ImGui.GetWindowDrawList();
            dl.AddImage(
                this.fadeOutTexture!.Handle,
                this.fadeOutOrigin,
                this.fadeOutOrigin + this.fadeOutSize,
                Vector2.Zero,
                Vector2.One,
                ImGui.ColorConvertFloat4ToU32(new(1f, 1f, 1f, Math.Clamp(this.fadeOutTimer / FadeInOutTime, 0f, 1f))));
        }

        ImGui.End();
    }

    /// <summary>
    /// Put this window into the error state after one of its overridable methods threw, so that
    /// the window shows the error panel instead of the plugin's own content.
    /// </summary>
    /// <param name="ex">The exception that was thrown.</param>
    /// <param name="stage">Name of the overridable method that threw.</param>
    private void SetError(Exception ex, string stage)
    {
        var now = DateTime.UtcNow;

        // Overrides that keep being called while the window is already showing the error panel
        // (Update(), for example) would otherwise write one line per frame - only log again once
        // the window has left the error state, or after the suppression window has passed.
        if ((!this.hasError || now - this.lastErrorAt >= DrawErrorAutoRetrySuppressWindow)
            && !UnresolvedAddressLog.Instance.TryAbsorb(ex, AssertHandler.DrawingPlugin, $"window \"{this.WindowName}\" {stage}()"))
            Log.Error(ex, "Error during {Stage}(): {WindowName}", stage, this.WindowName);

        // Retry automatically once after a short delay; if this
        // window errored again shortly after a previous error,
        // stop auto-retrying and fall back to the manual button
        // so we never enter an endless error/retry loop.
        this.autoRetrySuppressed = now - this.lastErrorAt < DrawErrorAutoRetrySuppressWindow;
        this.lastErrorAt = now;
        this.hasError = true;
        this.lastError = ex;
    }

    /// <summary>
    /// Leave the error state, so that the window draws its own content again.
    /// </summary>
    private void ClearError()
    {
        this.hasError = false;
        this.lastError = null;
        this.drawConditionsFailed = false;
    }

    /// <summary>
    /// Read the current depth of ImGui's global style stacks, so that code which throws part-way
    /// through can be unwound back to the depth it started at.
    /// </summary>
    /// <returns>The current depths, or all -1 if there is no current ImGui context.</returns>
    private (int Color, int StyleVar, int Font) CaptureStyleStackDepths()
    {
        var context = ImGui.GetCurrentContext();
        if (context.IsNull)
            return (-1, -1, -1);

        return (context.ColorStack.Size, context.StyleVarStack.Size, context.FontStack.Size);
    }

    /// <summary>
    /// Pop everything that was pushed onto ImGui's global style stacks since
    /// <see cref="CaptureStyleStackDepths"/> was called. Never pops below the captured depth, so
    /// this cannot underflow. This mirrors what ImGui's own ErrorCheckEndWindowRecover() does,
    /// which is not enabled in this build.
    /// </summary>
    /// <param name="depths">Depths previously returned by <see cref="CaptureStyleStackDepths"/>.</param>
    private void RestoreStyleStackDepths((int Color, int StyleVar, int Font) depths)
    {
        if (depths.Color < 0)
            return;

        var context = ImGui.GetCurrentContext();
        if (context.IsNull)
            return;

        while (context.ColorStack.Size > depths.Color)
            ImGui.PopStyleColor();

        while (context.StyleVarStack.Size > depths.StyleVar)
            ImGui.PopStyleVar();

        while (context.FontStack.Size > depths.Font)
            ImGui.PopFont();
    }

    /// <summary>
    /// Undo the style var pushed by the default <see cref="PreDraw"/> implementation when the
    /// matching pop in <see cref="PostDraw"/> is not going to run because one of them threw.
    /// </summary>
    private void UndoInternalAlphaPush()
    {
        if (!this.didPushInternalAlpha)
            return;

        ImGui.PopStyleVar();
        this.didPushInternalAlpha = false;
    }

    private void DrawErrorMessage()
    {
        // First error in a while: retry automatically after a short delay
        // instead of blocking the window behind the manual button. Repeated
        // errors keep the manual UI (autoRetrySuppressed set at catch time).
        if (!this.autoRetrySuppressed)
        {
            if (DateTime.UtcNow - this.lastErrorAt >= DrawErrorAutoRetryDelay)
            {
                this.ClearError();
                return;
            }

            ImGui.TextColoredWrapped(ImGuiColors.DalamudRed, Loc.Localize("WindowSystemErrorOccurred", "An error occurred while rendering this window. Please contact the developer for details."));
            ImGui.TextColoredWrapped(ImGuiColors.DalamudGrey, Loc.Localize("WindowSystemErrorAutoRetry", "將自動重試…"));
            return;
        }

        // TODO: Once window systems are services, offer to reload the plugin
        ImGui.TextColoredWrapped(ImGuiColors.DalamudRed, Loc.Localize("WindowSystemErrorOccurred", "An error occurred while rendering this window. Please contact the developer for details."));

        ImGuiHelpers.ScaledDummy(5);

        if (ImGui.Button(Loc.Localize("WindowSystemErrorRecoverButton", "Attempt to retry")))
        {
            this.ClearError();
        }

        ImGui.SameLine();

        if (ImGui.Button(Loc.Localize("WindowSystemErrorClose", "Close Window")))
        {
            this.IsOpen = false;
            this.ClearError();
        }

        ImGuiHelpers.ScaledDummy(10);

        if (this.lastError != null)
        {
            using var child = ImRaii.Child("##ErrorDetails", new Vector2(0, 200 * ImGuiHelpers.GlobalScale), true);
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            {
                ImGui.TextWrapped(Loc.Localize("WindowSystemErrorDetails", "Error Details:"));
                ImGui.Separator();
                ImGui.TextWrapped(this.lastError.ToString());
            }

            var childWindowSize = ImGui.GetWindowSize();
            var copyText = Loc.Localize("WindowSystemErrorCopy", "Copy");
            var buttonWidth = ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.Copy, copyText);
            ImGui.SetCursorPos(new Vector2(childWindowSize.X - buttonWidth - ImGui.GetStyle().FramePadding.X,
                                           ImGui.GetStyle().FramePadding.Y));
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Copy, copyText))
            {
                ImGui.SetClipboardText(this.lastError.ToString());
            }
        }
    }

    /// <summary>
    /// Structure detailing the size constraints of a window.
    /// </summary>
    public struct WindowSizeConstraints
    {
        private Vector2 internalMaxSize = new(float.MaxValue);

        /// <summary>
        /// Initializes a new instance of the <see cref="WindowSizeConstraints"/> struct.
        /// </summary>
        public WindowSizeConstraints()
        {
        }

        /// <summary>
        /// Gets or sets the minimum size of the window.
        /// </summary>
        public Vector2 MinimumSize { get; set; } = new(0);

        /// <summary>
        /// Gets or sets the maximum size of the window.
        /// </summary>
        public Vector2 MaximumSize
        {
            get => this.GetSafeMaxSize();
            set => this.internalMaxSize = value;
        }

        private Vector2 GetSafeMaxSize()
        {
            var currentMin = this.MinimumSize;

            if (this.internalMaxSize.X < currentMin.X || this.internalMaxSize.Y < currentMin.Y)
                return new Vector2(float.MaxValue);

            return this.internalMaxSize;
        }
    }

    /// <summary>
    /// Structure describing a title bar button.
    /// </summary>
    public class TitleBarButton
    {
        /// <summary>
        /// Gets or sets the icon of the button.
        /// </summary>
        public FontAwesomeIcon Icon { get; set; }

        /// <summary>
        /// Gets or sets a vector by which the position of the icon within the button shall be offset.
        /// Automatically scaled by the global font scale for you.
        /// </summary>
        public Vector2 IconOffset { get; set; }

        /// <summary>
        /// Gets or sets an action that is called when a tooltip shall be drawn.
        /// May be null if no tooltip shall be drawn.
        /// </summary>
        public Action? ShowTooltip { get; set; }

        /// <summary>
        /// Gets or sets an action that is called when the button is clicked.
        /// </summary>
        public Action<ImGuiMouseButton>? Click { get; set; }

        /// <summary>
        /// Gets or sets the priority the button shall be shown in.
        /// Lower = closer to ImGui default buttons.
        /// </summary>
        public int Priority { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the button shall be clickable
        /// when the respective window is set to clickthrough.
        /// </summary>
        public bool AvailableClickthrough { get; set; }
    }
}
