using AsyncMonolith.Consumers;

namespace AsyncMonolith.Scheduling;

/// <summary>
///     Creates and deletes schedules: messages produced each time a cron expression occurs. Changes are added to
///     your DbContext and saved when you call SaveChanges.
/// </summary>
public interface IScheduleService
{
    /// <summary>
    ///     Schedules a message.
    /// </summary>
    /// <typeparam name="TPayload">The type of the message.</typeparam>
    /// <param name="message">The message to schedule.</param>
    /// <param name="cronExpression">A cron expression with 5 fields, or 6 with seconds first.</param>
    /// <param name="timeZone">The timezone for the cron expression.</param>
    /// <param name="tag">The optional tag for the scheduled message.</param>
    /// <returns>The ID of the scheduled message.</returns>
    /// <remarks>
    ///     Always adds a new schedule, so calling it at every startup creates duplicates: use
    ///     <see cref="EnsureSchedule{TPayload}" /> for that. The schedule is saved when you call SaveChanges.
    /// </remarks>
    /// <exception cref="Cronos.CronFormatException"><paramref name="cronExpression" /> isn't a valid cron expression.</exception>
    /// <exception cref="TimeZoneNotFoundException"><paramref name="timeZone" /> isn't a known time zone id.</exception>
    /// <exception cref="InvalidOperationException">The expression never occurs again in that time zone.</exception>
    public string Schedule<TPayload>(TPayload message, string cronExpression, string timeZone, string? tag = null)
        where TPayload : IConsumerPayload;

    /// <summary>
    ///     Creates the schedule with this tag, or updates it if it already exists, so it can be called at every
    ///     startup. If the expression and timezone are unchanged, the next occurrence is kept; otherwise it is
    ///     recalculated. Extra schedules with the same tag are deleted. Changes are tracked, not saved: call
    ///     SaveChanges on your DbContext.
    /// </summary>
    /// <remarks>
    ///     A schedule created here has an id derived from the tag. If several instances start at once and each
    ///     creates the schedule, only the first SaveChanges succeeds; the others throw a
    ///     <see cref="Microsoft.EntityFrameworkCore.DbUpdateException" /> for the duplicate key. The schedule exists
    ///     either way, so that exception can be ignored, or EnsureSchedule called again in a new scope to apply
    ///     this instance's payload.
    /// </remarks>
    /// <typeparam name="TPayload">The type of the message payload.</typeparam>
    /// <param name="message">The message payload.</param>
    /// <param name="cronExpression">A cron expression with 5 fields, or 6 with seconds first.</param>
    /// <param name="timeZone">The timezone the expression is evaluated in.</param>
    /// <param name="tag">The tag that identifies this schedule.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The id of the schedule.</returns>
    /// <exception cref="ArgumentException"><paramref name="tag" /> is null, empty or whitespace.</exception>
    /// <exception cref="Cronos.CronFormatException"><paramref name="cronExpression" /> isn't a valid cron expression.</exception>
    /// <exception cref="TimeZoneNotFoundException"><paramref name="timeZone" /> isn't a known time zone id.</exception>
    /// <exception cref="InvalidOperationException">The expression never occurs again in that time zone.</exception>
    public Task<string> EnsureSchedule<TPayload>(TPayload message, string cronExpression, string timeZone, string tag,
        CancellationToken cancellationToken = default) where TPayload : IConsumerPayload;

    /// <summary>
    ///     Deletes scheduled messages by tag.
    /// </summary>
    /// <param name="tag">The tag of the scheduled messages to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the schedules are marked for deletion. Call SaveChanges to delete them.</returns>
    public Task DeleteByTag(string tag, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Deletes a scheduled message by ID.
    /// </summary>
    /// <param name="id">The ID of the scheduled message to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the schedule is marked for deletion. Call SaveChanges to delete it.</returns>
    public Task DeleteById(string id, CancellationToken cancellationToken = default);
}