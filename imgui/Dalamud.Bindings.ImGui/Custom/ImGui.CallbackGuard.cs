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

    /// <summary>
    /// What an input text callback was given, so that a callback that threw part-way through a resize request cannot
    /// make ImGui write past the end of the caller's buffer.
    /// </summary>
    /// <remarks>
    /// On a resize request ImGui sets BufSize to max(buffer size, text length + 1) before the call and, after it, copies
    /// min(BufTextLen + 1, BufSize) bytes into Buf. Only BufSize &gt; text length + 1 proves BufSize is the buffer's own
    /// size, so then the request is put back as it was; otherwise (including equality, which a too-small buffer also
    /// gives) BufSize 0 makes ImGui copy nothing and the buffer keeps what it held.
    /// </remarks>
    private readonly struct InputTextCallbackSnapshot
    {
        private readonly byte* buf;
        private readonly int bufTextLen;
        private readonly int bufSize;
        private readonly ImGuiInputTextFlags eventFlag;

        private InputTextCallbackSnapshot(byte* buf, int bufTextLen, int bufSize, ImGuiInputTextFlags eventFlag)
        {
            this.buf = buf;
            this.bufTextLen = bufTextLen;
            this.bufSize = bufSize;
            this.eventFlag = eventFlag;
        }

        public static InputTextCallbackSnapshot Take(ImGuiInputTextCallbackData* data) =>
            data == null ? default : new(data->Buf, data->BufTextLen, data->BufSize, data->EventFlag);

        public void RestoreAfterThrow(ImGuiInputTextCallbackData* data)
        {
            if (data == null || (this.eventFlag & ImGuiInputTextFlags.CallbackResize) == 0)
                return;

            // A callback that already swapped the buffer may have freed the old one: keep its pointer, copy nothing.
            if (data->Buf == this.buf && this.bufSize > this.bufTextLen + 1)
            {
                data->BufTextLen = this.bufTextLen;
                data->BufSize = this.bufSize;
            }
            else
            {
                if (data->Buf == null)
                    data->Buf = this.buf;
                data->BufTextLen = 0;
                data->BufSize = 0;
            }
        }
    }
}
