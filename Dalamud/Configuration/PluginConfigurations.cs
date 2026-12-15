using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

using CheapLoc;

using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Storage;
using Dalamud.Utility;
using Dalamud.Utility.Internal;

using Newtonsoft.Json;

namespace Dalamud.Configuration;

/// <summary>
/// Configuration to store settings for a dalamud plugin.
/// </summary>
[Api13ToDo("Make this a service. We need to be able to dispose it reliably to write configs asynchronously. Maybe also let people write files with vfs.")]
public sealed class PluginConfigurations
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly ModuleLog Log = new("PLUGINCFG");

    // Plugins whose reset config was already announced in this game session.
    private static readonly ConcurrentDictionary<string, byte> NoticedPlugins = new(StringComparer.Ordinal);

    private readonly DirectoryInfo configDirectory;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfigurations"/> class.
    /// </summary>
    /// <param name="storageFolder">Directory for storage of plugin configuration files.</param>
    public PluginConfigurations(string storageFolder)
    {
        this.configDirectory = new DirectoryInfo(storageFolder);
        this.configDirectory.Create();
    }

    /// <summary>
    /// Save/Load plugin configuration.
    /// NOTE: Save/Load are still using Type information for now,
    /// despite LoadForType superseding Load and not requiring or using it.
    /// It might be worth removing the Type info from Save, to strip it from all future saved configs,
    /// and then Load() can probably be removed entirely.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="pluginName">Plugin name.</param>
    /// <param name="workingPluginId">WorkingPluginId of the plugin.</param>
    public void Save(IPluginConfiguration config, string pluginName, Guid workingPluginId)
    {
        Service<ReliableFileStorage>.Get()
            .WriteAllBytesAsync(this.GetConfigFile(pluginName).FullName, SerializeConfigToUtf8(config), workingPluginId).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Load plugin configuration.
    /// </summary>
    /// <param name="pluginName">Plugin name.</param>
    /// <param name="workingPluginId">WorkingPluginID of the plugin.</param>
    /// <returns>Plugin configuration.</returns>
    public IPluginConfiguration? Load(string pluginName, Guid workingPluginId)
    {
        var path = this.GetConfigFile(pluginName);

        IPluginConfiguration? config = null;
        try
        {
            Service<ReliableFileStorage>.Get().ReadAllTextAsync(path.FullName, text =>
            {
                config = DeserializeConfig(text);
                if (config == null)
                    throw new Exception("Read config was null.");
            }, workingPluginId).GetAwaiter().GetResult();
        }
        catch (FileNotFoundException)
        {
            // ignored
        }
        catch (FileReadException ex) when (path.Exists && IsUnparsable(path))
        {
            if (!TryRecoverCorruptFile(pluginName, path, workingPluginId, ex, DeserializeConfig, out config))
                throw;
        }

        return config;
    }

    /// <summary>
    /// Delete the configuration file and folder for the specified plugin.
    /// This will throw an <see cref="IOException"/> if the plugin did not correctly close its handles.
    /// </summary>
    /// <param name="pluginName">The name of the plugin.</param>
    public void Delete(string pluginName)
    {
        var directory = this.GetDirectoryPath(pluginName);
        if (directory.Exists)
            directory.Delete(true);

        var file = this.GetConfigFile(pluginName);
        if (file.Exists)
            file.Delete();
    }

    /// <summary>
    /// Get plugin directory.
    /// </summary>
    /// <param name="pluginName">Plugin name.</param>
    /// <returns>Plugin directory path.</returns>
    public string GetDirectory(string pluginName)
    {
        try
        {
            var path = this.GetDirectoryPath(pluginName);
            if (!path.Exists)
            {
                path.Create();
            }

            return path.FullName;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Load Plugin configuration. Parameterized deserialization.
    /// Currently this is called via reflection from DalamudPluginInterface.GetPluginConfig().
    /// Eventually there may be an additional pluginInterface method that can call this directly
    /// without reflection - for now this is in support of the existing plugin api.
    /// </summary>
    /// <param name="pluginName">Plugin Name.</param>
    /// <typeparam name="T">Configuration Type.</typeparam>
    /// <returns>Plugin Configuration.</returns>
    public T LoadForType<T>(string pluginName) where T : IPluginConfiguration
        => this.LoadForTypeCore<T>(pluginName, null);

    /// <summary>
    /// Get FileInfo to plugin config file.
    /// </summary>
    /// <param name="pluginName">InternalName of the plugin.</param>
    /// <returns>FileInfo of the config file.</returns>
    public FileInfo GetConfigFile(string pluginName) => new(Path.Combine(this.configDirectory.FullName, $"{pluginName}.json"));

    /// <summary>
    /// Serializes a plugin configuration object.
    /// </summary>
    /// <param name="config">The configuration object.</param>
    /// <returns>A string representing the serialized configuration object.</returns>
    internal static string SerializeConfig(object? config)
    {
        return JsonConvert.SerializeObject(config, Formatting.Indented, new JsonSerializerSettings
        {
            TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
            TypeNameHandling = TypeNameHandling.Objects,
        });
    }

    /// <summary>
    /// Serializes a plugin configuration object straight to UTF-8 (no BOM).
    /// </summary>
    /// <param name="config">The configuration object.</param>
    /// <returns>The same bytes as <c>Encoding.UTF8.GetBytes(SerializeConfig(config))</c>.</returns>
    internal static byte[] SerializeConfigToUtf8(object? config)
    {
        var serializer = JsonSerializer.CreateDefault(new JsonSerializerSettings
        {
            TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
            TypeNameHandling = TypeNameHandling.Objects,
        });
        serializer.Formatting = Formatting.Indented;

        // Mirrors JsonConvert.SerializeObject; the writer's NewLine (Environment.NewLine) is all it takes from the TextWriter.
        using var buffer = new PooledChunkWriteStream();
        using (var jsonWriter = new JsonTextWriter(new StreamWriter(buffer, Utf8NoBom, 1024, leaveOpen: true)))
        {
            jsonWriter.Formatting = serializer.Formatting;
            serializer.Serialize(jsonWriter, config, null);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Deserializes a plugin configuration from a string.
    /// </summary>
    /// <param name="data">The serialized configuration.</param>
    /// <returns>The configuration object, or null.</returns>
    internal static IPluginConfiguration? DeserializeConfig(string data)
    {
        return JsonConvert.DeserializeObject<IPluginConfiguration>(
            data,
            new JsonSerializerSettings
            {
                TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
                TypeNameHandling = TypeNameHandling.Objects,
            });
    }

    /// <summary>
    /// Like <see cref="LoadForType{T}(string)"/>, but a config file that cannot be parsed is restored from the plugin's
    /// copy in the <see cref="ReliableFileStorage"/> backup when that copy can be parsed.
    /// Called via reflection from DalamudPluginInterface.GetPluginConfig().
    /// </summary>
    /// <param name="pluginName">Plugin Name.</param>
    /// <param name="workingPluginId">WorkingPluginId the plugin saves its config under.</param>
    /// <typeparam name="T">Configuration Type.</typeparam>
    /// <returns>Plugin Configuration.</returns>
    internal T LoadForTypeWithBackup<T>(string pluginName, Guid workingPluginId) where T : IPluginConfiguration
        => this.LoadForTypeCore<T>(pluginName, workingPluginId);

    private static JsonSerializerSettings CreateLoadSettings() => new()
    {
        Converters =
        [
            DalamudAssemblyTypeNameForcingJsonConverter.Instance,
        ],
    };

    /// <summary>
    /// Handles a config file that cannot be parsed. If the plugin's backup copy parses, the file is copied to
    /// <c>&lt;name&gt;.corrupt-&lt;local time&gt;</c> and the backup is written over it; otherwise the file is renamed to that
    /// name, an unusable backup copy is kept as <c>&lt;name&gt;.backup-&lt;local time&gt;</c> (the plugin's next save would
    /// overwrite it), and the plugin loads without a config. Logs, and tells the user once per plugin.
    /// </summary>
    /// <remarks>
    /// Nothing is touched when the backup exists but cannot be read, or when the file cannot be kept: the load fails as
    /// before, because a plugin given no config saves its defaults over the only good copy.
    /// </remarks>
    /// <param name="pluginName">InternalName of the plugin.</param>
    /// <param name="path">The config file.</param>
    /// <param name="backupContainer">Container of the plugin's backup copy, or null to not use the backup.</param>
    /// <param name="cause">Why it could not be parsed.</param>
    /// <param name="parseBackup">Parses the backup copy's text the same way the file is parsed.</param>
    /// <param name="result">The restored config, or default.</param>
    /// <typeparam name="T">Configuration Type.</typeparam>
    /// <returns>Whether the file was set aside; if not, the caller must fail the load as before.</returns>
    private static bool TryRecoverCorruptFile<T>(
        string pluginName, FileInfo path, Guid? backupContainer, Exception cause, Func<string, T> parseBackup, out T result)
    {
        result = default!;
        byte[]? backup = null;
        if (backupContainer is { } container && !TryReadBackup(path, container, pluginName, out backup))
            return false;

        var restored = false;
        if (backup != null)
        {
            try
            {
                result = parseBackup(DecodeText(backup));
                restored = result != null;
            }
            catch (JsonException ex)
            {
                Log.Warning(ex, "The backup copy of config file {File} of plugin {Plugin} cannot be used either", path.Name, pluginName);
            }
        }

        // When restoring, the damaged file stays until the backup replaces it, so a failed write leaves it to be
        // restored again on the next load instead of leaving no file (which loads defaults without asking the backup).
        var setAside = TrySetAside(path, pluginName, cause, copy: restored);
        if (setAside == null)
        {
            result = default!;
            return false;
        }

        if (restored)
        {
            try
            {
                FilesystemUtil.WriteAllBytesSafe(path.FullName, backup!);
            }
            catch (Exception ex)
            {
                Log.Warning(
                    ex,
                    "Could not write the restored config of {Plugin} back to {File}; the damaged file stays there and the next load restores it from the backup again",
                    pluginName,
                    path.Name);
            }

            Log.Error(
                cause,
                "Config file {File} of plugin {Plugin} could not be parsed; kept it as {SetAside} and restored the last saved copy from the backup",
                path.Name,
                pluginName,
                setAside);
            NotifyConfigProblem(pluginName, setAside, restoredFromBackup: true);
            return true;
        }

        result = default!;
        var keptBackup = backup is { Length: > 0 } ? TryKeepBackupCopy(path, setAside, backup, pluginName) : null;
        Log.Error(
            cause,
            "Config file {File} of plugin {Plugin} could not be parsed; kept it as {SetAside} and loaded the plugin without a config (unusable backup copy kept as {Backup})",
            path.Name,
            pluginName,
            setAside,
            keptBackup ?? "-");
        NotifyConfigProblem(pluginName, setAside, restoredFromBackup: false);
        return true;
    }

    private static string? TrySetAside(FileInfo path, string pluginName, Exception cause, bool copy)
    {
        try
        {
            var target = FreeSiblingName(path, "corrupt");
            if (copy)
                File.Copy(path.FullName, target);
            else
                File.Move(path.FullName, target);
            return Path.GetFileName(target);
        }
        catch (Exception ex)
        {
            Log.Error(
                ex,
                "Config file {File} of plugin {Plugin} could not be parsed and could not be set aside, so loading it fails as before. Parse error: {Cause}",
                path.Name,
                pluginName,
                cause.Message);
            return null;
        }
    }

    private static string? TryKeepBackupCopy(FileInfo path, string setAside, byte[] backup, string pluginName)
    {
        try
        {
            var corrupt = Path.Combine(path.DirectoryName!, setAside);
            if (File.Exists(corrupt) && File.ReadAllBytes(corrupt).AsSpan().SequenceEqual(backup))
                return null;

            var target = FreeSiblingName(path, "backup");
            using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                stream.Write(backup);
            return Path.GetFileName(target);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not keep the backup copy of config file {File} of plugin {Plugin}", path.Name, pluginName);
            return null;
        }
    }

    private static string FreeSiblingName(FileInfo path, string kind)
    {
        var stem = $"{path.FullName}.{kind}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var target = stem;
        for (var i = 1; File.Exists(target); i++)
        {
            if (i > 99)
                throw new IOException("No free name to keep the file under");
            target = $"{stem}-{i}";
        }

        return target;
    }

    // Service<T>'s first use blocks until the service container exists; outside Dalamud proper it never does.
    private static bool ServicesAvailable() =>
        Service<ServiceContainer>.GetNullable(Service<ServiceContainer>.ExceptionPropagationMode.None) != null;

    // backup is null when there is none; false when a copy may exist but could not be read (leave the file alone).
    private static bool TryReadBackup(FileInfo path, Guid container, string pluginName, out byte[]? backup)
    {
        backup = null;
        try
        {
            if (!ServicesAvailable() || Service<ReliableFileStorage>.GetNullable(Service<ReliableFileStorage>.ExceptionPropagationMode.None) is not { } storage)
                return true;

            backup = storage.ReadBackupOrNull(path.FullName, container);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(
                ex,
                "Config file {File} of plugin {Plugin} could not be parsed and its backup copy could not be read, so loading it fails and the file and the backup are left as they are",
                path.Name,
                pluginName);
            return false;
        }
    }

    // Same decoding File.ReadAllText uses.
    private static string DecodeText(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Tells the user once per plugin and game session that its config was restored or reset, as a notification.
    /// </summary>
    /// <remarks>
    /// Never throws. Called while a plugin loads, possibly off the framework thread and before the notification service
    /// exists: the notification is added when the service becomes available (adding is thread-safe).
    /// </remarks>
    /// <param name="pluginName">InternalName of the plugin.</param>
    /// <param name="setAsideName">File name the damaged config was kept under, without its directory.</param>
    /// <param name="restoredFromBackup">Whether the config was restored from the backup rather than reset.</param>
    private static void NotifyConfigProblem(string pluginName, string setAsideName, bool restoredFromBackup)
    {
        try
        {
            if (!NoticedPlugins.TryAdd(pluginName, 0))
                return;

            if (!ServicesAvailable())
            {
                Log.Warning("No service container; the notice about the config of {Plugin} is not shown", pluginName);
                return;
            }

            Service<NotificationManager>.GetAsync().ContinueWith(
                task =>
                {
                    if (!task.IsCompletedSuccessfully)
                        return;

                    try
                    {
                        task.Result.AddNotification(restoredFromBackup ? RestoredNotice(pluginName, setAsideName) : ResetNotice(pluginName, setAsideName));
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Could not show the notice about the config of {Plugin}", pluginName);
                    }
                },
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not queue the notice about the config of {Plugin}", pluginName);
        }
    }

    private static Notification ResetNotice(string pluginName, string setAsideName) => new()
    {
        Title = Loc.Localize("PluginConfigCorruptNoticeTitle", "Plugin settings reset"),
        Content = string.Format(
            Loc.Localize(
                "PluginConfigCorruptNoticeBody",
                "The settings file of {0} could not be read, so the plugin was loaded with default settings. The old file was kept as {1}."),
            pluginName,
            setAsideName),
        MinimizedText = string.Format(Loc.Localize("PluginConfigCorruptNoticeMinimized", "{0}: settings reset to defaults"), pluginName),
        Type = NotificationType.Warning,
        Minimized = false,

        // Stays until dismissed: plugins usually load while the game is still on the title screen.
        InitialDuration = TimeSpan.MaxValue,
    };

    private static Notification RestoredNotice(string pluginName, string setAsideName) => new()
    {
        Title = Loc.Localize("PluginConfigRestoredNoticeTitle", "Plugin settings restored from backup"),
        Content = string.Format(
            Loc.Localize(
                "PluginConfigRestoredNoticeBody",
                "The settings file of {0} could not be read, so the last saved settings were restored from Dalamud's backup. The damaged file was kept as {1}."),
            pluginName,
            setAsideName),
        MinimizedText = string.Format(Loc.Localize("PluginConfigRestoredNoticeMinimized", "{0}: settings restored from backup"), pluginName),
        Type = NotificationType.Warning,
        Minimized = false,
        InitialDuration = TimeSpan.MaxValue,
    };

    private static bool IsUnparsable(FileInfo path)
    {
        try
        {
            return DeserializeConfig(File.ReadAllText(path.FullName)) == null;
        }
        catch (JsonReaderException)
        {
            return !IsValidJson(File.ReadAllText(path.FullName));
        }
    }

    /// <summary>
    /// Reads every token of <paramref name="text"/> without binding it to any type.
    /// </summary>
    /// <param name="text">The file's text.</param>
    /// <returns>False if it is not a single valid JSON document (comments allowed, as when loading).</returns>
    private static bool IsValidJson(string text)
    {
        try
        {
            // Too deep is not damage: such a file must fail the load as before. The reader is not recursive, so no limit
            // is safe here; the deserializer is, so loading keeps Newtonsoft's default limit.
            using var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = null };
            while (reader.Read())
            {
            }

            return true;
        }
        catch (JsonReaderException)
        {
            return false;
        }
    }

    // Only a file that is not valid JSON, or that holds nothing, is damaged. Valid JSON that does not fit the type fails
    // the load as it always did, so the plugin's own data problem stays visible: Newtonsoft reports some of those (a
    // string where an int is expected) as JsonReaderException too, hence the separate syntax check.
    private T LoadForTypeCore<T>(string pluginName, Guid? backupContainer) where T : IPluginConfiguration
    {
        if (this.GetConfigFile(pluginName) is not { Exists: true } path)
            return default;

        try
        {
            if (Deserialize(path) is { } config)
                return config;
        }
        catch (JsonReaderException ex) when (!IsValidJson(File.ReadAllText(path.FullName)))
        {
            // A plugin given no config saves a fresh one over the file, so it must be set aside first or not at all.
            if (!TryRecoverCorruptFile(pluginName, path, backupContainer, ex, static text => JsonConvert.DeserializeObject<T>(text, CreateLoadSettings()), out var recovered))
                throw;

            return recovered;
        }

        // Empty, all NUL (what a power loss leaves behind) or a bare null: reads as null without an error, and saving never
        // writes that, so it is damage too.
        var empty = new JsonReaderException($"Config file {path.Name} has no content.");
        if (!TryRecoverCorruptFile(pluginName, path, backupContainer, empty, static text => JsonConvert.DeserializeObject<T>(text, CreateLoadSettings()), out var restored))
            throw empty;

        return restored;

        static T? Deserialize(FileInfo path)
        {
            var settings = CreateLoadSettings();

            // intentionally no type handling - it will break when updating a plugin at runtime
            // and turns out to be unnecessary when we fully qualify the object type

            // DeserializeObject turns CheckAdditionalContent on unless something set it; global defaults could have set it,
            // and whether they did is not public, so keep the string path for them.
            if (JsonConvert.DefaultSettings != null)
                return JsonConvert.DeserializeObject<T>(File.ReadAllText(path.FullName), settings);

            // Same reader File.ReadAllText uses (UTF-8, BOM detection, same sharing), without the whole-file string.
            using var textReader = new StreamReader(path.FullName, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            using var jsonReader = new JsonTextReader(textReader);
            var serializer = JsonSerializer.CreateDefault(settings);
            serializer.CheckAdditionalContent = true;
            return (T?)serializer.Deserialize(jsonReader, typeof(T));
        }
    }

    private DirectoryInfo GetDirectoryPath(string pluginName) => new(Path.Combine(this.configDirectory.FullName, pluginName));

    private class DalamudAssemblyTypeNameForcingJsonConverter : JsonConverter
    {
        public static readonly DalamudAssemblyTypeNameForcingJsonConverter Instance = new();

        private static readonly Assembly DalamudAssembly = typeof(DalamudAssemblyTypeNameForcingJsonConverter).Assembly;

        private static readonly JsonSerializer TypeNameForcingJsonConverterDefaultSerializer = new()
        {
            TypeNameAssemblyFormatHandling = TypeNameAssemblyFormatHandling.Simple,
            TypeNameHandling = TypeNameHandling.Objects,
        };

        private DalamudAssemblyTypeNameForcingJsonConverter()
        {
        }

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) =>
            TypeNameForcingJsonConverterDefaultSerializer.Serialize(writer, value);

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer) =>
            TypeNameForcingJsonConverterDefaultSerializer.Deserialize(reader, objectType);

        public override bool CanConvert(Type objectType) => objectType.Assembly == DalamudAssembly;
    }
}
