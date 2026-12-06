using AsyncMonolith.Consumers;

namespace AsyncMonolith.Producers;

/// <summary>
///     Produces messages for consumers. Messages are added to your DbContext and written when you call
///     SaveChanges, in the same transaction as your other changes.
/// </summary>
public interface IProducerService
{
    /// <summary>
    ///     Produces a message for every consumer of <typeparamref name="TPayload" />.
    /// </summary>
    /// <remarks>
    ///     The messages are only added to the DbContext: they are written, and become visible to processors,
    ///     when you call SaveChanges.
    /// </remarks>
    /// <typeparam name="TPayload">The payload type. Its consumers each get a message.</typeparam>
    /// <param name="payload">The payload, serialized to JSON with the configured serializer options.</param>
    /// <param name="delay">How long to wait before the message is consumed. Null means straight away.</param>
    /// <param name="deduplicationKey">
    ///     Skips consumers that already have a pending message with this key. Leave null to always produce.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the messages have been added to the DbContext.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">No consumer is registered for <typeparamref name="TPayload" />.</exception>
    Task Produce<TPayload>(TPayload payload, TimeSpan? delay = null, string? deduplicationKey = null,
        CancellationToken cancellationToken = default)
        where TPayload : IConsumerPayload;

    /// <summary>
    ///     Produces a message for every consumer of <typeparamref name="TPayload" />, to be consumed at or after
    ///     <paramref name="availableAt" />.
    /// </summary>
    /// <remarks>
    ///     Stored times are whole seconds, so <paramref name="availableAt" /> is rounded up to the next second.
    ///     A time in the past means straight away. The messages are written when you call SaveChanges.
    /// </remarks>
    /// <typeparam name="TPayload">The payload type. Its consumers each get a message.</typeparam>
    /// <param name="payload">The payload, serialized to JSON with the configured serializer options.</param>
    /// <param name="availableAt">The earliest time the message is consumed.</param>
    /// <param name="deduplicationKey">
    ///     Skips consumers that already have a pending message with this key. Leave null to always produce.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the messages have been added to the DbContext.</returns>
    /// <exception cref="InvalidOperationException">No consumer is registered for <typeparamref name="TPayload" />.</exception>
    Task Produce<TPayload>(TPayload payload, DateTimeOffset availableAt, string? deduplicationKey = null,
        CancellationToken cancellationToken = default)
        where TPayload : IConsumerPayload;

    /// <summary>
    ///     Produces a message per payload for every consumer of <typeparamref name="TPayload" />.
    /// </summary>
    /// <remarks>
    ///     Each message gets its own generated deduplication key. The messages are written when you call
    ///     SaveChanges.
    /// </remarks>
    /// <typeparam name="TPayload">The payload type. Its consumers each get a message per payload.</typeparam>
    /// <param name="payloads">The payloads.</param>
    /// <param name="delay">How long to wait before the messages are consumed. Null means straight away.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the messages have been added to the DbContext.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payloads" /> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">No consumer is registered for <typeparamref name="TPayload" />.</exception>
    Task ProduceList<TPayload>(IEnumerable<TPayload> payloads, TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
        where TPayload : IConsumerPayload;
}
