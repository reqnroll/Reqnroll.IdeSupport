#nullable disable

using Cucumber.TagExpressions;
using CucumberExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.TagExpressions;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;


using System.Text;
using System.Threading.Tasks;

namespace Reqnroll.IdeSupport.LSP.Core.Parsing.CSharp;

/// <summary>
/// Information about a string literal token in a binding attribute argument — its source
/// span, syntax kind (regular string or raw string), and raw source text.
/// </summary>
#nullable enable
public sealed record AttributeStringInfo(
    TextSpan Span,
    SyntaxKind LiteralKind,
    string RawText);

/// <summary>Whether a binding attribute argument was given, and whether its value is known.</summary>
public enum AttributeArgumentState
{
    /// <summary>The argument was not given.</summary>
    Absent,
    /// <summary>The argument was given and its value could be read from the source text.</summary>
    Resolved,
    /// <summary>The argument was given, but its value cannot be known without compiling.</summary>
    Unresolved
}

/// <summary>
/// One binding attribute argument as source-level discovery reads it. <see cref="Value"/> is only
/// meaningful when <see cref="State"/> is <see cref="AttributeArgumentState.Resolved"/>.
/// </summary>
public readonly record struct AttributeArgument<T>(AttributeArgumentState State, T Value)
{
    /// <summary>An argument that was not given.</summary>
    public static AttributeArgument<T> Absent => new(AttributeArgumentState.Absent, default!);

    /// <summary>An argument whose value cannot be known without compiling.</summary>
    public static AttributeArgument<T> Unresolved => new(AttributeArgumentState.Unresolved, default!);

    /// <summary>An argument with a known value.</summary>
    public static AttributeArgument<T> Resolved(T value) => new(AttributeArgumentState.Resolved, value);

    /// <summary>True when the argument was given but its value is not known.</summary>
    public bool IsUnresolved => State == AttributeArgumentState.Unresolved;
}
#nullable disable

/// <summary>
/// Roslyn/C# source-level binding discovery. Scans a single
/// C# syntax tree for Reqnroll step-definition and hook attributes and produces the
/// corresponding <see cref="ProjectStepDefinitionBinding"/> / <see cref="ProjectHookBinding"/>
/// instances. Discovery is syntax-only — no compilation or build is required — so it can run
/// immediately as the user edits a <c>.cs</c> file.
/// </summary>
public interface IStepDefinitionFileParser
{
    /// <summary>
    /// Discovers only the step-definition bindings in the file. Retained for backwards
    /// compatibility; prefer <see cref="ParseBindings"/> to also obtain hooks.
    /// </summary>
    Task<List<ProjectStepDefinitionBinding>> Parse(CSharpStepDefinitionFile stepDefinitionFile);

    /// <summary>
    /// Discovers all bindings (step definitions and hooks) declared in the file.
    /// </summary>
    Task<StepDefinitionFileBindings> ParseBindings(CSharpStepDefinitionFile stepDefinitionFile);

    /// <summary>
    /// Locates the string-literal argument of a binding attribute at the given source position
    /// and attribute index, and returns information about its token. Returns <c>null</c> when
    /// the argument is not a literal string expression (e.g. a constant reference or nameof).
    /// </summary>
#nullable enable
    Task<AttributeStringInfo?> GetAttributeStringInfo(
        CSharpStepDefinitionFile file,
        int methodLine,
        int methodColumn,
        int attributeIndex,
        string expression);
#nullable disable
}

/// <inheritdoc cref="IStepDefinitionFileParser"/>
public class StepDefinitionFileParser : IStepDefinitionFileParser
{
    private const string AttributeSuffix = "Attribute";

    private static readonly ReqnrollTagExpressionParser TagExpressionParser = new();

    // The following four members port Reqnroll.Bindings.StepDefinitionRegexCalculator's
    // method-name-style binding algorithm (an attribute with no expression,
    // e.g. [Given] public void The_First_Number_Is_P0(int p), derives its matching text from
    // the method name/parameters instead). Kept in sync by inspection since LSP.Core doesn't
    // reference the Reqnroll runtime assembly.

    /// <summary>Connects adjacent words/parameters: any run of non-word characters, empty allowed.</summary>
    private const string WordConnectorPattern = @"[^\w\p{Sc}]*(?!(?<=-)\d)";

    private static readonly Regex NonIdentifierRegex =
        new(@"[^\p{Ll}\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{Nl}\p{Nd}\p{Pc}\p{Mn}\p{Mc}]", RegexOptions.Compiled);

    // Matches on underscores and word-boundaries of: 0A, aA, AA, a0, A0.
    private static readonly Regex WordBoundaryRegex =
        new(@"_+|(?<=[\d\p{L}])(?=\p{Lu})|(?<=\p{L})(?=\d)", RegexOptions.Compiled);

