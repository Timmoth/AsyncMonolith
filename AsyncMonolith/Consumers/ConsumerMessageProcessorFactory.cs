using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AsyncMonolith.Consumers;

/// <summary>
///     Represents a factory for creating and managing consumer message processors.
/// </summary>
/// <typeparam name="T">The type of the DbContext used by the consumer message processors.</typeparam>
/// <remarks>
///     The host can stop or dispose the factory while <see cref="StartAsync" /> is still starting rails, so every access
///     to the processor list is locked, stopping works on a snapshot, and a rail that finishes starting after stopping
///     has begun is stopped by <see cref="StartAsync" /> itself.
/// </remarks>
internal sealed class ConsumerMessageProcessorFactory<T> : IHostedService, IDisposable where T : DbContext
{
    private readonly List<ConsumerMessageProcessor<T>> _hostedServices;
    private readonly int[] _instances;
    private readonly IServiceProvider _serviceProvider;
    private readonly Lock _lock = new();
    private bool _stopping;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ConsumerMessageProcessorFactory{T}" /> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider used to create instances of consumer message processors.</param>
    /// <param name="instances">The rails we need to create a consumer message processors for.</param>
    public ConsumerMessageProcessorFactory(IServiceProvider serviceProvider, int[] instances)
    {
        _serviceProvider = serviceProvider;
        _instances = instances;
        _hostedServices = new List<ConsumerMessageProcessor<T>>();
    }

    /// <summary>The processors started so far.</summary>
    internal IReadOnlyList<ConsumerMessageProcessor<T>> Processors
    {
        get
        {
            lock (_lock)
            {
                return _hostedServices.ToArray();
            }
        }
    }

    /// <summary>
    ///     Starts the consumer message processors asynchronously.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token to stop the operation.</param>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var instance in _instances)
        {
            lock (_lock)
            {
                if (_stopping)
                {
                    return;
                }
            }

            var hostedService = ActivatorUtilities.CreateInstance<ConsumerMessageProcessor<T>>(_serviceProvider);
            hostedService.SetRailId(instance);

            bool stoppedMeanwhile;
            lock (_lock)
            {
                stoppedMeanwhile = _stopping;
                if (!stoppedMeanwhile)
                {
                    // Tracked before it starts, so StopAsync and Dispose always reach it.
                    _hostedServices.Add(hostedService);
                }
            }

            if (stoppedMeanwhile)
            {
                // Stopping began while this rail was being created: never start it.
                hostedService.Dispose();
                return;
            }

            await hostedService.StartAsync(cancellationToken);

            lock (_lock)
            {
                stoppedMeanwhile = _stopping;
            }

            if (stoppedMeanwhile)
            {
                // Stopping began while this rail was starting, so StopAsync may have missed it, or stopped it before
                // it started. Stopping it again is harmless.
                await StopLate(hostedService, cancellationToken);
                return;
            }
        }
    }

    private static async Task StopLate(ConsumerMessageProcessor<T> hostedService, CancellationToken cancellationToken)
    {
        try
        {
            await hostedService.StopAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Stopping was signalled; out of time to wait for it.
        }
    }

    /// <summary>
    ///     Stops the consumer message processors asynchronously.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token to stop the operation.</param>
    /// <remarks>
    ///     Every rail is signalled to stop at once, so no rail keeps claiming new batches while another drains,
    ///     and they all share the host's shutdown timeout.
    /// </remarks>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        ConsumerMessageProcessor<T>[] hostedServices;
        lock (_lock)
        {
            _stopping = true;
            hostedServices = _hostedServices.ToArray();
        }

        return Task.WhenAll(hostedServices.Select(s => s.StopAsync(cancellationToken)));
    }

    /// <summary>Disposes the consumer message processors.</summary>
    public void Dispose()
    {
        ConsumerMessageProcessor<T>[] hostedServices;
        lock (_lock)
        {
            _stopping = true;
            hostedServices = _hostedServices.ToArray();
            _hostedServices.Clear();
        }

        foreach (var hostedService in hostedServices)
        {
            hostedService.Dispose();
        }
    }
}
