using AsyncMonolith.Utilities;
using System.Diagnostics.Metrics;
using System.Reflection;
using AsyncMonolith.Consumers;
using AsyncMonolith.Database;
using AsyncMonolith.Producers;
using AsyncMonolith.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AsyncMonolith.Utilities;

/// <summary>
/// Extension methods for configuring and registering AsyncMonolith in the application startup.
/// </summary>
public static class StartupExtensions
{
    /// <summary>
    ///     Maps AsyncMonolith's tables (consumer_messages, poisoned_messages and scheduled_messages). Call it in
    ///     your DbContext's OnModelCreating. You don't need DbSet properties for them.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="configure">Optionally sets the schema and a table name prefix.</param>
    /// <returns>The model builder.</returns>
    public static ModelBuilder ConfigureAsyncMonolith(this ModelBuilder modelBuilder,
        Action<AsyncMonolithModelOptions>? configure = null)
    {
        var options = new AsyncMonolithModelOptions();
        configure?.Invoke(options);
        AsyncMonolithModel.Configure(modelBuilder, options);
        return modelBuilder;
    }

    /// <summary>
    ///     Registers AsyncMonolith: the producer, schedule, poisoned message and statistics services, and the
    ///     background processors. Call it once, in the host.
    /// </summary>
    /// <remarks>
    ///     The queries are chosen from the DbContext's EF Core provider. PostgreSQL (Npgsql), SQL Server, and MySQL
    ///     or MariaDB (MySql.EntityFrameworkCore), and Oracle lock rows, so several app instances skip each other's
    ///     batches. Other providers, such as SQLite, use plain queries without row locks.
    /// </remarks>
    /// <typeparam name="T">The DbContext containing the AsyncMonolith tables.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets options and the assemblies to scan for consumers.</param>
    /// <returns>A builder to bind configuration or add more consumer assemblies.</returns>
    /// <exception cref="InvalidOperationException">AsyncMonolith has already been registered.</exception>
    public static AsyncMonolithBuilder AddAsyncMonolith<T>(this IServiceCollection services,
        Action<AsyncMonolithOptions>? configure = null) where T : DbContext
    {
        var builder = services.InternalAddAsyncMonolith<T>(configure ?? (_ => { }));
        services.TryAddSingleton<IConsumerMessageFetcher, ConsumerMessageFetcher>();
        services.TryAddSingleton<IScheduledMessageFetcher, ScheduledMessageFetcher>();
        return builder;
    }