    // Step-definition attribute (canonical name, without the "Attribute" suffix) -> the
    // scenario blocks it registers. [StepDefinition] registers for Given, When and Then.
    // Shared with BindingImporter.TryGetAttributeSourceLine, which backfills the equivalent
    // line information for connector-discovered (as opposed to syntax-discovered) bindings.
    internal static readonly IReadOnlyDictionary<string, ScenarioBlock[]> StepDefinitionAttributes =
        new Dictionary<string, ScenarioBlock[]>(StringComparer.Ordinal)
        {
            ["Given"] = new[] { ScenarioBlock.Given },
            ["When"] = new[] { ScenarioBlock.When },
            ["Then"] = new[] { ScenarioBlock.Then },
            ["StepDefinition"] = new[] { ScenarioBlock.Given, ScenarioBlock.When, ScenarioBlock.Then }
        };

    // Hook attribute (canonical name, without the "Attribute" suffix) -> hook type.
    // [Before]/[After] are synonyms for [BeforeScenario]/[AfterScenario].
    private static readonly IReadOnlyDictionary<string, HookType> HookAttributes =
        new Dictionary<string, HookType>(StringComparer.Ordinal)
        {
            ["BeforeTestRun"] = HookType.BeforeTestRun,
            ["AfterTestRun"] = HookType.AfterTestRun,
            ["BeforeFeature"] = HookType.BeforeFeature,
            ["AfterFeature"] = HookType.AfterFeature,
            ["BeforeScenario"] = HookType.BeforeScenario,
            ["Before"] = HookType.BeforeScenario,
            ["AfterScenario"] = HookType.AfterScenario,
            ["After"] = HookType.AfterScenario,
            ["BeforeScenarioBlock"] = HookType.BeforeScenarioBlock,
            ["AfterScenarioBlock"] = HookType.AfterScenarioBlock,
            ["BeforeStep"] = HookType.BeforeStep,
            ["AfterStep"] = HookType.AfterStep
        };

    /// <summary>
    /// Discovers only the step-definition bindings in the file. Retained for backwards
    /// compatibility; prefer <see cref="ParseBindings"/> to also obtain hooks.
    /// </summary>
    public async Task<List<ProjectStepDefinitionBinding>> Parse(CSharpStepDefinitionFile stepDefinitionFile)
    {
        var bindings = await ParseBindings(stepDefinitionFile);
        return bindings.StepDefinitions.ToList();
    }

    /// <summary>
    /// Discovers all bindings (step definitions and hooks) declared in the file.
    /// </summary>
    public async Task<StepDefinitionFileBindings> ParseBindings(CSharpStepDefinitionFile stepDefinitionFile)
    {
        var rootNode = await stepDefinitionFile.Content.GetRootAsync();

        var stepDefinitions = new List<ProjectStepDefinitionBinding>();
        var hooks = new List<ProjectHookBinding>();

        var allMethods = rootNode
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>();

        foreach (var method in allMethods)
        {
            // The [Scope] attribute can be applied to the containing type and/or the method;
            // the two combine. We resolve it once per method and share it across the method's
            // step/hook attributes.
            var typeScope = ReadScopeAttributes(GetContainingTypeAttributeLists(method), out var typeScopeUnresolved);
            var methodScope = ReadScopeAttributes(method.AttributeLists, out var methodScopeUnresolved);
            var combinedScope = CombineScopeAlternatives(typeScope, methodScope);
            var scopeUnresolved = typeScopeUnresolved || methodScopeUnresolved;

            var sourceLocation = GetSourceLocation(stepDefinitionFile.FullName, method);
            var parameterTypes = method.ParameterList.Parameters
                .Where(p => p.Type != null)
                .Select(p => p.Type.ToString())
                .ToArray();
            // Use ValueText (the identifier's semantic name) rather than Text so a
            // verbatim-identifier parameter (e.g. @class) loses its leading '@'. Identifier.Text
            // keeps the '@', which the method-name regex spliced straight into a named group
            // ((?<@class>...)) -- an invalid group name that threw ArgumentException out of
            // ParseBindings and dropped every binding in the file.
            var parameterNames = method.ParameterList.Parameters
                .Select(p => p.Identifier.ValueText)
                .ToArray();
            var implementation =
                new ProjectBindingImplementation(FullMethodName(method), parameterTypes, sourceLocation);

            // Structural validation shared by every attribute on this method (ports Reqnroll.Bindings.Discovery.BindingSourceProcessor.ValidateType/ValidateMethod).
            // A hook-specific rule (must be static for the four non-scenario-scoped hook types)
            // is layered on top per hook type below, since it doesn't apply to step definitions.
            var structuralError = GetStructuralError(method);

            foreach (var attribute in EnumerateAttributes(method.AttributeLists))
            {
                var attributeName = GetAttributeName(attribute);

                if (StepDefinitionAttributes.TryGetValue(attributeName, out var blocks))
                    AddStepDefinitions(stepDefinitions, attribute, blocks, combinedScope, scopeUnresolved,
                        implementation, method.Identifier.Text, parameterNames, structuralError);
                else if (HookAttributes.TryGetValue(attributeName, out var hookType))
                    hooks.Add(CreateHook(attribute, hookType, combinedScope, scopeUnresolved, implementation,
                        structuralError ?? GetHookStaticError(hookType, method)));
            }
        }

        return new StepDefinitionFileBindings(stepDefinitions, hooks);
    }

