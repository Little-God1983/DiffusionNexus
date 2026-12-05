using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.Installer.SDK.Services;
using Serilog;
using Serilog.Events;
using SdkLogLevel = DiffusionNexus.Installer.SDK.Models.Enums.LogLevel;

namespace DiffusionNexus.UI.Services;

/// <summary>
/// Forwards the SDK downloader's log lines, so a user report shows what a download did: how many
/// connections it used, and why a file fell back to one. The milestones (Info, Success, Warning, Error)
/// go to the Unified Console, which is what a user exports and which writes them to the Serilog file
/// itself. Debug and Trace (each part request, each retry) go only to the file, and so does every line
/// when there is no unified logger: each line lands in the file exactly once.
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

        if (unifiedLogger is not null)
        {
            switch (value.Level)
            {
                case SdkLogLevel.Info or SdkLogLevel.Success:
                    unifiedLogger.Info(LogCategory.Download, LogSource, value.Message);
                    return;
                case SdkLogLevel.Warning:
                    unifiedLogger.Warn(LogCategory.Download, LogSource, value.Message);
                    return;
                case SdkLogLevel.Error or SdkLogLevel.Critical:
                    unifiedLogger.Error(LogCategory.Download, LogSource, value.Message);
                    return;
                case SdkLogLevel.Debug or SdkLogLevel.Trace:
                    break; // The firehose stays out of the console.
                // An unknown level falls through as well: written to the file, not to the console.
            }
        }

        _logger.Write(ToSerilogLevel(value.Level) ?? LogEventLevel.Information, "Download: {Message}", value.Message);
    }

    /// <summary>
    /// The SDK's level as Serilog's, or null for a level this class does not know, which
    /// <see cref="Report"/> writes to the file as Information and keeps out of the console. The switch
    /// never throws inside the SDK's callback; a test walks every SDK level so a new one is placed on
    /// purpose. Success is a finished step, so Information; Critical has no use in the downloader and
    /// reads as Error, not as the app's Fatal.
    /// </summary>
    internal static LogEventLevel? ToSerilogLevel(SdkLogLevel level) => level switch
    {
        SdkLogLevel.Trace => LogEventLevel.Verbose,
        SdkLogLevel.Debug => LogEventLevel.Debug,
        SdkLogLevel.Info => LogEventLevel.Information,
        SdkLogLevel.Success => LogEventLevel.Information,
        SdkLogLevel.Warning => LogEventLevel.Warning,
        SdkLogLevel.Error => LogEventLevel.Error,
        SdkLogLevel.Critical => LogEventLevel.Error,
        _ => null
    };
}
