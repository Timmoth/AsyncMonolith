using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using AsyncMonolith.Consumers;
using Cronos;

namespace AsyncMonolith.Scheduling;

/// <summary>
///     Represents a scheduled message.
/// </summary>
public class ScheduledMessage
{
    /// <summary>
    ///     Gets or sets the ID of the scheduled message.
    /// </summary>
    [Key]
    [JsonPropertyName("id")]
    [Column("id")]
    public required string Id { get; set; }

    /// <summary>
    ///     Gets or sets the tag of the scheduled message.
    /// </summary>
    [JsonPropertyName("tag")]
    [Column("tag")]
    public required string? Tag { get; set; }

    /// <summary>
    ///     Gets or sets the unix second timestamp after which the scheduled message payload will be enqueued.
    /// </summary>
    [JsonPropertyName("available_after")]
    [Column("available_after")]
    public required long AvailableAfter { get; set; }

    /// <summary>
    ///     Gets or sets the cron expression of the scheduled message.
    /// </summary>
    [JsonPropertyName("chron_expression")]
    [Column("chron_expression")]
    public required string CronExpression { get; set; }

    /// <summary>
    ///     Gets or sets the cron timezone of the scheduled message.
    /// </summary>
    [JsonPropertyName("chron_timezone")]
    [Column("chron_timezone")]
    public required string CronTimeZone { get; set; }

    /// <summary>
    ///     Gets or sets the payload type of the scheduled message.
    /// </summary>
    [JsonPropertyName("payload_type")]
    [Column("payload_type")]
    public required string PayloadType { get; set; }

    /// <summary>
    ///     Gets or sets the payload of the scheduled message.
    /// </summary>
    [JsonPropertyName("payload")]
    [Column("payload")]
    public required string Payload { get; set; }

    /// <summary>
    ///     Gets the next occurrence of the scheduled message as a unix second timestamp.
    /// </summary>
    /// <param name="timeProvider">The time provider.</param>
    /// <returns>The next occurrence of the scheduled message in Unix timestamp format.</returns>
    internal long GetNextOccurrence(TimeProvider timeProvider) => GetNextOccurrence(timeProvider.GetUtcNow());

    internal long GetNextOccurrence(DateTimeOffset now)
    {
        var expression = Cron.Parse(CronExpression);

        // Throws TimeZoneNotFoundException for an unknown time zone.
        var timezone = TimeZoneInfo.FindSystemTimeZoneById(CronTimeZone);
        var next = expression.GetNextOccurrence(now, timezone) ??
                   throw new InvalidOperationException(
                       $"The cron expression '{CronExpression}' never occurs after now in time zone '{CronTimeZone}'.");
        return next.ToUnixTimeSeconds();
    }

    /// <summary>
    ///     Updates the schedule of the scheduled message.
    /// </summary>
    /// <param name="cronExpression">The new cron expression.</param>
    /// <param name="timeZone">The new cron timezone.</param>
    /// <param name="timeProvider">The time provider.</param>
    internal void UpdateSchedule(string cronExpression, string timeZone, TimeProvider timeProvider)
    {
        CronExpression = cronExpression;
        CronTimeZone = timeZone;
        AvailableAfter = GetNextOccurrence(timeProvider);
    }

    /// <summary>
    ///     Updates the payload of the scheduled message.
    /// </summary>
    /// <typeparam name="TPayload">The type of the payload.</typeparam>
    /// <param name="message">The payload message.</param>
    /// <param name="serializerOptions">The JSON serializer options, or null for the defaults.</param>
    internal void UpdatePayload<TPayload>(TPayload message, JsonSerializerOptions? serializerOptions = null) where TPayload : IConsumerPayload
    {
        var payload = JsonSerializer.Serialize(message, serializerOptions);
        Payload = payload;
        PayloadType = AsyncMonolithNames.ForPayload<TPayload>();
    }
}