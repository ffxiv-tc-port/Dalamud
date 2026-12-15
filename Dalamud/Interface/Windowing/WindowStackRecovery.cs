using Dalamud.Bindings.ImGui;
using Dalamud.Logging.Internal;

namespace Dalamud.Interface.Windowing;

/// <summary>
/// Unwinds what a window's content left open when it threw part-way through (child windows, popups, tables, tab bars,
/// tree nodes, groups, IDs, disabled sections, item flags, colors, style vars, fonts, focus scopes), so that the rest
/// of the frame - other windows and other plugins - does not inherit it.
/// </summary>
/// <remarks>
/// Exception paths only. Follows ImGui's own ErrorCheckEndWindowRecover / ErrorCheckEndFrameRecover (fonts added),
/// except that a step that could pop a stack below its bottom, or that makes no progress, is skipped instead of
/// repeated: whatever is left stays for ImGui's end-of-frame handling rather than being looped on.
/// Never touches the window at or below the recovery point's depth other than as described on <see cref="RecoverTo"/>.
/// </remarks>
internal static unsafe class WindowStackRecovery
{
    private const int MaxSteps = 256;

    private static readonly ModuleLog Log = new("WindowStackRecovery");

    /// <summary>
    /// Records how deep the window and tab bar stacks are right now.
    /// </summary>
    /// <returns>The recovery point; <see cref="Point.IsValid"/> is false without an ImGui context.</returns>
    internal static Point Capture()
    {
        var g = ImGui.GetCurrentContext().Handle;
        return g == null ? default : new Point(g->CurrentWindowStack.Size, g->CurrentTabBarStack.Size);
    }

    /// <summary>
    /// Closes every window opened above <paramref name="point"/> (EndChild for child windows, End otherwise), after
    /// unwinding what each one left open. With <paramref name="unwindWindowAtPoint"/> the window that was current at
    /// <paramref name="point"/> is unwound too, but stays open.
    /// </summary>
    /// <param name="point">Where to unwind to, from <see cref="Capture"/>.</param>
    /// <param name="unwindWindowAtPoint">Whether to unwind the window at the recovery point as well.</param>
    /// <returns>How many windows were closed.</returns>
    /// <remarks>Called from catch blocks, so it never throws; a failure is logged and the rest is left as it is.</remarks>
    internal static int RecoverTo(Point point, bool unwindWindowAtPoint)
    {
        try
        {
            return RecoverToCore(point, unwindWindowAtPoint);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not unwind ImGui state left open by a window that threw");
            return 0;
        }
    }

    private static int RecoverToCore(Point point, bool unwindWindowAtPoint)
    {
        var g = ImGui.GetCurrentContext().Handle;
        if (g == null || !point.IsValid)
            return 0;

        var closed = 0;
        for (var step = 0; step < MaxSteps; step++)
        {
            var size = g->CurrentWindowStack.Size;
            if (size <= point.WindowDepth)
                break;

            UnwindCurrentWindow(g, point);

            // Ending a scrolling table also closes its inner child window.
            if (g->CurrentWindowStack.Size != size)
                continue;

            var window = g->CurrentWindow;
            if (window == null)
                break;

            // A docked window carries ChildWindow too but was opened with Begin.
            if ((window->Flags & (ImGuiWindowFlags.ChildWindow | ImGuiWindowFlags.Popup)) == ImGuiWindowFlags.ChildWindow && window->DockNode == null)
                ImGui.EndChild();
            else
                ImGui.End();

            if (g->CurrentWindowStack.Size >= size)
                break;

            closed++;
        }

        if (unwindWindowAtPoint && g->CurrentWindowStack.Size == point.WindowDepth)
            UnwindCurrentWindow(g, point);

        return closed;
    }

