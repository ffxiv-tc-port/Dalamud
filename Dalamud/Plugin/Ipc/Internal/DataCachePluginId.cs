namespace Dalamud.Plugin.Ipc.Internal;

/// <summary>
/// Identifies a plugin using a data share; <see cref="EffectiveWorkingId"/> is the identity and survives reloads.
/// </summary>
/// <param name="InternalName">The internal name of the plugin.</param>
/// <param name="EffectiveWorkingId">The effective working ID of the plugin.</param>
internal sealed record DataCachePluginId(string InternalName, Guid EffectiveWorkingId)
{
    /// <inheritdoc/>
    public override string ToString() => $"{this.InternalName} ({this.EffectiveWorkingId})";
}