    internal static void InternalConfigureAsyncMonolithOptions(
        this IServiceCollection services,
        Action<AsyncMonolithOptions> configure)
    {
        services.AddOptions<AsyncMonolithOptions>().Configure(configure).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor
            .Singleton<IValidateOptions<AsyncMonolithOptions>, AsyncMonolithOptionsValidator>());
    }

    internal static AsyncMonolithBuilder InternalAddAsyncMonolith<T>(
        this IServiceCollection services,
        Action<AsyncMonolithOptions> configure) where T : DbContext
    {
        if (services.Any(d => d.ServiceType == typeof(AsyncMonolithRegistration)))
        {
            throw new InvalidOperationException(
                "AsyncMonolith is already registered. Call AddAsyncMonolith once, in the host; modules register " +
                "their consumers with AddAsyncMonolithConsumers.");
        }

        services.AddSingleton<AsyncMonolithRegistration>();
        services.InternalConfigureAsyncMonolithOptions(configure);

        // The assemblies to scan are needed now, to register the consumer types.
        var registration = new AsyncMonolithOptions();
        configure(registration);
        services.InternalRegisterAsyncMonolithConsumers(registration);

        // TryAdd, so a host can register its own implementation before or instead of these.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAsyncMonolithIdGenerator, AsyncMonolithIdGenerator>();
        services.TryAddSingleton(sp => new AsyncMonolithMetrics(sp.GetService<IMeterFactory>()));
        services.TryAddScoped<ProducerService<T>>();
        services.TryAddScoped<IProducerService, ProducerService<T>>();
        services.TryAddScoped<IScheduleService, ScheduleService<T>>();
        services.TryAddScoped<IPoisonedMessageService, PoisonedMessageService<T>>();
        services.TryAddScoped<IQueueStatisticsService, QueueStatisticsService<T>>();

        // One processor per rail. Rails are read when the host starts, after every module has
        // registered its consumers.
        services.AddHostedService(serviceProvider => new ConsumerMessageProcessorFactory<T>(serviceProvider,
            serviceProvider.GetRequiredService<ConsumerRegistry>().RailIds.ToArray()));

        services.AddHostedService<ScheduledMessageProcessor<T>>();
        return new AsyncMonolithBuilder(services);
    }

    internal static void InternalRegisterAsyncMonolithConsumers(
        this IServiceCollection services,
        AsyncMonolithOptions settings)
    {
        services.AddAsyncMonolithConsumers(settings.AssembliesToRegister.ToArray());
    }

    /// <summary>
    ///     Registers the consumers and payloads in the given assemblies. Call it from each module that has
    ///     consumers; the host calls <c>AddAsyncMonolith</c> once. Order doesn't matter, and registering the
    ///     same assembly twice is harmless.
    /// </summary>
    /// <remarks>
    ///     The consumer registry is built, and checked for name clashes and payloads without consumers, the first
    ///     time it is resolved, which happens when the host starts.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="assemblies">The assemblies to scan.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAsyncMonolithConsumers(this IServiceCollection services,
        params Assembly[] assemblies)
    {
        var registered = services
            .Where(d => d.ServiceType == typeof(ConsumerAssemblies))
            .Select(d => d.ImplementationInstance)
            .OfType<ConsumerAssemblies>()
            .FirstOrDefault();
        if (registered is null)
        {
            registered = new ConsumerAssemblies();
            services.AddSingleton(registered);
            services.AddOptions();
            services.TryAddSingleton(serviceProvider => BuildConsumerRegistry(registered,
                serviceProvider.GetRequiredService<IOptions<AsyncMonolithOptions>>().Value));
        }

        foreach (var assembly in assemblies)
        {
            if (!registered.Add(assembly))
            {
                continue;
            }

            foreach (var consumerType in FindConsumerTypes(assembly.GetTypes()))
            {
                services.TryAddScoped(consumerType);
            }
        }

        return services;
    }

    /// <summary>
    ///     Registers the consumers and payloads in the assembly containing <typeparamref name="TMarker" />.
    /// </summary>
    /// <typeparam name="TMarker">Any type in the assembly to scan.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAsyncMonolithConsumersFromAssemblyContaining<TMarker>(
        this IServiceCollection services) => services.AddAsyncMonolithConsumers(typeof(TMarker).Assembly);

    private static IEnumerable<Type> FindConsumerTypes(IEnumerable<Type> types) =>
        types.Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } &&
                         ConsumerInvoker.PayloadTypeOf(t) is not null);

    internal static ConsumerRegistry BuildConsumerRegistry(IEnumerable<Assembly> assemblies,
        AsyncMonolithOptions settings) =>
        BuildConsumerRegistry(assemblies.SelectMany(x => x.GetTypes()).ToArray(), settings);

    /// <summary>The largest timeout a consumer can declare with <see cref="ConsumerTimeoutAttribute" />.</summary>
    internal const int MaxConsumerTimeoutSeconds = 3600;

    internal static ConsumerRegistry BuildConsumerRegistry(Type[] typesToScan, AsyncMonolithOptions settings)
    {
        var consumerServiceDictionary = new Dictionary<string, Type>();
        var payloadConsumerDictionary = new Dictionary<string, List<string>>();
        var consumerTimeoutDictionary = new Dictionary<string, int>();
        var consumerAttemptsDictionary = new Dictionary<string, int>();
        var consumerExecutionModeDictionary = new Dictionary<string, ConsumerExecutionMode>();
        var payloadTypeDictionary = new Dictionary<string, Type>();

        var consumerRailIdDictionary = new Dictionary<string, int>();

        foreach (var consumerType in FindConsumerTypes(typesToScan))
        {
            var consumerName = AsyncMonolithNames.ForConsumer(consumerType);

            var timeoutDuration = (int)settings.DefaultConsumerTimeout.TotalSeconds;
            var attribute = Attribute.GetCustomAttribute(consumerType, typeof(ConsumerTimeoutAttribute));
            if (attribute is ConsumerTimeoutAttribute timeoutAttribute)
            {
                if (timeoutAttribute.Seconds is < 1 or > MaxConsumerTimeoutSeconds)
                {
                    throw new InvalidOperationException(
                        $"Consumer: '{consumerType.FullName}' has [ConsumerTimeout({timeoutAttribute.Seconds})]. The timeout must be between 1 and {MaxConsumerTimeoutSeconds} seconds.");
                }

                timeoutDuration = timeoutAttribute.Seconds;
            }

            consumerTimeoutDictionary[consumerName] = timeoutDuration;

            var maxAttempts = settings.MaxAttempts;
            attribute = Attribute.GetCustomAttribute(consumerType, typeof(ConsumerAttemptsAttribute));
            if (attribute is ConsumerAttemptsAttribute attemptsAttribute)
            {
                if (attemptsAttribute.Attempts < 1)
                {
                    throw new InvalidOperationException(
                        $"Consumer: '{consumerType.FullName}' has [ConsumerAttempts({attemptsAttribute.Attempts})]. It must allow at least 1 attempt.");
                }

                maxAttempts = attemptsAttribute.Attempts;
            }

            consumerAttemptsDictionary[consumerName] = maxAttempts;

            var consumerExecutionMode = ConsumerExecutionMode.Parallel;
            attribute = Attribute.GetCustomAttribute(consumerType, typeof(ConsumerExecutionModeAttribute));
            if (attribute is ConsumerExecutionModeAttribute executionModeAttribute)
            {
                consumerExecutionMode = executionModeAttribute.ExecutionMode;
            }
            
            consumerExecutionModeDictionary[consumerName] = consumerExecutionMode;

            var consumerRailId = 0;
            attribute = Attribute.GetCustomAttribute(consumerType, typeof(ConsumerRailIdAttribute));
            if (attribute is ConsumerRailIdAttribute consumerRailIdAttribute)
            {
                if (consumerRailIdAttribute.RailId < 0)
                {
                    throw new InvalidOperationException(
                        $"Consumer: '{consumerType.FullName}' has [ConsumerRailId({consumerRailIdAttribute.RailId})]. Rail ids must not be negative.");
                }

                consumerRailId = consumerRailIdAttribute.RailId;
            }
            
            consumerRailIdDictionary[consumerName] = consumerRailId;

            // Get the generic argument (T) of the consumer type
            var payloadType = ConsumerInvoker.PayloadTypeOf(consumerType)!;

            if (!consumerServiceDictionary.TryAdd(consumerName, consumerType))
            {
                throw new InvalidOperationException(
                    $"Consumer: '{consumerName}' already defined by '{consumerServiceDictionary[consumerName].FullName}' and '{consumerType.FullName}'. Give one a unique name with [ConsumerName].");
            }

            var payloadName = RegisterPayloadName(payloadTypeDictionary, payloadType);
            if (!payloadConsumerDictionary.TryGetValue(payloadName, out var payloadConsumers))
            {
                payloadConsumerDictionary[payloadName] = payloadConsumers = new List<string>();
            }

            payloadConsumers.Add(consumerName);
        }

        foreach (var consumerPayload in typesToScan
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IConsumerPayload)))
            .Select(t => RegisterPayloadName(payloadTypeDictionary, t)))
        {
            if (!payloadConsumerDictionary.ContainsKey(consumerPayload))
            {
                throw new InvalidOperationException($"No consumers exist for payload: '{consumerPayload}'");
            }
        }

        return new ConsumerRegistry(consumerServiceDictionary, payloadConsumerDictionary,
            consumerTimeoutDictionary, consumerAttemptsDictionary, consumerRailIdDictionary,
            consumerExecutionModeDictionary, settings);
    }

    private sealed class ConsumerAssemblies : HashSet<Assembly>;

    /// <summary>Marks that AddAsyncMonolith has been called.</summary>
    private sealed class AsyncMonolithRegistration;

    private static string RegisterPayloadName(Dictionary<string, Type> payloadTypes, Type payloadType)
    {
        var payloadName = AsyncMonolithNames.ForPayload(payloadType);
        if (payloadTypes.TryGetValue(payloadName, out var existing) && existing != payloadType)
        {
            throw new InvalidOperationException(
                $"Payload name: '{payloadName}' is used by both '{existing.FullName}' and '{payloadType.FullName}'. Give one a unique name with [ConsumerPayloadName].");
        }

        payloadTypes[payloadName] = payloadType;
        return payloadName;
    }
}