    private static void AddStepDefinitions(List<ProjectStepDefinitionBinding> target, AttributeSyntax attribute,
        ScenarioBlock[] blocks, IReadOnlyList<ScopeSpec> scope, bool scopeUnresolved,
        ProjectBindingImplementation implementation, string methodName, IReadOnlyList<string> parameterNames,
        string structuralError)
    {
        var expressionArgument = GetStepDefinitionExpression(attribute);
        var expression = expressionArgument.Value;
        var bindingScope = BuildScope(scope);
        // A scope built without its unresolved values is only part of the real scope, so an error
        // it reports may not be the real one; the binding is invalid until the value is known anyway.
        var scopeError = scopeUnresolved ? null : bindingScope?.Error;
        var unresolved = (expressionArgument.IsUnresolved ? BindingArguments.Expression : 0)
                         | (scopeUnresolved ? BindingArguments.Scope : 0);

        // Capture the exact attribute line so FindBindingAtLocation can resolve clicks
        // on the attribute itself using AST information rather than a heuristic window.
        var attrLine = attribute.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        foreach (var block in blocks)
        {
            // An attribute with no explicit expression is a method-name-style binding: its matching text is derived from the method name/parameters, the same
            // way Reqnroll's runtime StepDefinitionRegexCalculator does it. The prefix stripped
            // (e.g. "Given") depends on which block this particular attribute registers for, so
            // the regex is computed per-block rather than once for the whole attribute.
            // A method-name-style binding (no explicit expression) is always constructible from
            // the method name/parameters, so it never has a regexError. An expression that was
            // given but cannot be evaluated gets no regex at all: deriving one from the method name
            // would link steps the binding does not actually bind.
            string regexError = null;
            var regex = expressionArgument.State switch
            {
                AttributeArgumentState.Resolved => BuildRegex(expression, out regexError),
                AttributeArgumentState.Absent => BuildMethodNameRegex(block, methodName, parameterNames),
                _ => null
            };
            var error = CombineErrors(structuralError, regexError, scopeError);
            // An expression or scope error is specific to this attribute,
            // not the method as a whole (unlike a structural error, shared by every attribute on
            // the method) -- anchor the diagnostic there instead of at the method identifier.
            var errorLocation = regexError != null || scopeError != null
                ? GetAttributeLocation(implementation.SourceLocation?.SourceFile, attribute)
                : null;
            target.Add(new ProjectStepDefinitionBinding(block, regex, bindingScope, implementation, expression,
                error: error, attributeSourceLine: attrLine, errorLocation: errorLocation, unresolved: unresolved,
                compiledValues: BindingArguments.None));
        }
    }

