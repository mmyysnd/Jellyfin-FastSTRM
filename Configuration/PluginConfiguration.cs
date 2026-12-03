using MediaBrowser.Model.Plugins;

namespace FastSTRM.Configuration;

/// <summary>
/// Plugin configuration model for FastSTRM.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether to automatically probe
    /// newly added .strm items that lack stream info.
    /// </summary>
    public bool EnableAutoProbe { get; set; }

    /// <summary>
    /// Gets or sets the delay in milliseconds between consecutive .strm probes.
    /// Set to 0 to disable per-item delay.
    /// </summary>
    public int ProbeIntervalMs { get; set; }

    /// <summary>
    /// Gets or sets the number of items to probe before triggering a batch cooldown pause.
    /// Set to 0 to disable batch cooldown.
    /// </summary>
    public int ProbeBatchSize { get; set; }

    /// <summary>
    /// Gets or sets the duration in seconds to pause when <see cref="ProbeBatchSize"/> is reached.
    /// Set to 0 to disable batch cooldown.
    /// </summary>
    public int ProbeBatchPauseSeconds { get; set; }
}
