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
            if (!TrySetAsideCorruptFile(pluginName, path, ex))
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
    {
        if (this.GetConfigFile(pluginName) is not { Exists: true } path)
            return default;

        try
        {
            return Deserialize(path);
        }
        catch (JsonException ex)
        {
            // A plugin given no config saves a fresh one over the file, so it must be set aside first or not at all.
            if (!TrySetAsideCorruptFile(pluginName, path, ex))
                throw;

            return default;
        }

        static T Deserialize(FileInfo path)
        {
            var settings = new JsonSerializerSettings
            {
                Converters =
                [
                    DalamudAssemblyTypeNameForcingJsonConverter.Instance,
                ],
            };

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
            return (T)serializer.Deserialize(jsonReader, typeof(T))!;
        }
    }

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
    /// Renames a config file that could not be parsed to <c>&lt;name&gt;.corrupt-&lt;local time&gt;</c> and logs it.
    /// </summary>
    /// <param name="pluginName">InternalName of the plugin.</param>
    /// <param name="path">The config file.</param>
    /// <param name="cause">Why it could not be parsed.</param>
    /// <returns>Whether the file was renamed; if not, the caller must fail the load as before.</returns>
    private static bool TrySetAsideCorruptFile(string pluginName, FileInfo path, Exception cause)
    {
        try
        {
            var stem = $"{path.FullName}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            var target = stem;
            for (var i = 1; File.Exists(target); i++)
            {
                if (i > 99)
                    throw new IOException("No free name to set the file aside under");
                target = $"{stem}-{i}";
            }

            File.Move(path.FullName, target);
            Log.Error(
                cause,
                "Config file {File} of plugin {Plugin} could not be parsed; kept it as {SetAside} and loaded the plugin without a config",
                path.Name,
                pluginName,
                Path.GetFileName(target));
            NotifySetAside(pluginName, Path.GetFileName(target));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(
                ex,
                "Config file {File} of plugin {Plugin} could not be parsed and could not be set aside, so loading it fails as before. Parse error: {Cause}",
                path.Name,
                pluginName,
                cause.Message);
            return false;
        }
    }

    /// <summary>
    /// Tells the user once per plugin and game session that its config was reset, as a notification.
    /// </summary>
    /// <remarks>
    /// Never throws. Called while a plugin loads, possibly off the framework thread and before the notification service
    /// exists: the notification is added when the service becomes available (adding is thread-safe).
    /// </remarks>
    /// <param name="pluginName">InternalName of the plugin.</param>
    /// <param name="setAsideName">File name the old config was kept under, without its directory.</param>
    private static void NotifySetAside(string pluginName, string setAsideName)
    {
        try
        {
            if (!NoticedPlugins.TryAdd(pluginName, 0))
                return;

            // Service<T>'s first use blocks until the service container exists; outside Dalamud proper it never does.
            if (Service<ServiceContainer>.GetNullable(Service<ServiceContainer>.ExceptionPropagationMode.None) == null)
            {
                Log.Warning("No service container; the notice that the config of {Plugin} was reset is not shown", pluginName);
                return;
            }

            Service<NotificationManager>.GetAsync().ContinueWith(
                task =>
                {
                    if (!task.IsCompletedSuccessfully)
                        return;

                    try
                    {
                        task.Result.AddNotification(new Notification
                        {
                            Title = Loc.Localize("PluginConfigCorruptNoticeTitle", "Plugin settings reset"),
                            Content = string.Format(
                                Loc.Localize(
                                    "PluginConfigCorruptNoticeBody",
                                    "The settings file of {0} could not be read, so the plugin was loaded with default settings. The old file was kept as {1}."),
                                pluginName,
                                setAsideName),
                            MinimizedText = string.Format(
                                Loc.Localize("PluginConfigCorruptNoticeMinimized", "{0}: settings reset to defaults"),
                                pluginName),
                            Type = NotificationType.Warning,
                            Minimized = false,

                            // Stays until dismissed: plugins usually load while the game is still on the title screen.
                            InitialDuration = TimeSpan.MaxValue,
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Could not show the notice that the config of {Plugin} was reset", pluginName);
                    }
                },
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not queue the notice that the config of {Plugin} was reset", pluginName);
        }
    }

    private static bool IsUnparsable(FileInfo path)
    {
        try
        {
            return DeserializeConfig(File.ReadAllText(path.FullName)) == null;
        }
        catch (JsonException)
        {
            return true;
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
