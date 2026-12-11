using System.Runtime.CompilerServices;
using Xunit.v3;

namespace AsyncMonolith.Tests.Infra;

/// <summary>Keep Docker tests opt-in locally and selectable by category in CI.</summary>
public sealed class IntegrationTheoryAttribute : TheoryAttribute, ITraitAttribute
{
    public IntegrationTheoryAttribute([CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1) : base(sourceFilePath, sourceLineNumber) => Explicit = true;

    public IReadOnlyCollection<KeyValuePair<string, string>> GetTraits() =>
        [new("Category", "Integration")];
}