    private static void UnwindCurrentWindow(ImGuiContext* g, Point point)
    {
        var window = g->CurrentWindow;
        var stackIndex = g->CurrentWindowStack.Size - 1;
        if (window == null || stackIndex < 0)
            return;

        var sizes = g->CurrentWindowStack[stackIndex].StackSizesOnBegin;
        var wasDisabled = (g->CurrentItemFlags & ImGuiItemFlags.Disabled) != 0;

        // EndTable expects the table's own ID on top of its inner window's ID stack and pops it: pop what was pushed
        // above it, and if it is gone, push it back rather than let EndTable pop the window's root ID.
        for (var i = 0; i < MaxSteps; i++)
        {
            var table = g->CurrentTable;
            if (table == null || table->InnerWindow != window)
                break;

            // A tab bar opened inside the table is ended rather than having its ID popped, so it does not stay current.
            var tableId = table->ID + (uint)table->InstanceCurrent;
            for (var j = 0; j < MaxSteps && window->IDStack.Size > 1 && window->IDStack[window->IDStack.Size - 1] != tableId; j++)
            {
                var bar = g->CurrentTabBar;
                if (bar != null && bar->ID == window->IDStack[window->IDStack.Size - 1] && g->CurrentTabBarStack.Size > point.TabBarDepth && window->SkipItems == 0)
                    ImGui.EndTabBar();
                else
                    ImGui.PopID();
            }

            if (window->IDStack.Size <= 1)
                ImGuiP.PushOverrideID(tableId);

            ImGui.EndTable();
            if (g->CurrentTable == table || g->CurrentWindow != window)
                return;
        }

        // EndTabBar pops an ID from the current window, and returns without doing anything while it skips items.
        for (var i = 0; i < MaxSteps; i++)
        {
            var before = g->CurrentTabBarStack.Size;
            if (before <= point.TabBarDepth || g->CurrentTabBar == null || window->SkipItems != 0 || window->IDStack.Size <= 1)
                break;

            ImGui.EndTabBar();
            if (g->CurrentTabBarStack.Size >= before)
                break;
        }

        for (var i = 0; i < MaxSteps && window->DC.TreeDepth > 0 && window->IDStack.Size > 1; i++)
            ImGui.TreePop();

        for (var i = 0; i < MaxSteps && g->GroupStack.Size > sizes.SizeOfGroupStack; i++)
        {
            if (g->GroupStack[g->GroupStack.Size - 1].WindowID != window->ID)
                break;
            ImGui.EndGroup();
        }

        for (var i = 0; i < MaxSteps && window->IDStack.Size > 1; i++)
            ImGui.PopID();

        for (var i = 0; i < MaxSteps && g->DisabledStackSize > sizes.SizeOfDisabledStack && g->ItemFlagsStack.Size > 1; i++)
            ImGui.EndDisabled();

        for (var i = 0; i < MaxSteps && g->ColorStack.Size > sizes.SizeOfColorStack; i++)
            ImGui.PopStyleColor();

        for (var i = 0; i < MaxSteps && g->ItemFlagsStack.Size > sizes.SizeOfItemFlagsStack && g->ItemFlagsStack.Size > 1; i++)
            ImGuiP.PopItemFlag();

        for (var i = 0; i < MaxSteps && g->StyleVarStack.Size > sizes.SizeOfStyleVarStack; i++)
            ImGui.PopStyleVar();

        for (var i = 0; i < MaxSteps && g->FontStack.Size > sizes.SizeOfFontStack; i++)
            ImGui.PopFont();

        for (var i = 0; i < MaxSteps && g->FocusScopeStack.Size > sizes.SizeOfFocusScopeStack; i++)
            ImGuiP.PopFocusScope();

        // EndDisabled puts the alpha back only if it is the call that leaves the disabled state; when an item flag pushed
        // inside the disabled section is popped last instead, nothing does, and every later window stays faded.
        if (wasDisabled && (g->CurrentItemFlags & ImGuiItemFlags.Disabled) == 0)
            g->Style.Alpha = g->DisabledAlphaBackup;
    }

    /// <summary>
    /// How deep ImGui's window and tab bar stacks were at some point.
    /// </summary>
    /// <param name="WindowDepth">Size of the window stack.</param>
    /// <param name="TabBarDepth">Size of the tab bar stack.</param>
    internal readonly record struct Point(int WindowDepth, int TabBarDepth)
    {
        /// <summary>Gets a value indicating whether this point was captured with an ImGui context.</summary>
        public bool IsValid => this.WindowDepth > 0;
    }
}
