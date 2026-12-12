using System.Collections.Frozen;
using AsyncMonolith.Utilities;

namespace AsyncMonolith.Consumers;

internal sealed record ConsumerDescriptor(string Name, Type Type, string PayloadName, Type PayloadType,
    int TimeoutSeconds, int MaxAttempts, int RailId, ConsumerExecutionMode ExecutionMode);

internal sealed class ConsumerRegistry
{
    public FrozenDictionary<string, ConsumerDescriptor> Consumers { get; }
    private readonly FrozenDictionary<string, IReadOnlyList<string>> _routes;
    private readonly AsyncMonolithOptions _defaults;
    public IReadOnlyList<int> RailIds { get; }

    internal ConsumerRegistry(Dictionary<string, ConsumerDescriptor> descriptors, AsyncMonolithOptions defaults)
    {
        Consumers = descriptors.ToFrozenDictionary();
        _defaults = defaults;
        _routes = descriptors.Values.GroupBy(c => c.PayloadName).ToFrozenDictionary(g => g.Key,
            g => (IReadOnlyList<string>)Array.AsReadOnly(g.Select(c => c.Name).ToArray()));
        RailIds = descriptors.Count == 0 ? [0] : Array.AsReadOnly(descriptors.Values.Select(c => c.RailId).Distinct().Order().ToArray());
    }

    internal bool HasPayload(string name) => _routes.ContainsKey(name);
    public IReadOnlyList<string> ResolvePayloadConsumerTypes(string name) => _routes.TryGetValue(name, out var routes)
        ? routes : throw new InvalidOperationException($"Failed to resolve consumers for payload: {name}");

    public Type ResolveConsumerType(ConsumerMessage message) => Consumers.GetValueOrDefault(message.ConsumerType)?.Type
        ?? throw new InvalidOperationException($"Couldn't resolve consumer type: '{message.ConsumerType}'");

    // Rows for a consumer removed in a newer deployment still need retry and poison handling.
    public int ResolveConsumerTimeout(string name) => Consumers.GetValueOrDefault(name)?.TimeoutSeconds
        ?? (int)_defaults.DefaultConsumerTimeout.TotalSeconds;
    public int ResolveConsumerTimeout(ConsumerMessage message) => ResolveConsumerTimeout(message.ConsumerType);
    public int ResolveConsumerMaxAttempts(ConsumerMessage message) => Consumers.GetValueOrDefault(message.ConsumerType)?.MaxAttempts
        ?? _defaults.MaxAttempts;
    public int ResolveConsumerRailId(string name) => Consumers.GetValueOrDefault(name)?.RailId ?? 0;
    public List<int> ResolveConsumerRailIds(IEnumerable<string> names) => names.Select(ResolveConsumerRailId).ToList();
    public ConsumerExecutionMode ResolveConsumerExecutionMode(string name) => Consumers.GetValueOrDefault(name)?.ExecutionMode
        ?? ConsumerExecutionMode.Parallel;
}