    /// <summary>Captures the full span of a binding attribute (e.g. <c>[Given("...")]</c>), for anchoring an attribute-specific diagnostic rather than the shared method location.</summary>
    private static SourceLocation GetAttributeLocation(string sourceFile, AttributeSyntax attribute)
    {
        var span = attribute.GetLocation().GetLineSpan();
        return new SourceLocation(sourceFile,
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }

    /// <summary>
    /// Combines every non-empty error into one message (expression/scope validation), mirroring <c>BindingImporter.GetBindingError</c>'s equivalent combining step
    /// for the connector (reflection) discovery path — <see cref="ProjectBinding.Error"/> is the
    /// one field every diagnostics consumer reads, so both discovery paths must feed it the same
    /// way. Returns <see langword="null"/> when none apply.
    /// </summary>
    private static string CombineErrors(params string[] errors)
    {
        var nonEmpty = errors.Where(e => !string.IsNullOrEmpty(e)).ToArray();
        return nonEmpty.Length == 0 ? null : string.Join("\n", nonEmpty);
    }

    private static readonly IParameterTypeRegistry CucumberExpressionParameterTypeRegistry = new LspCucumberExpressionParameterTypeRegistry();

    /// <summary>
    /// Converts a Reqnroll step-definition expression to a compiled <see cref="Regex"/>. The
    /// expression may be a plain regex or a Cucumber Expression that uses <c>{paramType}</c>
    /// placeholders (and, per the real Cucumber Expression grammar, <c>(optional text)</c> and
    /// <c>alternative/text</c>).
    /// </summary>
    /// <remarks>
    /// Delegates to the real <c>Cucumber.CucumberExpressions</c> library — the same one
    /// Reqnroll's own runtime depends on and uses for this exact purpose — via
    /// <see cref="global::CucumberExpressions.CucumberExpression"/>, rather than hand-rolling the
    /// grammar here. <see cref="CucumberExpressionDetector"/> (a faithful port of Reqnroll's own
    /// detector, which lives in the runtime assembly LSP.Core doesn't reference) decides whether
    /// <paramref name="expression"/> is a Cucumber Expression at all; an expression it classifies
    /// as a plain regex (e.g. an existing binding written as
    /// <c>[Given("the number is (\\d+)")]</c>) is anchored and compiled unescaped, keeping its
    /// capturing group intact instead of being turned into literal parenthesis text. Standard
    /// Cucumber parameter types are converted using the exact same regex fragments as Reqnroll's
    /// runtime (see <see cref="LspCucumberExpressionParameterTypeRegistry"/>); unknown/custom
    /// types (e.g. project-defined step-argument transformations like <c>{Verb}</c>) fall back to
    /// <c>(.*)</c> so the binding can still match its steps even though the precise regex is not
    /// statically derivable without a semantic model.
    /// <para/>
    /// The real grammar's own validation (e.g. "an alternative may not be empty", "an optional
    /// may not contain a parameter") can throw for a malformed expression; those are caught and surfaced as an unmatchable binding
    /// (<see langword="null"/> regex, <see cref="ProjectStepDefinitionBinding.IsValid"/> false)
    /// rather than aborting discovery of every other binding in the file. The caught exception's
    /// own message is returned via <paramref name="error"/> rather than
    /// discarded, so the binding carries a real reason instead of failing silently.
    /// </para>
    /// </remarks>
    private static Regex BuildRegex(string expression, out string error)
    {
        try
        {
            error = null;
            if (!CucumberExpressionDetector.IsCucumberExpression(expression))
                return new Regex(GetWholeTextMatchRegexSource(expression), RegexOptions.CultureInvariant);

            return new CucumberExpression(expression, CucumberExpressionParameterTypeRegistry).Regex;
        }
        catch (Exception ex) when (ex is CucumberExpressionException or ArgumentException)
        {
            // CucumberExpressionException: the grammar's own validation rejected the expression
            // (e.g. "an alternative may not be empty"). ArgumentException covers
            // RegexParseException from the plain-regex branch (an existing binding whose regex
            // text is itself malformed). Anything else is an unexpected bug -- e.g. in
            // LspCucumberExpressionParameterTypeRegistry -- and should propagate rather than
            // being silently reported as merely an invalid binding with no diagnostic trail.
            error = $"Invalid step expression '{expression}': {ex.Message}";
            return null;
        }
    }

    /// <summary>Anchors <paramref name="regexString"/> at both ends if it isn't already, mirroring Reqnroll's own <c>RegexFactory.GetWholeTextMatchRegexSource</c>.</summary>
    private static string GetWholeTextMatchRegexSource(string regexString)
    {
        if (!regexString.StartsWith("^"))
            regexString = "^" + regexString;
        if (!regexString.EndsWith("$"))
            regexString += "$";
        return regexString;
    }

    /// <summary>
    /// Derives a matching regex from the method name and parameters for a step-definition
    /// attribute with no explicit expression (e.g. <c>[Given] public void
    /// The_First_Number_Is_P0(int p)</c>) — ports Reqnroll's runtime
    /// <c>StepDefinitionRegexCalculator.CalculateRegexFromMethod</c>. A parameter is located in
    /// the method name either by its own name (<c>_?PARAMNAME_?</c>) or its positional
    /// placeholder (<c>_?P{index}_?</c>); the remaining text is split on underscores and
    /// camelCase/PascalCase word boundaries and joined with a permissive word-connector so
    /// formatting differences between the method name and the step text don't block a match.
    /// Unlike the runtime calculator, only the block keyword itself ("Given"/"When"/"Then") is
    /// tried as a prefix to strip — localized Gherkin dialect keywords are not attempted, since
    /// this is C#-source-only discovery with no feature-file/config context available.
    /// </summary>
    private static Regex BuildMethodNameRegex(ScenarioBlock stepDefinitionType, string methodName,
        IReadOnlyList<string> parameterNames)
    {
        // A method identifier can only contain letters/digits/underscore, so this can never
        // actually trigger for real C# source — kept for parity with the runtime calculator.
        if (NonIdentifierRegex.IsMatch(methodName))
            return new Regex($"^{Regex.Escape(methodName)}$", RegexOptions.CultureInvariant);

        methodName = RemoveStepPrefix(stepDefinitionType, methodName);

        var paramPositions = parameterNames
            .Select((name, index) => FindParamPosition(methodName, name, index))
            .Where(p => p.Position >= 0)
            .OrderBy(p => p.Position);

        var builder = new StringBuilder("^(?i)");
        var processedPosition = 0;
        foreach (var paramPosition in paramPositions)
        {
            if (paramPosition.Position < processedPosition)
                continue; // overlapping match (error case) -> ignore, same as the runtime calculator

            if (paramPosition.Position > processedPosition)
            {
                builder.Append(BuildWordRegex(methodName.Substring(processedPosition, paramPosition.Position - processedPosition)));
                builder.Append(WordConnectorPattern);
            }
            builder.Append(BuildParamRegex(parameterNames[paramPosition.ParamIndex]));
            builder.Append(WordConnectorPattern);
            processedPosition = paramPosition.Position + paramPosition.Length;
        }

        builder.Append(BuildWordRegex(methodName.Substring(processedPosition)));
        builder.Append(WordConnectorPattern);
        builder.Append('$');

        return new Regex(builder.ToString(), RegexOptions.CultureInvariant);
    }

    private static string RemoveStepPrefix(ScenarioBlock stepDefinitionType, string methodName)
    {
        var prefix = stepDefinitionType.ToString();
        if (methodName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return methodName.Substring(prefix.Length).TrimStart('_');
        return methodName;
    }

    private static string BuildWordRegex(string methodNamePart)
    {
        if (string.IsNullOrEmpty(methodNamePart))
            return string.Empty;
        return WordBoundaryRegex.Replace(methodNamePart.Trim('_'), _ => WordConnectorPattern);
    }

    private static string BuildParamRegex(string parameterName) =>
        $@"(?:""(?<{parameterName}>[^""]*)""|'(?<{parameterName}>[^']*)'|(?<{parameterName}>.*?))";

    private readonly record struct ParamPosition(int Position, int Length, int ParamIndex);

    private static ParamPosition FindParamPosition(string methodNamePart, string parameterName, int paramIndex)
    {
        var upperName = parameterName.ToUpperInvariant();
        var paramRegex = new Regex($@"_?{Regex.Escape(upperName)}_?|_?P{paramIndex}_?");
        var match = paramRegex.Match(methodNamePart);
        return match.Success
            ? new ParamPosition(match.Index, match.Length, paramIndex)
            : new ParamPosition(-1, 0, paramIndex);
    }

    private static ProjectHookBinding CreateHook(AttributeSyntax attribute, HookType hookType, IReadOnlyList<ScopeSpec> methodScope,
        bool scopeUnresolved, ProjectBindingImplementation implementation, string error)
    {
        var hookTags = GetHookTags(attribute, out var tagsUnresolved);
        var order = GetHookOrder(attribute);
        var scope = BuildScope(CombineWithHookTags(methodScope, hookTags));
        var unresolved = (scopeUnresolved ? BindingArguments.Scope : 0)
                         | (tagsUnresolved ? BindingArguments.HookTags : 0)
                         | (order.IsUnresolved ? BindingArguments.HookOrder : 0);
        // As for step definitions: a scope missing some of its values may report an error the
        // real scope does not have.
        var scopeError = scopeUnresolved || tagsUnresolved ? null : scope?.Error;
        // A scope error is specific to this hook's own attribute (e.g.
        // [BeforeScenario]), not the method as a whole -- unlike error (structural), which is
        // shared by every attribute on the method and should stay anchored at the method.
        var errorLocation = scopeError != null
            ? GetAttributeLocation(implementation.SourceLocation?.SourceFile, attribute)
            : null;
        return new ProjectHookBinding(implementation, scope, hookType, order.Value, CombineErrors(error, scopeError),
            errorLocation, unresolved, compiledValues: BindingArguments.None);
    }

    // The four hook types below run once for the whole test run/feature rather than once per
    // scenario, so there is no scenario-scoped instance to invoke a non-static method on.
    private static readonly HashSet<HookType> StaticOnlyHookTypes = new()
    {
        HookType.BeforeTestRun, HookType.AfterTestRun, HookType.BeforeFeature, HookType.AfterFeature
    };

    /// <summary>
    /// Ports the structural checks from <c>Reqnroll.Bindings.Discovery.BindingSourceProcessor</c>
    /// shared by every binding attribute on <paramref name="method"/>:
    /// <c>ValidateType</c> (the containing type must be a class, not a generic type definition)
    /// and <c>ValidateMethod</c> (a method on an abstract type must be static; the method must not
    /// be async void). Returns <see langword="null"/> when the method/type are structurally valid.
    /// </summary>
    private static string GetStructuralError(MethodDeclarationSyntax method)
    {
        if (method.Parent is TypeDeclarationSyntax typeDecl)
        {
            if (typeDecl is not ClassDeclarationSyntax)
                return $"Binding type '{typeDecl.Identifier.Text}' must be a class.";

            if (typeDecl.TypeParameterList is { Parameters.Count: > 0 })
                return $"Binding type '{typeDecl.Identifier.Text}' must not be a generic type definition.";

            if (typeDecl.Modifiers.Any(SyntaxKind.AbstractKeyword)
                && !method.Modifiers.Any(SyntaxKind.StaticKeyword))
                return $"Binding method '{method.Identifier.Text}' must be static because its " +
                       $"containing type '{typeDecl.Identifier.Text}' is abstract.";
        }

        var returnsVoid = method.ReturnType is PredefinedTypeSyntax predefined
            && predefined.Keyword.IsKind(SyntaxKind.VoidKeyword);
        if (method.Modifiers.Any(SyntaxKind.AsyncKeyword) && returnsVoid)
            return $"Binding method '{method.Identifier.Text}' must not be async void.";

        return null;
    }

    /// <summary>
    /// Ports the hook-specific half of <c>BindingSourceProcessor.ValidateHook</c>: the four
    /// non-scenario-scoped hook types (<see cref="StaticOnlyHookTypes"/>) must be static, since
    /// there is no scenario-scoped instance for them to run on. Returns <see langword="null"/>
    /// for hook types without this requirement, or when the method is already static.
    /// </summary>
    private static string GetHookStaticError(HookType hookType, MethodDeclarationSyntax method)
    {
        if (!StaticOnlyHookTypes.Contains(hookType) || method.Modifiers.Any(SyntaxKind.StaticKeyword))
            return null;

        return $"Hook method '{method.Identifier.Text}' must be static for hook type '{hookType}'.";
    }

    private static IEnumerable<AttributeSyntax> EnumerateAttributes(SyntaxList<AttributeListSyntax> attributeLists) =>
        attributeLists.SelectMany(al => al.Attributes);

    private static SyntaxList<AttributeListSyntax> GetContainingTypeAttributeLists(MethodDeclarationSyntax method) =>
        method.Parent is TypeDeclarationSyntax type ? type.AttributeLists : default;

    /// <summary>
    /// Returns the attribute's simple name with any namespace qualification and the
    /// conventional <c>Attribute</c> suffix removed (e.g. <c>Reqnroll.GivenAttribute</c> -&gt; <c>Given</c>).
    /// Shared with <see cref="Bindings.BindingImporter.TryGetAttributeSourceLine"/>.
    /// </summary>
    internal static string GetAttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name;
        while (name is QualifiedNameSyntax qualified)
            name = qualified.Right;
        if (name is AliasQualifiedNameSyntax aliasQualified)
            name = aliasQualified.Name;

        var text = (name as SimpleNameSyntax)?.Identifier.Text ?? name.ToString();
        if (text.Length > AttributeSuffix.Length && text.EndsWith(AttributeSuffix, StringComparison.Ordinal))
            text = text.Substring(0, text.Length - AttributeSuffix.Length);
        return text;
    }

    /// <summary>
    /// Reads the step-text expression: the explicit <c>Expression = ...</c> named argument if
    /// present, otherwise the first positional argument. Absent when neither is given, or when the
    /// argument is the <c>null</c> literal (Reqnroll then derives the text from the method name too);
    /// unresolved when the argument is not a string literal.
    /// </summary>
    private static AttributeArgument<string> GetStepDefinitionExpression(AttributeSyntax attribute)
    {
        if (attribute.ArgumentList == null)
            return AttributeArgument<string>.Absent;

        var arguments = attribute.ArgumentList.Arguments;

        var named = arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "Expression");
        if (named != null)
            return ReadString(named.Expression);

        var positional = arguments.FirstOrDefault(a => a.NameEquals == null);
        return ReadString(positional?.Expression);
    }

