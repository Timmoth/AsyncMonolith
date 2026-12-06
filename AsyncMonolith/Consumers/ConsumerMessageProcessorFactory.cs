using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AsyncMonolith.Consumers;

/// <summary>
///     Represents a factory for creating and managing consumer message processors.
/// </summary>
/// <typeparam name="T">The type of the DbContext used by the consumer message processors.</typeparam>
internal sealed class ConsumerMessageProcessorFactory<T> : IHostedService, IDisposable where T : DbContext
{
    private readonly List<ConsumerMessageProcessor<T>> _hostedServices;
    private readonly int[] _instances;
    private readonly IServiceProvider _serviceProvider;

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

    /// <summary>
    ///     Starts the consumer message processors asynchronously.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token to stop the operation.</param>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var instance in _instances)
        {
            var hostedService = ActivatorUtilities.CreateInstance<ConsumerMessageProcessor<T>>(_serviceProvider);
            hostedService.SetRailId(instance);
            _hostedServices.Add(hostedService);
            await hostedService.StartAsync(cancellationToken);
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
    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_hostedServices.Select(s => s.StopAsync(cancellationToken)));

    /// <summary>Disposes the consumer message processors.</summary>
    public void Dispose()
    {
        foreach (var hostedService in _hostedServices)
        {
            hostedService.Dispose();
        }

        _hostedServices.Clear();
    }
}