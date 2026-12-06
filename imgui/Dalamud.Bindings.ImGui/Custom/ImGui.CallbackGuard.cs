using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Dalamud")]

namespace Dalamud.Bindings.ImGui;

public static unsafe partial class ImGui
{
    /// <summary>
    /// Gets or sets where exceptions thrown by managed callbacks that native ImGui calls back into
    /// (input text callbacks, list box / combo item getters, plot value getters) are reported.
    /// </summary>
    /// <remarks>
    /// An exception cannot unwind through native ImGui (it would end the process), so every such callback
    /// catches everything and returns a neutral value instead. With no handler set the exception is dropped.
    /// A throwing handler is dropped too.
    /// </remarks>
    internal static Action<Exception, Delegate?>? CallbackExceptionHandler { get; set; }

    private static void ReportCallbackException(Exception ex, Delegate? callback)
    {
        try
        {
            CallbackExceptionHandler?.Invoke(ex, callback);
        }
        catch
        {
            // Nothing can be done here without unwinding into native code.
        }
    }
}
