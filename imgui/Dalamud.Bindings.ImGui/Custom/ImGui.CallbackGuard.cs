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
    /// up to BufSize bytes into Buf. A callback that threw has not grown the buffer: if BufSize was ImGui's own buffer
    /// size (larger than the text) the request is put back as it was, otherwise only the terminator is written.
    /// </remarks>
    private readonly struct InputTextCallbackSnapshot
    {
        private readonly byte* buf;
        private readonly int bufTextLen;
        private readonly int bufSize;

        private InputTextCallbackSnapshot(byte* buf, int bufTextLen, int bufSize)
        {
            this.buf = buf;
            this.bufTextLen = bufTextLen;
            this.bufSize = bufSize;
        }

        public static InputTextCallbackSnapshot Take(ImGuiInputTextCallbackData* data) =>
            data == null ? default : new(data->Buf, data->BufTextLen, data->BufSize);

        public void RestoreAfterThrow(ImGuiInputTextCallbackData* data)
        {
            if (data == null || (data->EventFlag & ImGuiInputTextFlags.CallbackResize) == 0)
                return;

            data->Buf = this.buf;
            if (this.bufSize > this.bufTextLen + 1)
            {
                data->BufTextLen = this.bufTextLen;
                data->BufSize = this.bufSize;
            }
            else
            {
                data->BufTextLen = 0;
                data->BufSize = 1;
            }
        }
    }
}
