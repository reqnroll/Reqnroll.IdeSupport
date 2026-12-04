#nullable disable
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Connector.Models;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.CSharp;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Core.Rename;
using Reqnroll.IdeSupport.LSP.Core.TagExpressions;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Reqnroll.IdeSupport.LSP.Core.Bindings;

/// <summary>
/// Converts the wire-format <see cref="StepDefinition"/>/<see cref="Hook"/> DTOs received from
/// the connector into <see cref="ProjectStepDefinitionBinding"/>/<see cref="ProjectHookBinding"/>
/// instances, resolving indexed source-file/type-name references and de-duplicating shared
/// <see cref="ProjectBindingImplementation"/> instances by method name.
/// </summary>
public class BindingImporter
{
    private static readonly string[] EmptyParameterTypes = new string[0];
    private readonly Dictionary<ImplementationKey, ProjectBindingImplementation> _implementations = new();

    private readonly IIdeSupportLogger _logger;
    private readonly Dictionary<string, string> _sourceFiles;
    private readonly ReqnrollTagExpressionParser _tagExpressionParser = new();
    private readonly Dictionary<string, string> _typeNames;
    private readonly IFileSystemForIDE _fileSystem;
    private readonly ISourceFileResolver _sourceFileResolver;
    private readonly HashSet<string> _unresolvedSourceFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initializes a new instance of the <see cref="BindingImporter"/> class.</summary>
    /// <param name="sourceFileResolver">
    /// Maps the source paths recorded by discovery onto paths that exist here. Pass a
    /// <see cref="ProjectSourceFileResolver"/> when the project folder is known, which is what lets
    /// a devcontainer- or CI-built PDB's paths be remapped instead of stored as-is. Defaults to
    /// <see cref="LocalOnlySourceFileResolver"/>: existence-checked, never remapped.
    /// </param>
    public BindingImporter(Dictionary<string, string> sourceFiles, Dictionary<string, string> typeNames,
        IIdeSupportLogger logger, IFileSystemForIDE fileSystem, ISourceFileResolver sourceFileResolver = null)
    {
        _sourceFiles = sourceFiles;
        _typeNames = typeNames;
        _logger = logger;
        _fileSystem = fileSystem;
        _sourceFileResolver = sourceFileResolver ?? new LocalOnlySourceFileResolver(fileSystem);
    }

    /// <summary>
    /// The distinct source paths this importer was given that could not be resolved to a file on
    /// this machine, as recorded by discovery. Empty for a locally built project.
    /// </summary>
    /// <remarks>
    /// Reported once per discovery run rather than once per binding: one devcontainer-built
    /// assembly produces one unresolved path per binding <em>file</em> but dozens of bindings, and
    /// a warning per binding would bury the signal it exists to give.
    /// </remarks>
    public IReadOnlyCollection<string> UnresolvedSourceFiles => _unresolvedSourceFiles;