    /// <summary>
    /// Reads a hook attribute's tags: its positional arguments (the <c>params string[] tags</c>
    /// constructor parameter, written as separate arguments or as one array written out in place)
    /// or its <c>Tags = ...</c> named argument. Empty and <c>null</c> tags are ignored.
    /// <paramref name="unresolved"/> is set when any tag, or the array itself, cannot be evaluated.
    /// </summary>
    private static IReadOnlyList<string> GetHookTags(AttributeSyntax attribute, out bool unresolved)
    {
        unresolved = false;
        if (attribute.ArgumentList == null)
            return Array.Empty<string>();

        var tags = new List<string>();
        foreach (var argument in attribute.ArgumentList.Arguments)
        {
            var name = argument.NameEquals?.Name.Identifier.Text;
            if (name != null && name != "Tags")
                continue;

            // Without a semantic model a positional argument that is not an array written out in
            // place is read as one tag; if it is really an array variable it is not a string
            // literal either, so it is reported unresolved, which is right in both cases.
            var elements = GetArrayElements(argument.Expression)
                           ?? (name == null ? new[] { argument.Expression } : null);
            if (elements == null)
            {
                // Tags = someArray: not written out, so its tags are unknown.
                if (!argument.Expression.IsKind(SyntaxKind.NullLiteralExpression))
                    unresolved = true;
                continue;
            }

            foreach (var element in elements)
            {
                var tag = ReadString(element);
                if (tag.IsUnresolved)
                    unresolved = true;
                else if (!string.IsNullOrWhiteSpace(tag.Value))
                    tags.Add(tag.Value);
            }
        }

        return tags;
    }

