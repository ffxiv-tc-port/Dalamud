using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Loader;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Plugin.Internal.Loader;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Utility.Internal;

using Serilog;

namespace Dalamud.Plugin.Internal;

/// <summary>
/// Service responsible for notifying the user when a plugin is creating errors.
/// </summary>
[ServiceManager.ScopedService]
internal class PluginErrorHandler : IServiceType
{
    private readonly LocalPlugin plugin;
    private readonly NotificationManager notificationManager;
    private readonly DalamudInterface di;

    private readonly Dictionary<Type, Delegate> invokerCache = new();

    // Per plugin: a handler that throws every frame would otherwise write one full stack per frame.
    private readonly RepeatedExceptionLog repeats = new(TimeSpan.FromMinutes(1), 128);
    private readonly Action<string, long, long> reportRepeats;

    private DateTime lastErrorTime = DateTime.MinValue;
    private IActiveNotification? activeNotification;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginErrorHandler"/> class.
    /// </summary>
    /// <param name="plugin">The plugin we are notifying for.</param>
    /// <param name="notificationManager">The notification manager.</param>
    /// <param name="di">The dalamud interface class.</param>
    [ServiceManager.ServiceConstructor]
    public PluginErrorHandler(LocalPlugin plugin, NotificationManager notificationManager, DalamudInterface di)
    {
        this.plugin = plugin;
        this.notificationManager = notificationManager;
        this.di = di;
        this.reportRepeats = this.ReportRepeats;
    }

    /// <summary>
    /// Invoke the specified delegate and catch any exceptions that occur.
    /// Writes an error message to the log if an exception occurs and shows
    /// a notification if the plugin is a dev plugin and the user has enabled error notifications.
    /// </summary>
    /// <param name="eventHandler">The delegate to invoke.</param>
    /// <param name="hint">A hint to show about the origin of the exception if an error occurs.</param>
    /// <param name="args">Arguments to the event handler.</param>
    /// <typeparam name="TDelegate">The type of the delegate.</typeparam>
    /// <returns>Whether invocation was successful/did not throw an exception.</returns>
    public bool InvokeAndCatch<TDelegate>(
        TDelegate? eventHandler,
        string hint,
        params object[] args)
        where TDelegate : Delegate
    {
        if (eventHandler == null)
            return true;

        this.repeats.FlushIfDue(RepeatedExceptionLog.NowMs, this.reportRepeats);

        try
        {
            var invoker = this.GetInvoker<TDelegate>();
            invoker(eventHandler, args);
            return true;
        }
        catch (Exception ex)
        {
            if (!UnresolvedAddressLog.Instance.TryAbsorb(ex, this.plugin.InternalName, hint)
                && this.repeats.Record(RepeatKey(hint, ex), RepeatedExceptionLog.NowMs))
            {
                Log.Error(ex, $"[{this.plugin.InternalName}] Exception in event handler {{EventHandlerName}}", hint);
            }

            this.NotifyError();
            return false;
        }
    }

    /// <summary>
    /// Show a notification, if the plugin is a dev plugin and the user has enabled error notifications.
    /// This function has a cooldown built-in.
    /// </summary>
    public void NotifyError()
    {
        if (this.plugin is not LocalDevPlugin devPlugin)
            return;

        if (!devPlugin.NotifyForErrors)
            return;

        // If the notification is already active, we don't need to show it again.
        if (this.activeNotification is { DismissReason: null })
            return;

        var now = DateTime.UtcNow;
        if (now - this.lastErrorTime < TimeSpan.FromMinutes(2))
            return;

        this.lastErrorTime = now;

        var creatingErrorsText = $"{devPlugin.Name} 正在輸出錯誤日誌";
        var notification = new Notification()
        {
            Title = creatingErrorsText,
            Icon = INotificationIcon.From(FontAwesomeIcon.Bolt),
            Type = NotificationType.Error,
            InitialDuration = TimeSpan.FromSeconds(15),
            MinimizedText = creatingErrorsText,
            Content = $"插件 '{devPlugin.Name}' 正在輸出錯誤日誌。點擊 '顯示控制台' 按鈕查看詳情\n\n" +
                      $"顯示本消息是因為 '{devPlugin.Name}' 為本地插件",
            RespectUiHidden = false,
        };

        this.activeNotification = this.notificationManager.AddNotification(notification);
        this.activeNotification.DrawActions += _ =>
        {
            if (ImGui.Button("顯示控制台"))
            {
                this.di.OpenLogWindow(this.plugin.InternalName);
                this.activeNotification.DismissNow();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("顯示此插件的控制台");
            }

            ImGui.SameLine();

            if (ImGui.Button("停用錯誤通知"))
            {
                devPlugin.NotifyForErrors = false;
                this.activeNotification.DismissNow();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("停用此插件的錯誤通知");
            }
        };
    }