    /// <summary>Parses a C# source file into a syntax tree root, for use with the
    /// <see cref="TryGetAttributeSourceLine(SyntaxNode,string,ScenarioBlock)"/> overload. Callers that
    /// process multiple step definitions from the same file should parse once and reuse the root,
    /// rather than calling <see cref="TryGetAttributeSourceLine(string,string,ScenarioBlock,IFileSystemForIDE)"/>
    /// (which parses the file itself) per step definition.
    /// Returns null when the file cannot be read or parsed.</summary>
    /// <param name="sourceFilePath">The C# source file to parse.</param>
    /// <param name="fileSystem">The file system to read it from.</param>
    /// <param name="logger">
    /// Receives a verbose line with the reason when the file cannot be read or parsed. The caller
    /// decides how loudly to report the missing result; this records why it is missing.
    /// </param>
    public static SyntaxNode TryParseSourceFile(string sourceFilePath, IFileSystemForIDE fileSystem,
        IIdeSupportLogger logger = null)
    {
        try
        {
            if (!fileSystem.File.Exists(sourceFilePath))
            {
                logger?.LogVerbose($"Binding source file '{sourceFilePath}' does not exist; it cannot be parsed.");
                return null;
            }

            var sourceText = fileSystem.File.ReadAllText(sourceFilePath);
            var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(kind: SourceCodeKind.Regular));
            return syntaxTree.GetRoot();
        }
        catch (Exception ex)
        {
            logger?.LogDebugException(ex, $"Could not read or parse binding source file '{sourceFilePath}'.");
            return null;
        }
    }

    /// <summary>Tries to backfill the `attributeSourceLine` for a connector-discovered step definition
    /// by parsing its source file with Roslyn and looking for the binding attribute above the method.
    /// Returns null when the source file cannot be read or no matching attribute is found.</summary>
    public static int? TryGetAttributeSourceLine(string sourceFilePath, string methodName, ScenarioBlock scenarioBlock,
        IFileSystemForIDE fileSystem)
    {
        var root = TryParseSourceFile(sourceFilePath, fileSystem);
        return root == null ? null : TryGetAttributeSourceLine(root, methodName, scenarioBlock);
    }

    /// <summary>Tries to backfill the `attributeSourceLine` for a connector-discovered step definition
    /// against an already-parsed syntax tree root — see <see cref="TryParseSourceFile"/>. Considers
    /// every method with a matching name (not just the first) and, on each, the binding attribute that
    /// registers for <paramref name="scenarioBlock"/> — resolving the attribute name the same way
    /// <see cref="StepDefinitionFileParser"/> does (namespace-qualification and "Attribute" suffix
    /// stripped), so a method carrying both e.g. [Given] and [When] resolves each block to its own
    /// line instead of collapsing onto whichever attribute is scanned first. <see cref="ScenarioBlock.Unknown"/>
    /// matches any binding attribute, for callers that cannot determine the wire type.
    /// Returns null when no matching attribute is found on any candidate method.</summary>
    public static int? TryGetAttributeSourceLine(SyntaxNode root, string methodName, ScenarioBlock scenarioBlock) =>
        TryGetAttributeSourceLine(root, methodName, scenarioBlock, expression: null);

    /// <summary>Same as <see cref="TryGetAttributeSourceLine(SyntaxNode,string,ScenarioBlock)"/>, but when
    /// <paramref name="expression"/> (the connector's expression for the binding) is supplied and the
    /// candidate methods carry several attributes for <paramref name="scenarioBlock"/>, picks the
    /// attribute that belongs to this binding instead of the first one. Backfilling every binding on such a method
    /// with the FIRST attribute's line would point a rename at the wrong
    /// attribute. The attribute is the one whose string literal equals the expression;
    /// failing that, the only one whose literal has the same text around its parameter slots (the
    /// connector's expression can be a regex projection of a Cucumber expression). When neither singles
    /// one out, returns null rather than a line that may belong to a sibling attribute — consumers then
    /// fall back to matching by text. With no <paramref name="expression"/>, or with only one candidate
    /// attribute, the first match is returned as before.</summary>
    /// <remarks>
    /// When <paramref name="identity"/> is supplied, the methods considered are first narrowed to the
    /// one it describes (see <see cref="MethodIdentityMatcher"/>), so an overload or a same-named
    /// method of another class in the file cannot contribute its attributes.
    /// </remarks>
    public static int? TryGetAttributeSourceLine(SyntaxNode root, string methodName, ScenarioBlock scenarioBlock,
        string expression, MethodIdentity identity = null)
    {
        var candidates = new List<(AttributeSyntax Attribute, string Literal)>();

        var candidateMethods = FindMethods(root, methodName, identity);

        foreach (var method in candidateMethods)
        {
            foreach (var attributeList in method.AttributeLists)
            {
                foreach (var attribute in attributeList.Attributes)
                {
                    var attributeName = StepDefinitionFileParser.GetAttributeName(attribute);
                    if (!StepDefinitionFileParser.StepDefinitionAttributes.TryGetValue(attributeName, out var blocks))
                        continue;

                    if (scenarioBlock != ScenarioBlock.Unknown && !blocks.Contains(scenarioBlock))
                        continue;

                    var literal = attribute.ArgumentList?.Arguments
                        .Select(a => a.Expression)
                        .OfType<LiteralExpressionSyntax>()
                        .FirstOrDefault(e => e.IsKind(SyntaxKind.StringLiteralExpression))
                        ?.Token.ValueText;
                    candidates.Add((attribute, literal));
                }
            }
        }

        if (candidates.Count == 0)
            return null;

        if (candidates.Count == 1 || expression == null)
            return LineOf(candidates[0].Attribute);

        var exact = candidates.Where(c => c.Literal == expression).ToList();
        if (exact.Count == 1)
            return LineOf(exact[0].Attribute);
        if (exact.Count > 1)
            return null;

        var sameShape = candidates
            .Where(c => c.Literal != null && StepExpressionParameters.HasSameStaticText(c.Literal, expression))
            .ToList();
        return sameShape.Count == 1 ? LineOf(sameShape[0].Attribute) : null;

        static int LineOf(AttributeSyntax attribute) =>
            attribute.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }

    /// <summary>
    /// Extracts the bare method name from a connector wire-format method reference —
    /// <c>"{DeclaringTypeName}.{MethodName}({ParamTypeNames})"</c>, e.g.
    /// <c>"Steps.SetFirstNumber(Int32)"</c> (see <c>DiscoveryResultTransformer.GetMethodReference</c>
    /// on the connector side) — for comparison against a Roslyn
    /// <see cref="MethodDeclarationSyntax"/>'s <c>Identifier.Text</c>, which is never qualified or
    /// parenthesized. <see cref="TryGetAttributeSourceLine(SyntaxNode,string,ScenarioBlock)"/> and
    /// <see cref="TryGetMethodIdentifierLocation"/> compare by name only and never stripped this
    /// themselves, so passing the raw wire-format reference straight through made both backfills
    /// silently miss on every real connector-discovered binding (they matched only in tests, whose
    /// fixtures used an already-bare method name that never occurs in production).
    /// </summary>
    /// <remarks>
    /// Falls back to the input unchanged when it doesn't look like that shape (no <c>(</c>, or no
    /// <c>.</c> before it) — a wire format that already carries a bare name (existing test fixtures,
    /// or a future format change) round-trips correctly instead of being mangled.
    /// </remarks>
    public static string ExtractBareMethodName(string wireMethodReference)
    {
        if (string.IsNullOrEmpty(wireMethodReference))
            return wireMethodReference;

        var parenIndex = wireMethodReference.IndexOf('(');
        var beforeParen = parenIndex >= 0 ? wireMethodReference.Substring(0, parenIndex) : wireMethodReference;

        var lastDot = beforeParen.LastIndexOf('.');
        return lastDot >= 0 ? beforeParen.Substring(lastDot + 1) : beforeParen;
    }

    /// <summary>
    /// Backfills the exact method-identifier source location for a connector-discovered step
    /// definition — mirrors <see cref="StepDefinitionFileParser"/>'s own AST-based line/column for
    /// Roslyn-discovered bindings (the method identifier's line, not the attribute's, matching
    /// standard "go to definition"/CodeLens-anchor convention). The connector's own wire-format
    /// location is a PDB sequence point, which can land a line or more into the method body rather
    /// than on the declaration itself; this replaces it with the same precise position Roslyn
    /// discovery already uses, once the AST is available for this backfill pass anyway.
    /// Returns null when no method with this name is found (e.g. partial class defined elsewhere,
    /// or the source no longer matches what the connector saw at build time). <paramref name="methodName"/>
    /// must already be a bare method name — see <see cref="ExtractBareMethodName"/> for callers
    /// starting from a connector wire-format method reference.
    /// </summary>
    /// <remarks>
    /// With only a name, the first declaration by that name wins, which is the wrong one for every
    /// overload but the first and for a same-named method of another class in the file. When
    /// <paramref name="identity"/> is supplied, it selects the declaration first (see
    /// <see cref="MethodIdentityMatcher"/>).
    /// </remarks>
    public static (int Line, int Column)? TryGetMethodIdentifierLocation(SyntaxNode root, string methodName,
        MethodIdentity identity = null)
    {
        var method = FindMethods(root, methodName, identity).FirstOrDefault();
        if (method == null)
            return null;

        var pos = method.Identifier.GetLocation().GetLineSpan().StartLinePosition;
        return (pos.Line + 1, pos.Character + 1);
    }

    private static IReadOnlyList<MethodDeclarationSyntax> FindMethods(SyntaxNode root, string methodName,
        MethodIdentity identity) =>
        MethodIdentityMatcher.Narrow(
            root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text == methodName).ToList(),
            identity);

    /// <summary>Returns the source path the connector recorded for a binding -- the "#index" table
    /// entry or the literal path in its raw wire-format source location -- exactly as recorded,
    /// without checking that it exists or mapping it onto this machine. Null when the location is
    /// empty.</summary>
    public string GetRecordedSourcePath(string sourceLocationRaw)
    {
        if (string.IsNullOrWhiteSpace(sourceLocationRaw))
            return null;

        var sourceRef = sourceLocationRaw.Split('|')[0];
        if (sourceRef.StartsWith("#") && _sourceFiles != null &&
            _sourceFiles.TryGetValue(sourceRef.Substring(1), out var resolvedPath))
            sourceRef = resolvedPath;

        return sourceRef;
    }

    /// <summary>Resolves the source file path referenced by a connector-discovered binding's raw
    /// wire-format source location, using the same "#index" table lookup as <see cref="ParseSourceLocation"/>.
    /// Returns null when the location is empty or the referenced/literal file does not exist.</summary>
    public string ResolveSourceFilePath(string sourceLocationRaw)
    {
        var sourceRef = GetRecordedSourcePath(sourceLocationRaw);
        if (sourceRef == null)
            return null;

        // The PDB records the absolute source path from the machine that built the assembly
        // (e.g. a CI runner, a devcontainer, or a plugin built elsewhere), which may not exist on
        // this machine. The resolver gets one chance to map it onto something local; a path it
        // cannot place is treated the same as a missing location.
        return ResolveSourceFile(sourceRef);
    }

    /// <summary>Converts a wire-format step definition DTO into a <see cref="ProjectStepDefinitionBinding"/>, or null if it's invalid.</summary>
    /// <param name="stepDefinition">The wire-format step definition to import.</param>
    /// <param name="attributeSourceLine">The attribute's own source line, when known.</param>
    /// <param name="methodIdentifierLocation">The AST-backfilled method-identifier position, when known.</param>
    /// <param name="scopes">
    /// All the scopes the runtime registered for this attribute (see <see cref="GroupByAttribute(IEnumerable{StepDefinition})"/>),
    /// reduced to one scope by <see cref="ScopeNormalizer"/>; when <see langword="null"/>, the step definition's own
    /// <see cref="StepDefinition.Scope"/> is the only one.
    /// </param>
    public ProjectStepDefinitionBinding ImportStepDefinition(StepDefinition stepDefinition,
        int? attributeSourceLine = null, (int Line, int Column)? methodIdentifierLocation = null,
        IReadOnlyList<StepScope> scopes = null)
    {
        try
        {
            var stepDefinitionType = Enum.TryParse<ScenarioBlock>(stepDefinition.Type, out var parsedHookType)
                ? parsedHookType
                : ScenarioBlock.Unknown;
            var regex = ParseRegex(stepDefinition);
            var sourceLocation = ParseSourceLocation(stepDefinition.SourceLocation);
            var scope = ParseScopes(scopes ?? new[] { stepDefinition.Scope });
            var parameterTypes = ParseParameterTypes(stepDefinition.ParamTypes);

            var identity = ValidIdentityOrNull(stepDefinition.MethodIdentity);
            var implementationKey = ImplementationKey.For(stepDefinition.Method, identity);
            if (!_implementations.TryGetValue(implementationKey, out var implementation))
            {
                // Prefer the AST-backfilled method-identifier location over the connector's own
                // PDB-derived one (see TryGetMethodIdentifierLocation's remarks) when the same
                // backfill pass that resolved it for this method succeeded.
                // WithPosition, not a fresh SourceLocation: rebuilding it through the public
                // constructor would silently re-assert IsResolved, discarding the fact that this
                // binding's file could not be found on this machine.
                if (methodIdentifierLocation.HasValue && sourceLocation != null)
                    sourceLocation = sourceLocation.WithPosition(
                        methodIdentifierLocation.Value.Line, methodIdentifierLocation.Value.Column,
                        sourceLocation.SourceFileEndLine, sourceLocation.SourceFileEndColumn);

                implementation =
                    new ProjectBindingImplementation(stepDefinition.Method, parameterTypes, sourceLocation, identity);
                _implementations.Add(implementationKey, implementation);
            }

            return new ProjectStepDefinitionBinding(stepDefinitionType, regex, scope, implementation,
                stepDefinition.Expression, GetBindingError(stepDefinition.Error, scope, "step definition"),
                attributeSourceLine);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Invalid step definition binding: {ex.Message}");
            return null;
        }
    }

    /// <summary>Converts a wire-format hook DTO into a <see cref="ProjectHookBinding"/>, or null if it's invalid.</summary>
    /// <param name="hook">The wire-format hook to import.</param>
    /// <param name="methodIdentifierLocation">
    /// The AST-backfilled method-identifier position, when the caller resolved and parsed the hook's
    /// source file — see <see cref="TryGetMethodIdentifierLocation"/>. Hooks need the backfill as much as step definitions do:
    /// without it a hook stays anchored on its raw PDB sequence
    /// point (the first executable statement in the body, not the declaration line) and, because the
    /// backfill is also what forces a source path to be resolved, hook navigation is the first
    /// casualty of a foreign-path build.
    /// </param>
    /// <param name="scopes">
    /// All the scopes the runtime registered for this hook (see <see cref="GroupByAttribute(IEnumerable{Hook})"/>); when
    /// <see langword="null"/>, the hook's own <see cref="Hook.Scope"/> is the only one.
    /// </param>
    public ProjectHookBinding ImportHook(Hook hook, (int Line, int Column)? methodIdentifierLocation = null,
        IReadOnlyList<StepScope> scopes = null)
    {
        try
        {
            var hookType = Enum.TryParse<HookType>(hook.Type, out var parsedHookType)
                ? parsedHookType
                : HookType.Unknown;
            var sourceLocation = ParseSourceLocation(hook.SourceLocation);
            var scope = ParseScopes(scopes ?? new[] { hook.Scope });

            var identity = ValidIdentityOrNull(hook.MethodIdentity);
            var implementationKey = ImplementationKey.For(hook.Method, identity);
            if (!_implementations.TryGetValue(implementationKey, out var implementation))
            {
                if (methodIdentifierLocation.HasValue && sourceLocation != null)
                    sourceLocation = sourceLocation.WithPosition(
                        methodIdentifierLocation.Value.Line, methodIdentifierLocation.Value.Column,
                        sourceLocation.SourceFileEndLine, sourceLocation.SourceFileEndColumn);

                implementation =
                    new ProjectBindingImplementation(hook.Method, null, sourceLocation, identity);
                _implementations.Add(implementationKey, implementation);
            }

            return new ProjectHookBinding(implementation, scope, hookType, hook.HookOrder, GetBindingError(hook.Error, scope, "hook"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Invalid hook binding: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The key under which an imported method's <see cref="ProjectBindingImplementation"/> is shared
    /// between the bindings declared on it: the method's exact <see cref="MethodIdentity"/> when the
    /// connector supplied one, its wire <c>Method</c> otherwise.
    /// </summary>
    /// <remarks>
    /// The wire <c>Method</c> carries only the short declaring-type name (<c>Steps.Add(Int32)</c>),
    /// so keying by it alone merges same-named classes from different namespaces into one
    /// implementation, and every binding on the second class inherits the first one's source
    /// location. Exactly one of the two members is set, so a key of one kind never equals a key of
    /// the other.
    /// </remarks>
    private readonly record struct ImplementationKey(MethodIdentity Identity, string Method)
    {
        public static ImplementationKey For(string method, MethodIdentity identity) =>
            identity == null ? new ImplementationKey(null, method) : new ImplementationKey(identity, null);
    }

    /// <summary>
    /// Returns <paramref name="identity"/> when both its parts are present and the ID names a method,
    /// <see langword="null"/> otherwise: a malformed identity is treated as no identity, never trusted.
    /// </summary>
    private static MethodIdentity ValidIdentityOrNull(MethodIdentity identity) =>
        identity != null &&
        !string.IsNullOrWhiteSpace(identity.AssemblyIdentity) &&
        identity.DocumentationCommentId != null &&
        identity.DocumentationCommentId.StartsWith("M:", StringComparison.Ordinal) &&
        identity.DocumentationCommentId.Length > 2
            ? identity
            : null;

    private string GetBindingError(string error, BindingScope scope, string bindingType)
    {
        if (!string.IsNullOrWhiteSpace(error))
            return $"Invalid {bindingType}: {error}";
        if (!string.IsNullOrWhiteSpace(scope?.Error))
            return $"Invalid scope for {bindingType}: {scope.Error}";
        return null;
    }

    private static Regex ParseRegex(StepDefinition stepDefinition) =>
        string.IsNullOrEmpty(stepDefinition.Regex)
            ? null
            : new Regex(stepDefinition.Regex, RegexOptions.CultureInvariant);

    private string[] ParseParameterTypes(string paramTypes)
    {
        if (string.IsNullOrWhiteSpace(paramTypes))
            return EmptyParameterTypes;

        var parts = paramTypes.Split('|');
        return parts.Select(ParseParameterType).ToArray();
    }

    private string ParseParameterType(string paramType)
    {
        paramType = paramType.Trim();

        if (TypeShortcuts.FromShortcut.TryGetValue(paramType, out var shortcutTypeName))
            return shortcutTypeName;

        if (paramType.StartsWith("#") && _typeNames != null)
            if (_typeNames.TryGetValue(paramType.Substring(1), out var typeNameAtIndex))
                paramType = typeNameAtIndex;

        return paramType;
    }

    private SourceLocation ParseSourceLocation(string sourceLocation)
    {
        if (string.IsNullOrWhiteSpace(sourceLocation))
            return null;
        var parts = sourceLocation.Split('|');
        if (parts.Length <= 1 || !int.TryParse(parts[1], out var line))
            line = 1;
        if (parts.Length <= 2 || !int.TryParse(parts[2], out var column))
            column = 1;
        int? endLineOrNull = null;
        if (parts.Length > 3 && int.TryParse(parts[3], out var endLine))
            endLineOrNull = endLine;
        int? endColumnOrNull = null;
        if (parts.Length > 4 && int.TryParse(parts[4], out var endColumn))
            endColumnOrNull = endColumn;

        string sourceFile = parts[0];
        if (sourceFile.StartsWith("#") && _sourceFiles != null)
            if (_sourceFiles.TryGetValue(sourceFile.Substring(1), out var sourceFileAtIndex))
                sourceFile = sourceFileAtIndex;

        // Resolve here, once, rather than at each use site: this is the only place that sees the
        // recorded path before anything downstream can turn it into a navigation target, and the
        // only place with the project context needed to remap it. Storing a
        // foreign path verbatim would leave every consumer handing it to the IDE unchecked.
        var resolved = ResolveSourceFile(sourceFile);
        return resolved != null
            ? SourceLocation.Resolved(resolved, sourceFile, line, column, endLineOrNull, endColumnOrNull)
            : SourceLocation.Unresolved(sourceFile, line, column, endLineOrNull, endColumnOrNull);
    }

    /// <summary>Resolves one recorded source path, remembering the ones that could not be placed.</summary>
    private string ResolveSourceFile(string recordedPath)
    {
        if (string.IsNullOrWhiteSpace(recordedPath))
            return null;

        var resolved = _sourceFileResolver.Resolve(recordedPath);
        if (resolved == null)
            _unresolvedSourceFiles.Add(recordedPath);

        return resolved;
    }

    private BindingScope ParseScopes(IEnumerable<StepScope> scopes)
    {
        var specs = scopes.Select(scope => scope == null
            ? null
            : new ScopeSpec(scope.Tag, scope.FeatureTitle, scope.ScenarioTitle, scope.Error)).ToList();
        var bindingScope = ScopeNormalizer.Build(specs, _tagExpressionParser);
        if (bindingScope?.Error != null)
            _logger.LogVerbose($"Invalid scope: {bindingScope.Error}");
        return bindingScope;
    }

    /// <summary>
    /// Groups the connector's step definitions into one entry per attribute. The runtime registers one
    /// binding per scope (<c>BindingSourceProcessor.ApplyForScope</c>), so an attribute with several
    /// scopes arrives as several otherwise identical DTOs; this pairs the first of them with all of
    /// their scopes, for <see cref="ImportStepDefinition"/> to reduce with <see cref="ScopeNormalizer"/>.
    /// The wire format carries no attribute ordinal, so textually identical attributes on one method
    /// are one group (they already share one <see cref="BindingId"/>).
    /// </summary>
    public static IReadOnlyList<AttributeGroup<StepDefinition>> GroupByAttribute(IEnumerable<StepDefinition> stepDefinitions) =>
        Group(stepDefinitions, sd => sd.Scope,
            sd => new object[] { sd.Type, sd.Regex, sd.Method, sd.ParamTypes, sd.Expression, sd.Error, sd.SourceLocation, sd.MethodIdentity });

    /// <summary>The hook counterpart of <see cref="GroupByAttribute(IEnumerable{StepDefinition})"/>.</summary>
    public static IReadOnlyList<AttributeGroup<Hook>> GroupByAttribute(IEnumerable<Hook> hooks) =>
        Group(hooks, hook => hook.Scope,
            hook => new object[] { hook.Type, hook.HookOrder, hook.Method, hook.Error, hook.SourceLocation, hook.MethodIdentity });

    private static IReadOnlyList<AttributeGroup<T>> Group<T>(IEnumerable<T> items, Func<T, StepScope> scopeOf,
        Func<T, object[]> keyOf)
    {
        var groups = new List<(T First, List<StepScope> Scopes)>();
        var indexByKey = new Dictionary<string, int>();
        foreach (var item in items)
        {
            var key = string.Join("\u001F", keyOf(item).Select(part => part?.ToString() ?? "\u0000"));
            if (!indexByKey.TryGetValue(key, out var index))
            {
                index = groups.Count;
                indexByKey.Add(key, index);
                groups.Add((item, new List<StepScope>()));
            }

            groups[index].Scopes.Add(scopeOf(item));
        }

        return groups.Select(group => new AttributeGroup<T>(group.First, group.Scopes)).ToArray();
    }
}

/// <summary>
/// One binding attribute as the connector reported it: the first of its (otherwise identical) wire
/// DTOs plus the scope of every DTO, <see langword="null"/> entries standing for an unscoped one.
/// </summary>
/// <param name="Binding">The first DTO of the attribute.</param>
/// <param name="Scopes">The scope of each DTO, in wire order.</param>
public sealed record AttributeGroup<T>(T Binding, IReadOnlyList<StepScope> Scopes);