    /// <summary>
    /// The elements of an array written out in place (<c>new[] { ... }</c>,
    /// <c>new string[] { ... }</c> or <c>[ ... ]</c>), or <see langword="null"/> for anything else.
    /// </summary>
    private static IReadOnlyList<ExpressionSyntax> GetArrayElements(ExpressionSyntax expression) =>
        expression switch
        {
            ImplicitArrayCreationExpressionSyntax implicitArray => implicitArray.Initializer.Expressions,
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions,
            CollectionExpressionSyntax collection when collection.Elements.All(e => e is ExpressionElementSyntax) =>
                collection.Elements.Cast<ExpressionElementSyntax>().Select(e => e.Expression).ToArray(),
            _ => null
        };

    /// <summary>
    /// Reads a hook's <c>Order</c> named argument: an <c>int</c> literal, optionally signed, is
    /// resolved; anything else (a constant, <c>int.MaxValue</c>, arithmetic) is unresolved.
    /// </summary>
    private static AttributeArgument<int?> GetHookOrder(AttributeSyntax attribute)
    {
        var orderArgument = attribute.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "Order");
        if (orderArgument == null)
            return AttributeArgument<int?>.Absent;

        var expression = orderArgument.Expression;
        var negate = false;
        if (expression is PrefixUnaryExpressionSyntax prefix
            && (prefix.IsKind(SyntaxKind.UnaryMinusExpression) || prefix.IsKind(SyntaxKind.UnaryPlusExpression)))
        {
            negate = prefix.IsKind(SyntaxKind.UnaryMinusExpression);
            expression = prefix.Operand;
        }

