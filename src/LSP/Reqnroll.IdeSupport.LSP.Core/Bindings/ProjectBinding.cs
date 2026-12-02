#nullable disable

using Gherkin.Ast;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;

namespace Reqnroll.IdeSupport.LSP.Core.Bindings;

/// <summary>
/// Base class for a discovered Reqnroll binding (step definition or hook): the scope it's
/// restricted to, the method it maps to, and any error recorded while importing it.
/// </summary>
public class ProjectBinding
{
    /// <summary>The tag/feature/scenario scope restricting where this binding applies, or null for no restriction.</summary>
    public BindingScope Scope { get; }
    /// <summary>The bound method's identity (name, parameter types, source location).</summary>
    public ProjectBindingImplementation Implementation { get; }
    /// <summary>
    /// True when the binding has no import error, its scope (if any) is valid, and every argument
    /// that decides what it matches is known (see <see cref="Unresolved"/>).
    /// </summary>
    public virtual bool IsValid =>
        Error == null && Scope?.IsValid != false && (Unresolved & BindingArguments.AffectsMatching) == 0;
    /// <summary>
    /// The attribute arguments that source-level discovery found but could not evaluate (a
    /// <c>const</c> reference, <c>nameof(...)</c>, a concatenation, ...). A binding with an
    /// unresolved argument that decides what it matches is not valid: matching it against a guessed
    /// value would link steps it does not bind. Always <see cref="BindingArguments.None"/>
    /// for connector-discovered bindings, which carry the compiled values.
    /// </summary>
    public BindingArguments Unresolved { get; }
    /// <summary>
    /// The attribute arguments whose values come from the compiled assembly rather than the source
    /// text: all of them for a connector-discovered binding, none for a freshly parsed one, and the
    /// ones a re-parse kept from the connector for a binding whose arguments it could not evaluate.
    /// Only these values are kept across re-parses, so a value read from an earlier version of the
    /// source text is never passed off as the current one.
    /// </summary>
    public BindingArguments CompiledValues { get; }
    /// <summary>A description of why this binding could not be imported/used, or null if it's valid.</summary>
    public string Error { get; }
    /// <summary>
    /// Where a diagnostic for <see cref="Error"/> should be anchored, when it's more specific than
    /// the method itself — e.g. the <c>[Given(...)]</c> attribute for a malformed step expression,
    /// or the binding's own attribute for an invalid scope tag expression.
    /// <see langword="null"/> for a structural (method/type-level) error, which is shared by every
    /// attribute on the method and should fall back to <see cref="ProjectBindingImplementation.SourceLocation"/>
    /// so it dedupes to one squiggle rather than one per attribute. Only populated by
    /// <c>StepDefinitionFileParser</c> (Roslyn); the connector's PDB-derived data has no
    /// per-attribute location to offer.
    /// </summary>
    public SourceLocation ErrorLocation { get; }

    /// <summary>Creates a binding from its implementation, scope, and optional error.</summary>
    public ProjectBinding(ProjectBindingImplementation implementation, BindingScope scope, string error = null,
        SourceLocation errorLocation = null, BindingArguments unresolved = BindingArguments.None,
        BindingArguments compiledValues = BindingArguments.All)
    {
        Implementation = implementation;
        Scope = scope;
        Error = error;
        ErrorLocation = errorLocation;
        Unresolved = unresolved;
        CompiledValues = compiledValues;
    }

    /// <summary>Checks whether this binding's <see cref="Scope"/> (tag expression, feature title, scenario title) matches the given context.</summary>
    protected bool MatchScope(IGherkinDocumentContext context) => Scope == null || MatchScope(Scope, context);

    // A scope with alternatives (several [Scope] attributes) matches when any one
    // alternative does; within one scope, tag, feature and scenario must all match.
    private static bool MatchScope(BindingScope scope, IGherkinDocumentContext context)
    {
        if (scope.Alternatives != null)
            return scope.Alternatives.Any(alternative => MatchScope(alternative, context));

        if (scope.Tag != null && !scope.Tag.Evaluate(context.GetTagNames()))
            return false;
        if (scope.FeatureTitle != null && context.AncestorOrSelfNode<Feature>()?.Name != scope.FeatureTitle)
            return false;
        if (scope.ScenarioTitle != null && context.AncestorOrSelfNode<Scenario>()?.Name != scope.ScenarioTitle)
            return false;

        return true;
    }
}

/// <summary>
/// A set of binding attribute arguments, used for the ones source-level discovery could not
/// evaluate (<see cref="ProjectBinding.Unresolved"/>) and the ones whose values come from the
/// compiled assembly (<see cref="ProjectBinding.CompiledValues"/>). An argument that was not
/// written at all is absent, not unresolved.
/// </summary>
[Flags]
public enum BindingArguments
{
    /// <summary>No argument.</summary>
    None = 0,
    /// <summary>The step definition's expression.</summary>
    Expression = 1,
    /// <summary>A <c>Tag</c>, <c>Feature</c> or <c>Scenario</c> value of a <c>[Scope]</c> attribute.</summary>
    Scope = 2,
    /// <summary>A tag argument of a hook attribute.</summary>
    HookTags = 4,
    /// <summary>The <c>Order</c> argument of a hook attribute.</summary>
    HookOrder = 8,
    /// <summary>The arguments that decide which steps or scenarios the binding applies to.</summary>
    AffectsMatching = Expression | Scope | HookTags,
    /// <summary>Every argument.</summary>
    All = AffectsMatching | HookOrder
}
