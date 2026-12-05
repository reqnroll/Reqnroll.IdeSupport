using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;

namespace Reqnroll.IdeSupport.LSP.Core.Scaffolding;

/// <summary>
/// An immutable description of one generated step-definition stub method.
/// Built by <see cref="StepScaffoldService"/> and rendered by <see cref="StepSkeletonRenderer"/>.
/// </summary>
public sealed record StepSkeletonDescriptor(
    ScenarioBlock                  Block,
    SnippetExpressionStyle         Style,
    string                         ExpressionText,
    IReadOnlyList<(string Type, string Name)> Parameters,
    string                         MethodName,
    bool                           IsAsync)
{
    /// <summary>
    /// The normalised deduplication key: keyword + escaped expression + parameter types.
    /// Two undefined steps that produce the same expression and signature collapse to one
    /// skeleton; the same text with and without a data table or doc string yields two,
    /// because one binding cannot serve both parameter counts.
    /// </summary>
    public string DeduplicationKey =>
        $"{Block}:{ExpressionText}:{string.Join(",", Parameters.Select(p => p.Type))}";
}
