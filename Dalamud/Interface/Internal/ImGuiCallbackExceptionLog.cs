using System.Runtime.Loader;

using Dalamud.Bindings.ImGui;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Internal.Loader;
using Dalamud.Utility.Internal;

namespace Dalamud.Interface.Internal;

/// <summary>
/// Logs exceptions that plugin callbacks threw into native ImGui (input text callbacks, list/combo item getters,
/// plot value getters). The bindings already caught them and returned a neutral value; this only decides what is logged.
/// </summary>
/// <remarks>
/// The first failure per callback method and exception type is logged in full, repeats once a minute as a count.
/// The handler runs on whichever thread called ImGui and never throws.
/// </remarks>
internal static class ImGuiCallbackExceptionLog
{
    private const int Capacity = 256;

    private static readonly ModuleLog Log = new("ImGuiCallback");
    private static readonly RepeatedExceptionLog Repeats = new(TimeSpan.FromMinutes(1), Capacity);
    private static readonly Action<string, long, long> ReportRepeatsAction = ReportRepeats;

    /// <summary>Starts receiving callback exceptions from the ImGui bindings.</summary>
    internal static void Install() => ImGui.CallbackExceptionHandler = OnCallbackException;

    /// <summary>Stops receiving callback exceptions.</summary>
    internal static void Uninstall() => ImGui.CallbackExceptionHandler = null;

    /// <summary>Writes the "happened N more times" lines that are due. Call once per frame.</summary>
    internal static void FlushIfDue()
    {
        try
        {
            Repeats.FlushIfDue(RepeatedExceptionLog.NowMs, ReportRepeatsAction);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not write the repeated ImGui callback exception summary");
        }
    }

    private static void OnCallbackException(Exception ex, Delegate? callback)
    {
        var method = callback?.Method;
        var site = method == null ? "(unknown callback)" : $"{method.DeclaringType?.FullName}.{method.Name}";
        var owner = method?.DeclaringType is { } type
                        ? AssemblyLoadContext.GetLoadContext(type.Assembly) is ManagedLoadContext context
                              ? context.Name
                              : type.Assembly.GetName().Name
                        : null;
        var key = $"{owner}|{site}|{ex.GetType().FullName}";

        if (Repeats.Record(key, RepeatedExceptionLog.NowMs))
        {
            Log.Error(
                ex,
                "[{Owner}] ImGui callback {Callback} threw; ImGui got a neutral value instead (repeats are counted once a minute)",
                owner ?? "unknown",
                site);
        }
    }

    private static void ReportRepeats(string key, long count, long spanMs)
    {
        Log.Error(
            "ImGui callback exception {Key} happened {Count} more times in the last {Seconds:0} s",
            key,
            count,
            spanMs / 1000.0);
    }
}