    private static string RepeatKey(string hint, Exception ex)
    {
        var site = ThrowSite(ex);
        return $"{hint} | {ex.GetType().FullName} at {site?.DeclaringType?.FullName}.{site?.Name}";
    }

    // Where in the plugin the exception came from, which tells apart the subscribers of one event and different bugs.
    // TargetSite alone is not enough: the BCL throws a missing key, a bad index or a modified collection from a shared
    // ThrowHelper, so those are traced back to the first frame in plugin code (or, failing that, outside the framework).
    private static MethodBase? ThrowSite(Exception ex)
    {
        var site = ex.TargetSite;
        if (site?.DeclaringType is { } type && !IsFrameworkAssembly(type.Assembly))
            return site;

        MethodBase? firstOutsideFramework = null;
        foreach (var frame in new StackTrace(ex, false).GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType is not { } declaring)
                continue;

            if (AssemblyLoadContext.GetLoadContext(declaring.Assembly) is ManagedLoadContext)
                return method;

            if (firstOutsideFramework == null && !IsFrameworkAssembly(declaring.Assembly))
                firstOutsideFramework = method;
        }

        return firstOutsideFramework ?? site;
    }

    private static bool IsFrameworkAssembly(Assembly assembly) =>
        assembly.FullName is { } name &&
        (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("System,", StringComparison.Ordinal) ||
         name.StartsWith("Microsoft.", StringComparison.Ordinal) || name.StartsWith("mscorlib,", StringComparison.Ordinal));

    private static Action<TDelegate, object[]> CreateInvoker<TDelegate>() where TDelegate : Delegate
    {
        var delegateType = typeof(TDelegate);
        var method = delegateType.GetMethod("Invoke");
        if (method == null)
            throw new InvalidOperationException($"Delegate {delegateType} does not have an Invoke method.");

        var parameters = method.GetParameters();

        // Create parameters for the lambda
        var delegateParam = Expression.Parameter(delegateType, "d");
        var argsParam = Expression.Parameter(typeof(object[]), "args");

        // Create expressions to convert array elements to parameter types
        var callArgs = new Expression[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var paramType = parameters[i].ParameterType;
            var arrayAccess = Expression.ArrayIndex(argsParam, Expression.Constant(i));
            callArgs[i] = Expression.Convert(arrayAccess, paramType);
        }

        // Create the delegate invocation expression
        var callExpr = Expression.Call(delegateParam, method, callArgs);

        // If return type is not void, discard the result
        Expression bodyExpr;
        if (method.ReturnType != typeof(void))
        {
            // Create a block that executes the call and then returns void
            bodyExpr = Expression.Block(
                Expression.Call(delegateParam, method, callArgs),
                Expression.Empty());
        }
        else
        {
            bodyExpr = callExpr;
        }

        // Compile and return the lambda
        var lambda = Expression.Lambda<Action<TDelegate, object[]>>(
            bodyExpr, delegateParam, argsParam);
        return lambda.Compile();
    }

    private void ReportRepeats(string key, long count, long spanMs)
    {
        Log.Error(
            "[{Plugin:l}] Exception in event handler happened {Count} more times in the last {Seconds:0} s (only the first one is logged in full): {Key:l}",
            this.plugin.InternalName,
            count,
            spanMs / 1000.0,
            key);
    }

    private Action<TDelegate, object[]> GetInvoker<TDelegate>() where TDelegate : Delegate
    {
        var delegateType = typeof(TDelegate);

        if (!this.invokerCache.TryGetValue(delegateType, out var cachedInvoker))
        {
            cachedInvoker = CreateInvoker<TDelegate>();
            this.invokerCache[delegateType] = cachedInvoker;
        }

        return (Action<TDelegate, object[]>)cachedInvoker;
    }
}