        if (expression is LiteralExpressionSyntax literal && literal.Token.Value is int order)
            return AttributeArgument<int?>.Resolved(negate ? -order : order);
        return AttributeArgument<int?>.Unresolved;
    }

    /// <summary>
    /// Reads a string argument from the source text alone: a string literal (regular, verbatim or
    /// raw) is resolved; a missing argument or the <c>null</c> literal is absent; anything else (a
    /// <c>const</c> reference, <c>nameof(...)</c>, a concatenation, an interpolated string) is
    /// unresolved -- it has a value, but not one that can be known without compiling.
    /// </summary>
    internal static AttributeArgument<string> ReadString(ExpressionSyntax expression) =>
        expression switch
        {
            null => AttributeArgument<string>.Absent,
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) =>
                AttributeArgument<string>.Resolved(literal.Token.ValueText),
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.NullLiteralExpression) =>
                AttributeArgument<string>.Absent,
            _ => AttributeArgument<string>.Unresolved
        };

    /// <summary>The namespace-qualified name of <paramref name="method"/>: namespaces and enclosing types, dot-separated.</summary>
    internal static string FullMethodName(MethodDeclarationSyntax method)
    {
        var segments = new List<string>();
        for (var parent = method.Parent; parent != null; parent = parent.Parent)
        {
            switch (parent)
            {
                case TypeDeclarationSyntax type:
                    segments.Insert(0, type.Identifier.Text);
                    break;
                case BaseNamespaceDeclarationSyntax ns:
                    segments.Insert(0, ns.Name.ToString());
                    break;
            }
        }

        var sb = new StringBuilder();
        foreach (var segment in segments)
            sb.Append(segment).Append('.');
        sb.Append(method.Identifier.Text);
        return sb.ToString();
    }

    private static SourceLocation GetSourceLocation(string sourceFile, MethodDeclarationSyntax method)
    {
        // Point to the method identifier (name token) — consistent with standard LSP convention
        // where textDocument/definition returns the span of the symbol being defined, not the
        // full declaration. Captures the full identifier span (not just its start) so consumers
        // that need a real, non-zero-width range — e.g. .cs diagnostics squiggles —
        // don't have to re-derive it via a live-buffer text search. ToLspLocation() (used for
        // textDocument/definition) still discards the end position and renders a zero-width
        // point, so this doesn't change Go to Definition's behavior.
        var span = method.Identifier.GetLocation().GetLineSpan();
        return new SourceLocation(sourceFile,
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }

    /// <summary>
    /// Reads the [Scope] attributes at one level (type or method) as the scopes Reqnroll registers
    /// them as, or <c>null</c> when there are none. Each attribute is a scope of its own; the
    /// properties inside one [Scope] are AND-combined, and the scopes are alternatives (OR) that
    /// <see cref="ScopeNormalizer"/> reduces once the type, method and hook-tag scopes are combined.
    /// </summary>
    /// <remarks>
    /// <paramref name="unresolved"/> is set when any <c>Tag</c>, <c>Feature</c> or <c>Scenario</c>
    /// value cannot be evaluated. The returned scopes leave that value out and are therefore wider
    /// than the real ones, so the caller marks the binding rather than relying on them.
    /// </remarks>
    private static IReadOnlyList<ScopeSpec> ReadScopeAttributes(SyntaxList<AttributeListSyntax> attributeLists,
        out bool unresolved)
    {
        unresolved = false;
        var scopes = new List<ScopeSpec>();
        foreach (var attribute in EnumerateAttributes(attributeLists))
        {
            if (GetAttributeName(attribute) != "Scope")
                continue;

            scopes.Add(ReadScopeAttribute(attribute, out var scopeUnresolved));
            unresolved |= scopeUnresolved;
        }

        return scopes.Count == 0 ? null : scopes;
    }

    private static ScopeSpec ReadScopeAttribute(AttributeSyntax attribute, out bool unresolved)
    {
        unresolved = false;
        string tag = null, feature = null, scenario = null;
        if (attribute.ArgumentList != null)
        {
            foreach (var argument in attribute.ArgumentList.Arguments)
            {
                var name = argument.NameEquals?.Name.Identifier.Text;
                if (name is not ("Tag" or "Feature" or "Scenario"))
                    continue;

                var value = ReadString(argument.Expression);
                unresolved |= value.IsUnresolved;
                switch (name)
                {
                    case "Tag":
                        tag = value.Value;
                        break;
                    case "Feature":
                        feature = value.Value;
                        break;
                    case "Scenario":
                        scenario = value.Value;
                        break;
                }
            }
        }

        return new ScopeSpec(tag, feature, scenario);
    }

    /// <summary>
    /// Combines the type-level and method-level [Scope] attributes. Reqnroll registers one binding
    /// per scope over <c>typeScopes.Concat(methodScopes)</c> (<c>BindingSourceProcessor.ProcessMethod</c>),
    /// so a class-level and a method-level [Scope] are alternatives (OR), not a conjunction.
    /// </summary>
    private static IReadOnlyList<ScopeSpec> CombineScopeAlternatives(IReadOnlyList<ScopeSpec> typeScopes,
        IReadOnlyList<ScopeSpec> methodScopes)
    {
        if (typeScopes == null)
            return methodScopes;
        if (methodScopes == null)
            return typeScopes;

        return typeScopes.Concat(methodScopes).ToArray();
    }

    /// <summary>
    /// A hook applies when the scenario matches any of the method/type [Scope] alternatives or carries
    /// one of the tags listed on the hook attribute: Reqnroll appends each hook tag to the method's
    /// scopes as a further scope of its own (<c>BindingSourceProcessor.ProcessHookAttribute</c>), so the
    /// hook's tags are alternatives to the [Scope]s, not restricted by them.
    /// </summary>
    private static IReadOnlyList<ScopeSpec> CombineWithHookTags(IReadOnlyList<ScopeSpec> methodScopes,
        IReadOnlyList<string> hookTags)
    {
        if (hookTags.Count == 0)
            return methodScopes;

        var tagScopes = hookTags.Select(tag => new ScopeSpec(tag, null, null));
        return (methodScopes ?? Array.Empty<ScopeSpec>()).Concat(tagScopes).ToArray();
    }

    /// <summary>
    /// Builds the binding scope from the scopes Reqnroll would register for one attribute, using the
    /// same <see cref="ScopeNormalizer"/> the connector import uses so both discovery paths produce
    /// the same scope for the same source.
    /// </summary>
    private static BindingScope BuildScope(IReadOnlyList<ScopeSpec> scopes) =>
        scopes == null ? null : ScopeNormalizer.Build(scopes, TagExpressionParser);


#nullable enable
    /// <summary>
    /// Locates the string-literal argument of a binding attribute at the given source position
    /// and attribute index, and returns information about its token. Returns <c>null</c> when
    /// the argument is not a literal string expression (e.g. a constant reference or nameof).
    /// </summary>
    public async Task<AttributeStringInfo?> GetAttributeStringInfo(
        CSharpStepDefinitionFile file,
        int methodLine,
        int methodColumn,
        int attributeIndex,
        string expression)
    {
        var rootNode = await file.Content.GetRootAsync();

        var methods = rootNode
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>();

        foreach (var method in methods)
        {
            var pos = method.Identifier.GetLocation().GetLineSpan().StartLinePosition;
            if (pos.Line != methodLine - 1)
                continue;
            // Column check is intentionally omitted: the connector stores the method
            // declaration start column, not the method identifier position, so an exact
            // match would fail. The caller already disambiguates via attributeIndex.

            var attributes = EnumerateAttributes(method.AttributeLists).ToList();
            if (attributeIndex < 0 || attributeIndex >= attributes.Count)
                return null;

            var attribute = attributes[attributeIndex];
            if (attribute.ArgumentList == null)
                return null;

            var literalArgument = attribute.ArgumentList.Arguments
                .Select(a => a.Expression)
                .OfType<LiteralExpressionSyntax>()
                .FirstOrDefault(e => e.IsKind(SyntaxKind.StringLiteralExpression));

            if (literalArgument == null)
                return null;

            return new AttributeStringInfo(
                literalArgument.Token.Span,
                literalArgument.Token.Kind(),
                literalArgument.Token.Text);
        }

        return null;
    }
}
