using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.Installer.SDK.Services;
using Serilog;
using Serilog.Events;
using SdkLogLevel = DiffusionNexus.Installer.SDK.Models.Enums.LogLevel;

namespace DiffusionNexus.UI.Services;

/// <summary>
/// Forwards the SDK downloader's log lines, so a user report shows what a download did: how many
/// connections it used, and why a file fell back to one. Every line goes to the Serilog file at the
/// matching level; the milestones (Info, Success, Warning, Error) also go to the Unified Console, which
/// is what a user exports. Debug and Trace (each part request, each retry) stay in the file.
/// <para>
/// Stateless on purpose: since SDK 2.5.0 the downloader reports from several connections at once. A
/// <see cref="Progress{T}"/> would post every line to the window's thread; Serilog's logger and the
/// app's <c>UnifiedLogger</c> are safe to call from any thread.
/// </para>
/// </summary>
internal sealed class DownloadLogForwarder(ILogger logger, IUnifiedLogger? unifiedLogger = null) : IProgress<InstallLogEntry>
{
    /// <summary>Unified Console source of these lines, named like the workload checker's <c>WorkloadCheck</c>.</summary>
    internal const string LogSource = "WorkloadDownload";

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public void Report(InstallLogEntry value)
    {
        // Called from inside the SDK's download: a missing entry is dropped, never thrown back into it.
        if (value is null) return;
        _logger.Write(ToSerilogLevel(value.Level), "Download: {Message}", value.Message);

        switch (value.Level)
        {
            case SdkLogLevel.Info or SdkLogLevel.Success:
                unifiedLogger?.Info(LogCategory.Download, LogSource, value.Message);
                break;
            case SdkLogLevel.Warning:
                unifiedLogger?.Warn(LogCategory.Download, LogSource, value.Message);
                break;
            case SdkLogLevel.Error or SdkLogLevel.Critical:
                unifiedLogger?.Error(LogCategory.Download, LogSource, value.Message);
                break;
            // Debug and Trace (each part request, each retry) stay in the log file.
        }
    }

    /// <summary>
    /// The SDK's level as Serilog's. An explicit, total switch (like <c>ManagedEngineInstaller.ToSdkLogLevel</c>):
    /// it fails to compile on drift and never throws inside the SDK's callback. Success is a finished step,
    /// so Information; Critical has no use in the downloader and reads as Error, not as the app's Fatal.
    /// </summary>
    internal static LogEventLevel ToSerilogLevel(SdkLogLevel level) => level switch
    {
        SdkLogLevel.Trace => LogEventLevel.Verbose,
        SdkLogLevel.Debug => LogEventLevel.Debug,
        SdkLogLevel.Info => LogEventLevel.Information,
        SdkLogLevel.Success => LogEventLevel.Information,
        SdkLogLevel.Warning => LogEventLevel.Warning,
        SdkLogLevel.Error => LogEventLevel.Error,
        SdkLogLevel.Critical => LogEventLevel.Error,
        _ => LogEventLevel.Information
    };
}
