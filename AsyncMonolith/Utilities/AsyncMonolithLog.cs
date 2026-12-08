using Microsoft.Extensions.Logging;

namespace AsyncMonolith.Utilities;

/// <summary>
///     Source-generated log messages for the background processors.
/// </summary>
internal static partial class AsyncMonolithLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Error processing consumer message batch.")]
    public static partial void ConsumerBatchFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information,
        Message = "Successfully processed message for consumer: '{ConsumerType}'")]
    public static partial void ConsumerMessageProcessed(this ILogger logger, string consumerType);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Failed to consume message on attempt {Attempt}.")]
    public static partial void ConsumerMessageFailed(this ILogger logger, Exception exception, int attempt);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "Error scheduling next message")]
    public static partial void ScheduleBatchFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Successfully scheduled message")]
    public static partial void ScheduledMessagesProduced(this ILogger logger);

    [LoggerMessage(EventId = 8, Level = LogLevel.Error,
        Message = "Consumer '{ConsumerType}' ignored cancellation after its {TimeoutSeconds} second timeout and was abandoned. Consumers must honour their CancellationToken.")]
    public static partial void ConsumerAbandoned(this ILogger logger, string consumerType, int timeoutSeconds);

    [LoggerMessage(EventId = 9, Level = LogLevel.Error,
        Message = "Message '{MessageId}' for consumer '{ConsumerType}' used all {Attempts} attempts without an outcome being recorded (the processor stopped or crashed, or the outcome couldn't be saved). Moving it to the poisoned messages.")]
    public static partial void ConsumerMessageNeverCompleted(this ILogger logger, string consumerType,
        string messageId, int attempts);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information,
        Message = "Released message '{MessageId}' for consumer '{ConsumerType}' while stopping; its attempt is not counted.")]
    public static partial void ConsumerMessageReleased(this ILogger logger, string consumerType, string messageId);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
        Message = "Lost the lease on message '{MessageId}' for consumer '{ConsumerType}': another processor claimed it after the lease expired, so it may have run twice. Check that the consumer finishes within its timeout and that every app instance's clock is synchronised (for example with NTP).")]
    public static partial void LeaseLost(this ILogger logger, string consumerType, string messageId);

    [LoggerMessage(EventId = 12, Level = LogLevel.Information,
        Message = "Moved {Count} pending messages to rail {RailId}, the rail their consumers are on now.")]
    public static partial void MessagesMovedToRail(this ILogger logger, int count, int railId);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
        Message = "{Count} messages for consumer '{ConsumerType}' are on rail {RailId}, and this instance has neither that consumer nor a processor for that rail. Unless another instance runs that consumer, they will never be processed: register the consumer again, or delete the messages.")]
    public static partial void MessagesOnUnservedRail(this ILogger logger, int count, string consumerType,
        int railId);
    [LoggerMessage(EventId = 14, Level = LogLevel.Error,
        Message = "Rail {RailId} has stopped claiming messages: {Running} abandoned consumers are still running, the most allowed (MaxAbandonedConsumersPerRail). A consumer is ignoring its CancellationToken and hanging.")]
    public static partial void RailPausedForAbandonedConsumers(this ILogger logger, int railId, int running);

    [LoggerMessage(EventId = 15, Level = LogLevel.Information,
        Message = "Rail {RailId} is claiming messages again: an abandoned consumer has finished.")]
    public static partial void RailResumed(this ILogger logger, int railId);

    [LoggerMessage(EventId = 6, Level = LogLevel.Error,
        Message = "Schedule '{ScheduleId}' (tag '{Tag}') can't be evaluated and will be checked again in an hour.")]
    public static partial void ScheduleInvalid(this ILogger logger, Exception exception, string scheduleId,
        string? tag);

    [LoggerMessage(EventId = 7, Level = LogLevel.Error,
        Message = "Schedule '{ScheduleId}' skipped an occurrence: payload '{PayloadType}' has no registered consumers.")]
    public static partial void ScheduledOccurrenceSkipped(this ILogger logger, Exception exception, string scheduleId,
        string payloadType);
}
