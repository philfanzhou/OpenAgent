using Microsoft.Extensions.Logging;

namespace OpenAgent.Application.Observability;

internal sealed partial class TurnAuditWarning(ILogger logger, bool traceExportConfigured)
{
    private const long WarningIntervalMilliseconds = 60_000;
    private long _nextWarningAt;

    internal void ReportProgressFailure(string errorType) => LogProgressFailure(logger, errorType);

    internal void ReportAttachmentPublishFailure(string errorType) => LogAttachmentPublishFailure(logger, errorType);

    internal void ReportAttachmentsSkipped(int count, bool allData, bool auditContent) =>
        LogAttachmentsSkipped(logger, count, allData, auditContent);

    internal void ReportAttachmentsUnresolved(int count) => LogAttachmentsUnresolved(logger, count);

    [LoggerMessage(EventId = 4201, Level = LogLevel.Warning,
        Message = "Could not persist turn progress ({ErrorType}).")]
    private static partial void LogProgressFailure(ILogger logger, string errorType);

    [LoggerMessage(EventId = 4202, Level = LogLevel.Warning,
        Message = "Could not publish turn attachments to the audit plane ({ErrorType}); the audit console will show this turn without its attachments.")]
    private static partial void LogAttachmentPublishFailure(ILogger logger, string errorType);

    [LoggerMessage(EventId = 4203, Level = LogLevel.Warning,
        Message = "Turn carried {Count} attachment(s) but they were not published to the audit plane (span samples all data: {AllData}; content auditable: {AuditContent}).")]
    private static partial void LogAttachmentsSkipped(ILogger logger, int count, bool allData, bool auditContent);

    [LoggerMessage(EventId = 4204, Level = LogLevel.Warning,
        Message = "Turn carried {Count} attachment(s) but none could be resolved for the audit plane (not owned by this user/tenant, not Ready, or not yet bound to the conversation); the console will show this turn without its files.")]
    private static partial void LogAttachmentsUnresolved(ILogger logger, int count);

    internal void ReportMissingIdentity()
    {
        if (!traceExportConfigured || !logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        long now = Environment.TickCount64;
        long next = Volatile.Read(ref _nextWarningAt);
        if (now >= next && Interlocked.CompareExchange(ref _nextWarningAt, now + WarningIntervalMilliseconds, next) == next)
        {
            LogMissingIdentity(logger);
        }
    }

    [LoggerMessage(EventId = 4200, Level = LogLevel.Warning,
        Message = "OTLP trace export is configured but the conversation turn audit identity could not be attached to a span.")]
    private static partial void LogMissingIdentity(ILogger logger);
}
