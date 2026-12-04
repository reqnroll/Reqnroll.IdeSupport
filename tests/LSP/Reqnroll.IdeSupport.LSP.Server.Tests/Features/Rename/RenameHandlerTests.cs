using System.Text.RegularExpressions;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Core.Rename;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Features.Rename;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Hosting;
using Reqnroll.IdeSupport.LSP.Server.Registry;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Tagging;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Features.Rename;

public class StepRenameHandlerTests
{
    private readonly IBindingMatchService          _matchService   = Substitute.For<IBindingMatchService>();
    private readonly ILspWorkspaceScopeManager     _scopeManager   = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly IProjectBindingRegistryLookup _registryLookup = Substitute.For<IProjectBindingRegistryLookup>();
    private readonly IIdeSupportLogger               _logger         = Substitute.For<IIdeSupportLogger>();
    private readonly IDocumentBufferService         _documentBuffer = Substitute.For<IDocumentBufferService>();
    private readonly ICSharpFileTextCache          _csharpFileTextCache = new CSharpFileTextCache();
    private readonly ICSharpBindingDiscoveryService _csharpDiscoveryService = Substitute.For<ICSharpBindingDiscoveryService>();
    private readonly ILanguageServerFacade         _languageServer = Substitute.For<ILanguageServerFacade>();
    private readonly ClientIdeContext              _clientIdeContext = new(ide: null);
    private readonly IFileSystemForIDE             _fileSystem = new FileSystemForIDE();
    private readonly IDocumentGenerations          _documentGenerations = new DocumentGenerations();
    private readonly IGherkinDocumentTaggerService _taggerService = Substitute.For<IGherkinDocumentTaggerService>();

    private static readonly DocumentUri CsUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");
    private static string CsPath => CsUri.GetFileSystemPath();

    public StepRenameHandlerTests()
    {
        // No project owners → FindUsages is called with a null filter and there are
        // no feature-side edits; the tests focus on the generated C# attribute edit.
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
                     .Returns(Array.Empty<LspReqnrollProject>());
        // The step-definition file itself belongs to a workspace project: a rename refuses any
        // binding declared outside the projects open in the IDE.
        _scopeManager.ResolveOwners(Arg.Is<DocumentUri>(u => u.GetFileSystemPath() == CsPath))
                     .Returns(new[] { MakeTestProject() });
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(System.Array.Empty<StepBindingMatch>());

        // The client defaults to non-VS (ClientIdeContext with ide: null), so the
        // workspace/applyEdit push (VS-only) is not exercised unless a test
        // opts in via CreateSutForVisualStudio.
        var fakeReturns = Substitute.For<IResponseRouterReturns>();
        fakeReturns.Returning<ApplyWorkspaceEditResponse>(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ApplyWorkspaceEditResponse { Applied = true }));
        _languageServer.SendRequest(Arg.Any<string>(), Arg.Any<ApplyWorkspaceEditParams>())
            .Returns(fakeReturns);
    }

    private RenameHandler CreateSut() =>
        new(_matchService, _scopeManager, _registryLookup, _logger, _documentBuffer,
            _csharpFileTextCache, _csharpDiscoveryService, _languageServer, _clientIdeContext, _fileSystem, _documentGenerations, _taggerService);

    private RenameHandler CreateSutForVisualStudio() =>
        new(_matchService, _scopeManager, _registryLookup, _logger, _documentBuffer,
            _csharpFileTextCache, _csharpDiscoveryService, _languageServer, new ClientIdeContext("visualstudio"), _fileSystem, _documentGenerations, _taggerService);

    private RenameHandler CreateSutWithTelemetry(ILspTelemetryService telemetry) =>
        new(_matchService, _scopeManager, _registryLookup, _logger, _documentBuffer,
            _csharpFileTextCache, _csharpDiscoveryService, _languageServer, _clientIdeContext, _fileSystem, _documentGenerations, _taggerService, telemetry);

    // reqnroll/renameTargets is handled by the separate RenameTargetsHandler class;
    // it shares no session state with RenameHandler, so a freshly-composed instance over the
    // same substitute fields is equivalent to whatever DI would wire up.
    private RenameTargetsHandler CreateTargetsSut() =>
        new(_registryLookup,
            new RenameBindingResolver(_matchService, _scopeManager, new RenameSessionManager(), _logger),
            new CSharpAttributeLiteralResolver(_csharpFileTextCache, _documentBuffer, _logger, _fileSystem));

    private void SetupBuffer(string csText)
    {
        _documentBuffer
            .TryGet(Arg.Any<DocumentUri>(), out Arg.Any<DocumentBuffer?>())
            .Returns(ci =>
            {
                ci[1] = new DocumentBuffer(CsUri, 1, csText);
                return true;
            });
    }

    private void SetupBuffers(params (DocumentUri Uri, string Text)[] buffers)
    {
        var map = buffers.ToDictionary(b => b.Uri.ToString(), b => b.Text);
        _documentBuffer
            .TryGet(Arg.Any<DocumentUri>(), out Arg.Any<DocumentBuffer?>())
            .Returns(ci =>
            {
                var u = (DocumentUri)ci[0];
                if (map.TryGetValue(u.ToString(), out var text))
                {
                    ci[1] = new DocumentBuffer(u, 1, text);
                    return true;
                }
                ci[1] = null;
                return false;
            });
    }

    // ── Change-annotation negotiation ───────────────────────────────
    // By default _languageServer.ClientSettings is unstubbed (null), which HandleRenameAsync
    // treats as "no annotation support" — the existing tests above exercise that fallback
    // path implicitly. Call this to opt a test into the annotated DocumentChanges shape.
    private void SetChangeAnnotationSupport(bool documentChanges, bool changeAnnotationSupport)
    {
        _languageServer.ClientSettings.Returns(new InitializeParams
        {
            Capabilities = new ClientCapabilities
            {
                Workspace = new WorkspaceClientCapabilities
                {
                    WorkspaceEdit = new Supports<WorkspaceEditCapability?>(true, new WorkspaceEditCapability
                    {
                        DocumentChanges = documentChanges,
                        ChangeAnnotationSupport = changeAnnotationSupport
                            ? new WorkspaceEditSupportCapabilitiesChangeAnnotationSupport()
                            : null
                    })
                }
            }
        });
    }

    private static ProjectStepDefinitionBinding MakeBinding(
        ScenarioBlock type,
        Regex         regex,
        string?       specifiedExpression,
        int           line,
        int           column = 9,
        ProjectBindingImplementation? sharedImpl = null,
        string        method = "Steps.M()",
        int?          attributeSourceLine = null)
    {
        var impl = sharedImpl ?? new ProjectBindingImplementation(
            method, null, new SourceLocation(CsPath, line, column));
        return new ProjectStepDefinitionBinding(type, regex, null, impl, specifiedExpression,
            attributeSourceLine: attributeSourceLine);
    }

    private static RenameParams RenameAt(int line, int character, string newName) =>
        new()
        {
            TextDocument = new TextDocumentIdentifier { Uri = CsUri },
            Position     = new Position(line, character),
            NewName      = newName
        };

    /// <summary>
    /// Reports back that the client applied (or discarded) the edit — which is what commits or
    /// drops the cache updates the rename staged. Nothing reaches the binding
    /// registry or match cache until this arrives.
    /// </summary>
    private static Task ConfirmAppliedAsync(RenameHandler sut, DocumentUri uri, bool applied = true) =>
        sut.HandleRenameAppliedAsync(
            new RenameAppliedParams { Uri = uri, Applied = applied }, CancellationToken.None);

    /// <summary>
    /// Retries <paramref name="assertion"/> until it passes or <paramref name="timeoutMs"/> elapses.
    /// Needed only for Visual Studio's <c>workspace/applyEdit</c> push, which is deliberately
    /// fire-and-forget so the rename response is sent first.
    /// </summary>
    private static async Task EventuallyAsync(Action assertion, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            try
            {
                assertion();
                return;
            }
            catch when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
        }
    }

    // ── The F16 defect: registry expression is a discovery projection (regex), not the
    //    source literal (Cucumber expression). The attribute must still be located and
    //    edited even though `binding.Expression` does not equal the source string. ──────

    [Fact]
    public async Task Rename_edits_source_literal_even_when_registry_expression_is_a_regex_projection()
    {
        // Source uses a Cucumber expression …
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +          // 0-based line 6
            "        public void GivenTheFirstNumberIs(int number) { }\n" + // 0-based line 7
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        // … but the registry carries the regex projection produced by discovery.
        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);                                  // 1-based method line
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        // Position-based resolution: request maps to the binding's (line 8, col 9).
        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("\"the renamed number is {int}\"");
        edits[0].Range.Start.Line.Should().Be(6, "the attribute literal lives on 0-based line 6");
    }
    // ── The attribute literal must be re-emitted in its ORIGINAL form — a
    //    verbatim @"…" literal keeps its @ prefix (embedded quotes doubled), a regular
    //    literal re-escapes backslashes and quotes — and the edited source must still be
    //    valid C#. Emitting a bare "…" over the token's full span would drop the @ prefix
    //    (invalid escape: compile error) and emit escaped quotes unescaped (corrupting
    //    literals like "click \"OK\""). ──────────────────────────

    private static string ApplyRenameEditToLiteral(string csText, string editNewText)
    {
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(csText);
        var literal = tree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>()
            .First(e => e.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression);
        var edited = tree.GetText().WithChanges(
            new Microsoft.CodeAnalysis.Text.TextChange(literal.Token.Span, editNewText)).ToString();

        // "then compile the result": the edited source must parse with zero diagnostics
        // and the attribute's VALUE must be the renamed expression.
        var newTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(edited);
        newTree.GetDiagnostics().Should().BeEmpty("the edited attribute must still be valid C#");
        var newLiteral = newTree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>()
            .First(e => e.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression);
        return newLiteral.Token.ValueText;
    }

    [Fact]
    public async Task Rename_preserves_verbatim_prefix_of_a_regex_attribute_literal()
    {
        // A verbatim literal is the idiomatic way to write a regex binding; dropping its
        // @ prefix turned @"I have (\d+) cukes" into "I have (\d+) cukes" — an
        // unrecognized escape sequence and a compile error.
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(@\"I have (\\d+) cukes\")]\n" +   // 0-based line 6
            "        public void GivenIHaveCukes(int count) { }\n" + // 0-based line 7
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex(@"I have (\d+) cukes"),
            specifiedExpression: "I have (\\d+) cukes",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: @"I have (\d+) gourds"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be(@"@""I have (\d+) gourds""",
            "the verbatim @ prefix must be re-emitted over the full token span");

        var valueText = ApplyRenameEditToLiteral(csText, edits[0].NewText);
        valueText.Should().Be(@"I have (\d+) gourds");
    }

    [Fact]
    public async Task Rename_reescapes_embedded_quotes_in_a_verbatim_attribute_literal()
    {
        // Embedded quotes are doubled inside verbatim literals; the renamed expression must
        // be re-doubled on the way out, not emitted raw.
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(@\"click \"\"OK\"\" to confirm\")]\n" +   // 0-based line 6
            "        public void ClickOk() { }\n" +                     // 0-based line 7
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex(@"click ""OK"" to confirm"),
            specifiedExpression: "click \"OK\" to confirm",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "click \"CANCEL\" to confirm"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("@\"click \"\"CANCEL\"\" to confirm\"",
            "quotes inside a verbatim literal are doubled, and the @ prefix is kept");

        var valueText = ApplyRenameEditToLiteral(csText, edits[0].NewText);
        valueText.Should().Be("click \"CANCEL\" to confirm");
    }

    [Fact]
    public async Task Rename_reescapes_backslashes_in_a_regular_attribute_literal()
    {
        // A regular (non-verbatim) literal's backslashes must be re-escaped on the way out;
        // emitting the raw ValueText left "(\d+)" as "(\d+)" — invalid escape.
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"I have (\\\\d+) cukes\")]\n" +   // 0-based line 6
                        "        public void GivenIHaveCukes(int count) { }\n" + // 0-based line 7
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex(@"I have (\d+) cukes"),
            specifiedExpression: "I have (\\d+) cukes",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: @"I have (\d+) ponies"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("\"I have (\\\\d+) ponies\"",
            "the backslash in (\\d+) must be re-escaped in the regular literal");

        var valueText = ApplyRenameEditToLiteral(csText, edits[0].NewText);
        valueText.Should().Be(@"I have (\d+) ponies");
    }

    [Fact]
    public async Task Rename_reescapes_escaped_quotes_in_a_regular_attribute_literal()
    {
        // \" inside a regular literal must come back as \" — emitting the
        // unescaped ValueText would produce "click "OK"" and a broken token.
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"click \\\"OK\\\" to confirm\")]\n" + // 0-based line 6
            "        public void ClickOk() { }\n" +                      // 0-based line 7
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex(@"click ""OK"" to confirm"),
            specifiedExpression: "click \"OK\" to confirm",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "click \"CANCEL\" to confirm"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("\"click \\\"CANCEL\\\" to confirm\"",
            "quotes inside a regular literal are re-escaped");

        var valueText = ApplyRenameEditToLiteral(csText, edits[0].NewText);
        valueText.Should().Be("click \"CANCEL\" to confirm");
    }

    // ── Regression guard: picking the "nearest candidate method" purely by
    //    Math.Abs(line distance) to the registry's (possibly stale) recorded method line cannot
    //    distinguish two different same-type step methods declared close together. A
    //    binding's AttributeSourceLine — the AST-derived exact attribute line also used
    //    elsewhere (ProjectBindingRegistry.CoversQuery, RenameBindingResolver) — must be
    //    matched exactly first, so the correct attribute is edited even when the recorded method
    //    line has drifted and would otherwise point the "nearest" search at the wrong method. ──

    [Fact]
    public async Task Rename_uses_exact_attribute_line_not_nearest_method_when_two_same_type_methods_are_close()
    {
        const string csText =
            "using Reqnroll;\n" +                                     // line 1
            "namespace N\n" +                                         // 2
            "{\n" +                                                   // 3
            "    [Binding]\n" +                                       // 4
            "    public class Steps\n" +                              // 5
            "    {\n" +                                               // 6
            "        [Given(\"the first number is {int}\")]\n" +      // 7 (0-based line 6)
            "        public void GivenTheFirstNumberIs(int p0) { }\n" + // 8
            "\n" +                                                    // 9
            "        [Given(\"the second num is {int}\")]\n" +        // 10 (0-based line 9)
            "        public void GivenTheSecondNumIs(int p0) { }\n" + // 11
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        // Recorded method line (9) is stale — closer to the FIRST method's real line (8) than to
        // the SECOND method's real line (11) — but AttributeSourceLine (10) still points at the
        // correct, current attribute for "the second num" binding.
        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the second num is (.*)$"),
            specifiedExpression: "the second num is {int}",
            line: 9, column: 9,
            attributeSourceLine: 10);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 9, character: 8, newName: "the renamed num is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("\"the renamed num is {int}\"");
        edits[0].Range.Start.Line.Should().Be(9,
            "the SECOND method's attribute literal, not the nearer-by-line first method's");
    }

    // ── The server self-refreshes the C# binding registry for the edited .cs file
    //    directly (no round-trip through a client didChange notification), and pushes a
    //    workspace/applyEdit request only when talking to VS — the client whose custom
    //    interception pipe swallows the textDocument/rename response before VS's built-in LSP
    //    client can apply it. Other clients (e.g. VS Code) apply the returned WorkspaceEdit
    //    natively and must not also receive the push, or the edit would be applied twice. ──────

    [Fact]
    public async Task Rename_self_refreshes_the_csharp_binding_registry_with_the_edited_content()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var sut = CreateSut();
        var result = await sut.HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();

        // Staged, not committed: until the client says it applied the edit, the registry must
        // still describe the pre-rename source (a premature commit would corrupt the registry if the edit is then discarded).
        await _csharpDiscoveryService.DidNotReceive().UpdateFromSourceAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());

        await ConfirmAppliedAsync(sut, CsUri);

        await _csharpDiscoveryService.Received(1).UpdateFromSourceAsync(
            CsUri,
            Arg.Is<string>(t => t.Contains("\"the renamed number is {int}\"")),
            isOpen: false,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rename_from_visual_studio_pushes_workspace_applyEdit()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSutForVisualStudio().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();

        // Pushed *after* the response, not during it — so this is eventual, not
        // synchronous. Pushing from inside the request is what let the edit's own didOpen cancel
        // that request with ContentModified.
        await EventuallyAsync(() => _languageServer.Received(1).SendRequest(
            "workspace/applyEdit", Arg.Any<ApplyWorkspaceEditParams>()));
    }

    [Fact]
    public async Task Rename_from_visual_studio_returns_an_empty_edit_so_the_push_is_the_only_apply()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        ApplyWorkspaceEditParams? pushed = null;
        _languageServer.SendRequest("workspace/applyEdit", Arg.Do<ApplyWorkspaceEditParams>(p => pushed = p));

        var result = await CreateSutForVisualStudio().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        // VS's native rename client (F2) applies whatever the response carries, and the server
        // pushes the same edit via workspace/applyEdit for the Rename Step command's benefit —
        // returning the real edit here made VS apply it twice and corrupt every touched file.
        // The response must therefore be empty for VS; the push carries the actual edit.
        result.Should().NotBeNull();
        result!.Changes.Should().BeNull();
        result.DocumentChanges.Should().BeNull();

        await EventuallyAsync(() => pushed.Should().NotBeNull());
        var pushedEdits = pushed!.Edit.DocumentChanges is { } docChanges
            ? docChanges.Where(c => c.IsTextDocumentEdit).SelectMany(c => c.TextDocumentEdit!.Edits)
            : pushed.Edit.Changes!.Values.SelectMany(e => e);
        pushedEdits.Should().ContainSingle(e => e.NewText.Contains("the renamed number is {int}"));
    }

    [Fact]
    public async Task Rename_does_not_refresh_caches_when_VS_rejects_the_edit()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        // Override the default "Applied = true" fixture stub with a rejection.
        var rejectedReturns = Substitute.For<IResponseRouterReturns>();
        rejectedReturns.Returning<ApplyWorkspaceEditResponse>(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ApplyWorkspaceEditResponse { Applied = false, FailureReason = "locked" }));
        _languageServer.SendRequest(Arg.Any<string>(), Arg.Any<ApplyWorkspaceEditParams>())
            .Returns(rejectedReturns);

        var sut = CreateSutForVisualStudio();
        var result = await sut.HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        // The rename response is returned before the push is even sent, so a VS
        // rejection cannot be turned into an RpcErrorException —
        // there is no in-flight request left to fail. It is logged instead, and the staged cache
        // updates are dropped, which is the part that keeps server state matching reality.
        result.Should().NotBeNull();

        await EventuallyAsync(() => _languageServer.Received(1).SendRequest(
            "workspace/applyEdit", Arg.Any<ApplyWorkspaceEditParams>()));

        await _csharpDiscoveryService.DidNotReceive().UpdateFromSourceAsync(
            Arg.Any<DocumentUri>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        _matchService.DidNotReceive().InvalidateAllForDocument(Arg.Any<string>());
    }

    // ── Every textDocument/rename failure path throws an RpcErrorException carrying
    //    a human-readable message instead of returning null — unlike prepareRename, where null is
    //    the LSP-spec-sanctioned "not renameable here" and stays a silent no-op. ────────────────

    [Fact]
    public async Task Rename_throws_when_the_project_registry_is_invalid()
    {
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>()).Returns(ProjectBindingRegistry.Invalid);

        var act = () => CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Be("The project is not initialized yet");
    }

    [Fact]
    public async Task Rename_throws_when_no_binding_resolves_at_the_cursor()
    {
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(Array.Empty<ProjectStepDefinitionBinding>()));

        var act = () => CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Be("No step definition found at this position");
    }

    [Fact]
    public async Task Rename_throws_with_the_validator_message_on_a_parameter_count_mismatch()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is {int}",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        // The new name drops the {int} parameter entirely — Rule 4 (parameter count mismatch).
        var act = () => CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number"),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Be("Parameter count mismatch");
        exception.Which.Error.Should().Be("rename", "the error data should carry the ValidationError.Scope");
    }

    [Fact]
    public async Task Rename_from_non_visual_studio_client_does_not_push_workspace_applyEdit()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the renamed number is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        _languageServer.DidNotReceive().SendRequest(
            "workspace/applyEdit", Arg.Any<ApplyWorkspaceEditParams>());
    }

    // ── Multiple same-type attributes on one method are disambiguated by the resolved
    //    binding's expression, not by source position. ─────────────────────────────────

    [Fact]
    public async Task Rename_multi_attribute_method_edits_only_the_selected_attribute_literal()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"alpha {int}\")]\n" +    // 0-based line 6
            "        [Given(\"beta {int}\")]\n" +     // 0-based line 7
            "        public void M(int x) { }\n" +    // 0-based line 8 → 1-based 9
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var impl = new ProjectBindingImplementation("Steps.M()", null, new SourceLocation(CsPath, 9, 9));
        var alpha = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex("^alpha (.*)$"), null, impl, "alpha {int}");
        var beta = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex("^beta (.*)$"), null, impl, "beta {int}");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { alpha, beta }));

        var sut = CreateSut();

        // Pick the second attribute (beta) on this method.
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = CsUri.ToString(), Version = 0, AttributeIndex = 1 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            RenameAt(line: 8, character: 8, newName: "gamma {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("\"gamma {int}\"");
        edits[0].Range.Start.Line.Should().Be(7, "the selected (beta) attribute literal is on 0-based line 7");
    }

    // ── When a method carries several same-type attributes and none of them can be
    //    identified as the binding's own (a connector-discovered binding without an attribute
    //    line whose expression no longer matches the source), the rename must fail with a
    //    message instead of rewriting the method's first attribute. ─────────────────────────

    [Fact]
    public async Task Rename_throws_instead_of_rewriting_the_first_attribute_when_the_attribute_literal_is_ambiguous()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"alpha {int}\")]\n" +    // 0-based line 6
            "        [Given(\"beta {int}\")]\n" +     // 0-based line 7
            "        public void M(int x) { }\n" +    // 0-based line 8 → 1-based 9
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        // Stale registry expression (the source was edited since the last build): it matches
        // neither attribute, and there is no attribute line to fall back on.
        var impl = new ProjectBindingImplementation("Steps.M()", null, new SourceLocation(CsPath, 9, 9));
        var stale = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex("^gamma (.*)$"), null, impl, "gamma {int}");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { stale }));

        var act = () => CreateSut().HandleRenameAsync(
            RenameAt(line: 8, character: 8, newName: "delta {int}"),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Contain("several");
    }

    // ── A disambiguation session names WHICH binding was picked, so the rename
    //    finds that same binding again even if the candidate list has since been rebuilt — and
    //    refuses to guess when it is gone, rather than silently renaming a different step. ─────

    private const string TwoAttributesCsText =
        "using Reqnroll;\n" +
        "namespace N\n" +
        "{\n" +
        "    [Binding]\n" +
        "    public class Steps\n" +
        "    {\n" +
        "        [Given(\"alpha {int}\")]\n" +    // 0-based line 6
        "        [Given(\"beta {int}\")]\n" +     // 0-based line 7
        "        public void M(int x) { }\n" +    // 0-based line 8 → 1-based 9
        "    }\n" +
        "}\n";

    private static (ProjectStepDefinitionBinding Alpha, ProjectStepDefinitionBinding Beta) TwoAttributeBindings()
    {
        var impl = new ProjectBindingImplementation("Steps.M()", null, new SourceLocation(CsPath, 9, 9));
        return (
            new ProjectStepDefinitionBinding(ScenarioBlock.Given, new Regex("^alpha (.*)$"), null, impl, "alpha {int}"),
            new ProjectStepDefinitionBinding(ScenarioBlock.Given, new Regex("^beta (.*)$"), null, impl, "beta {int}"));
    }

    /// <summary>Selects the attribute at <paramref name="attributeIndex"/>, sending the position so the server can resolve it to an identity.</summary>
    private static Task SelectAttributeAsync(RenameHandler sut, int attributeIndex, int line, int character) =>
        sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams
            {
                Uri = CsUri.ToString(),
                Version = 0,
                AttributeIndex = attributeIndex,
                Position = new Position(line, character),
            },
            CancellationToken.None);

    [Fact]
    public async Task Rename_follows_the_picked_binding_when_the_candidate_order_changes()
    {
        SetupBuffer(TwoAttributesCsText);
        var (alpha, beta) = TwoAttributeBindings();
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { alpha, beta }));

        var sut = CreateSut();
        await SelectAttributeAsync(sut, attributeIndex: 1, line: 8, character: 8); // picks beta

        // The registry is rebuilt with the two attributes in the opposite order — index 1 now
        // means alpha. Only an identity-addressed session still renames what the user chose.
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { beta, alpha }));

        var result = await sut.HandleRenameAsync(
            RenameAt(line: 8, character: 8, newName: "gamma {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].Range.Start.Line.Should().Be(7, "beta's attribute literal is on 0-based line 7, whatever order the registry lists it in");
    }

    [Fact]
    public async Task Rename_rejects_a_session_whose_picked_binding_no_longer_exists()
    {
        SetupBuffer(TwoAttributesCsText);
        var (alpha, beta) = TwoAttributeBindings();
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { alpha, beta }));

        var sut = CreateSut();
        await SelectAttributeAsync(sut, attributeIndex: 1, line: 8, character: 8); // picks beta

        // beta is edited away while the rename prompt is open. Falling back to position-based
        // resolution here would take alpha — renaming a step the user never chose.
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { alpha }));

        var act = () => sut.HandleRenameAsync(
            RenameAt(line: 8, character: 8, newName: "gamma {int}"),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Message.Should().Contain("changed while the rename was being prepared");
    }

    [Fact]
    public async Task Rename_without_a_position_on_the_selection_still_resolves_by_index()
    {
        // An older client that sends no position leaves the server with only the index — the
        // index-only behaviour, which must keep working rather than failing closed.
        SetupBuffer(TwoAttributesCsText);
        var (alpha, beta) = TwoAttributeBindings();
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { alpha, beta }));

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = CsUri.ToString(), Version = 0, AttributeIndex = 1 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            RenameAt(line: 8, character: 8, newName: "gamma {int}"),
            CancellationToken.None);

        result!.Changes![CsUri].Single().Range.Start.Line.Should().Be(7);
    }

    // ── Cucumber parameter types must survive the write-back, even when the dialog seeded
    //    (and the user edited) the regex projection of the expression. ────────────────────

    [Fact]
    public async Task Rename_retains_original_cucumber_parameter_type_when_new_name_uses_regex_form()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +          // 0-based line 6
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        // The user edited the regex-form seed (number → no), keeping the (.*) slot.
        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the first no is (.*)"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var edits = result!.Changes![CsUri].ToList();
        edits.Should().ContainSingle();
        edits[0].NewText.Should().Be("\"the first no is {int}\"",
            "the original Cucumber {int} parameter type is preserved, not the regex (.*) the user typed");
    }

    // ── Regression: prepareRename for a .cs binding must return the string
    //    literal's INNER text range, excluding the surrounding quote characters. A whole-line
    //    (or whole-token, quotes-included) range would seed the rename dialog with the quotes
    //    still visible; if the user left them untouched, `newName` arrived already quoted, and
    //    BuildCSharpEdit's unconditional `"` + text + `"` wrapping doubled them, producing a
    //    stray trailing quote in the attribute, e.g. [Given("foo bar"")]. ─────────────────────

    [Fact]
    public async Task PrepareRename_from_cs_returns_literal_inner_range_excluding_quotes()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +          // 0-based line 6
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is {int}",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.GetProjectForUri(CsUri).Returns(project);
        _scopeManager.GetIndexedFeatureFiles(project).Returns(new List<string> { "/workspace/test.feature" });

        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position     = new Position(7, 8)
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.IsRange.Should().BeTrue(
            "a .cs-triggered prepareRename returns a bare Range — the buffer text at that range " +
            "already is the abstract expression, so no separate Placeholder is needed");
        var range = result.Range!;
        range.Start.Line.Should().Be(6, "the attribute literal lives on 0-based line 6");
        range.End.Line.Should().Be(6);

        var line = csText.Replace("\r\n", "\n").Split('\n')[6];
        line[range.Start.Character - 1].Should().Be('"',
            "the range must start right after the opening quote, not include it");
        line[range.End.Character].Should().Be('"',
            "the range must end right before the closing quote, not include it");
        line.Substring(range.Start.Character, range.End.Character - range.Start.Character)
            .Should().Be("the first number is {int}");
    }

    // ── renameTargets surfaces the live source expression so the dialog seeds the
    //    Cucumber form rather than the regex projection. ───────────────────────────────────

    [Fact]
    public async Task RenameTargets_reports_live_source_expression_not_the_regex_projection()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the first number is {int}\")]\n" +
            "        public void GivenTheFirstNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        SetupBuffer(csText);

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is (.*)",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var response = await CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position     = new Position(7, 8)
            },
            CancellationToken.None);

        response.Should().NotBeNull();
        var target = response!.Targets.Should().ContainSingle().Subject;
        target.Expression.Should().Be("the first number is {int}");
        target.Label.Should().Be("Given the first number is {int}");
    }

    // ── End-to-end: a Scenario Outline placeholder usage must be preserved in the feature edit,
    //    not replaced by the binding's {int} placeholder. ─────────────────────────────────────

    [Fact]
    public async Task Rename_preserves_scenario_outline_placeholder_in_feature_edit()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the second number is {int}\")]\n" +     // 0-based line 6
            "        public void GivenTheSecondNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";

        // The feature step uses an Examples placeholder, which does not match the numeric regex.
        const string featureText =
            "Feature: F\n" +
            "Scenario Outline: x\n" +
            "\tGiven the second number is <secondNumber>\n";   // step text at line 2, chars 7..42
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/x.feature");

        SetupBuffers((CsUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the second number is (-?\\d+)$"),
            specifiedExpression: "the second number is {int}",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        var match = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: 38, length: 35),
            MatchResult.NoMatch);
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { match });

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the second no is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var featureEdits = result!.Changes![featureUri].ToList();
        featureEdits.Should().ContainSingle();
        featureEdits[0].NewText.Should().Be("the second no is <secondNumber>",
            "the outline placeholder is preserved; the binding's {int} token must not leak into the feature");
    }

    // ── End-to-end: an anchored regex binding. The feature step gets plain step text, never the
    //    regex's anchors, escapes or groups. ─────────────────────────────────────────────────

    private async Task<WorkspaceEdit?> RenameAnchoredRegexBindingAsync(
        string regexExpression, string newName, DocumentUri featureUri, params string[] stepTexts)
    {
        var csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(@\"" + regexExpression + "\")]\n" +     // 0-based line 6
            "        public void GivenTheSecondNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        // The steps start on 0-based line 2.
        var featureText =
            "Feature: F\n" +
            "Scenario: x\n" +
            string.Concat(stepTexts.Select(t => "\tGiven " + t + "\n"));

        SetupBuffers((CsUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex(regexExpression),
            specifiedExpression: regexExpression,
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        var matches = stepTexts.Select(t => new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(
                snapshot,
                startOffset: featureText.IndexOf("\tGiven " + t + "\n", StringComparison.Ordinal) + "\tGiven ".Length,
                length: t.Length),
            MatchResult.NoMatch)).ToArray();
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(matches);

        return await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: newName),
            CancellationToken.None);
    }

    [Fact]
    public async Task Rename_of_anchored_regex_binding_writes_step_text_without_anchors_or_escapes()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/x.feature");

        var result = await RenameAnchoredRegexBindingAsync(
            @"^the second number is (\d+)\.$", @"^the second no is (\d+)\.$", featureUri, "the second number is 5.");

        result.Should().NotBeNull();
        var featureEdits = result!.Changes![featureUri].ToList();
        featureEdits.Should().ContainSingle();
        featureEdits[0].NewText.Should().Be("the second no is 5.");
    }

    [Fact]
    public async Task Rename_is_refused_naming_the_step_when_the_new_regex_text_has_no_literal_form()
    {
        // "(?:big )?" changed to "(?:large )?": there is no single step text for it. Writing the
        // regex into the step, or renaming the step definition without the step, would both break
        // it, so the whole rename is refused and nothing is edited.
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/x.feature");

        var act = () => RenameAnchoredRegexBindingAsync(
            @"^the second (?:big )?number is (\d+)$", @"^the second (?:large )?number is (\d+)$",
            featureUri, "the second big number is 5");

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Be(
            "Cannot rename: the new expression has regex syntax with no plain-text form for the step " +
            "\"the second big number is 5\" (x.feature, line 3).");
        _languageServer.DidNotReceive().SendRequest("workspace/applyEdit", Arg.Any<ApplyWorkspaceEditParams>());
    }

    [Fact]
    public async Task Rename_is_refused_naming_the_first_step_and_counting_the_others()
    {
        // The changed group has no plain-text form, so none of the three steps can be rebuilt,
        // whether or not the group's text is in the step.
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/x.feature");

        var act = () => RenameAnchoredRegexBindingAsync(
            @"^the second (?:big )?number is (\d+)$", @"^the second (?:large )?number is (\d+)$",
            featureUri, "the second big number is 5", "the second number is 6", "the second big number is 7");

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Be(
            "Cannot rename: the new expression has regex syntax with no plain-text form for the step " +
            "\"the second big number is 5\" (x.feature, line 3). 2 more steps have the same problem.");
    }

    // Renaming from a .cs binding must search the same widened usage scope as
    // CodeLens / Find Step Usages / References (IProjectBindingRegistryLookup.ResolveUsageSearchScope),
    // so a feature file in a project that references the binding project is also renamed.
    [Fact]
    public async Task Rename_from_cs_binding_includes_feature_usages_in_a_referencing_project()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the second number is {int}\")]\n" +     // 0-based line 6
            "        public void GivenTheSecondNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";

        const string featureText =
            "Feature: F\n" +
            "Scenario: x\n" +
            "\tGiven the second number is 5\n";
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/Consumer/x.feature");

        SetupBuffers((CsUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the second number is (-?\\d+)$"),
            specifiedExpression: "the second number is {int}",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        // The binding lives in MyProject (the direct owner of Steps.cs); Consumer.csproj references
        // it and owns the feature file. Direct ownership alone does not include Consumer.
        var bindingProject = new ProjectOwner("/workspace/MyProject.csproj", ".NETCoreApp,Version=v8.0");
        var consumerProject = new ProjectOwner("/workspace/Consumer.csproj", ".NETCoreApp,Version=v8.0");
        _scopeManager.ResolveOwners(CsUri).Returns(new[] { MakeTestProject() });
        _registryLookup.ResolveUsageSearchScope(CsUri).Returns(new[] { bindingProject, consumerProject });

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        var match = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: 30, length: 22),   // "the second number is 5"
            MatchResult.NoMatch);
        // Only a search that includes the referencing project finds the feature usage.
        _matchService.FindUsages(Arg.Any<SourceLocation>(),
                Arg.Is<IReadOnlyCollection<ProjectOwner>?>(f => f != null && f.Contains(consumerProject)))
                     .Returns(new[] { match });

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the third number is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Changes!.Should().ContainKey(featureUri,
            "the referencing project's feature usage must be renamed too (issue #936)");
    }

    [Fact]
    public async Task Rename_emits_one_feature_edit_when_the_same_step_range_is_reported_twice()
    {
        // A feature owned by several projects (or linked into several) can report the same step
        // range once per owner. Duplicate TextEdits on one range are rejected or double-applied.
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the second number is {int}\")]\n" +
            "        public void GivenTheSecondNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        const string featureText =
            "Feature: F\n" +
            "Scenario Outline: x\n" +
            "\tGiven the second number is <secondNumber>\n";
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/x.feature");

        SetupBuffers((CsUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the second number is (-?\\d+)$"),
            specifiedExpression: "the second number is {int}",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        var stepOffset = featureText.IndexOf("the second", StringComparison.Ordinal);
        var stepLength = "the second number is <secondNumber>".Length;
        var first = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepLength),
            MatchResult.NoMatch);
        var duplicate = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepLength),
            MatchResult.NoMatch);
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { first, duplicate });

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the second no is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var featureEdits = result!.Changes![featureUri].ToList();
        featureEdits.Should().ContainSingle("two usages of one step range must produce one TextEdit");
        featureEdits[0].NewText.Should().Be("the second no is <secondNumber>");
    }

    [Fact]
    public async Task Rename_keeps_a_feature_edit_for_each_distinct_step_range()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the second number is {int}\")]\n" +
            "        public void GivenTheSecondNumberIs(int number) { }\n" +
            "    }\n" +
            "}\n";
        const string featureText =
            "Feature: F\n" +
            "Scenario Outline: x\n" +
            "\tGiven the second number is <secondNumber>\n" +
            "\tGiven the second number is <secondNumber>\n";
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/x.feature");

        SetupBuffers((CsUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the second number is (-?\\d+)$"),
            specifiedExpression: "the second number is {int}",
            line: 8, column: 9);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        var stepLength = "the second number is <secondNumber>".Length;
        var firstOffset = featureText.IndexOf("the second", StringComparison.Ordinal);
        var secondOffset = featureText.IndexOf("the second", firstOffset + 1, StringComparison.Ordinal);
        var matches = new[]
        {
            new StepBindingMatch(featureUri.ToString(),
                GherkinRange.FromPoint(snapshot, startOffset: firstOffset, length: stepLength), MatchResult.NoMatch),
            new StepBindingMatch(featureUri.ToString(),
                GherkinRange.FromPoint(snapshot, startOffset: secondOffset, length: stepLength), MatchResult.NoMatch),
        };
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(matches);

        var result = await CreateSut().HandleRenameAsync(
            RenameAt(line: 7, character: 8, newName: "the second no is {int}"),
            CancellationToken.None);

        result.Should().NotBeNull();
        var featureEdits = result!.Changes![featureUri].ToList();
        featureEdits.Should().HaveCount(2);
        featureEdits.Select(e => e.Range.Start.Line).Should().OnlyHaveUniqueItems();
    }

    // ── Feature-file renaming tests ─────────────────────────────────────────────
    // These cover the three new code paths: HandleRenameTargetsFromFeatureAsync,
    // FindBindingsAtFeatureStep, and the .feature branch of HandleRenameAsync.

    private static FeatureBindingMatchSet MakeFeatureMatchSet(
        string featureUri, ProjectStepDefinitionBinding binding,
        string scenarioBlock, string stepText, int stepLine, int stepChar)
    {
        var text = $"Feature: F\nScenario: S\n\t{scenarioBlock} {stepText}\n";
        var snapshot = new LspTextSnapshot(featureUri, 1, text);
        var stepPrefix = $"\t{scenarioBlock} ";
        var startOffset = text.IndexOf(stepPrefix + stepText) + stepPrefix.Length;
        var range = GherkinRange.FromPoint(snapshot, startOffset: startOffset, length: stepText.Length);
        var match = new StepBindingMatch(
            featureUri,
            range,
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));

        return new FeatureBindingMatchSet(
            featureUri,
            new ProjectOwner("/workspace/MyProject.csproj", ".NETCoreApp,Version=v8.0"),
            1, 1,
            new[] { match });
    }

    // Builds a match set where the step is genuinely ambiguous (2+ matching bindings), mirroring
    // how ProjectBindingRegistry.cs:123 turns multiple Defined items into Ambiguous ones via
    // CloneToAmbiguousItem() — MatchResultItem.CreateMatch alone always produces Type.Defined.
    private static FeatureBindingMatchSet MakeAmbiguousFeatureMatchSet(
        string featureUri, ProjectStepDefinitionBinding[] bindings,
        string scenarioBlock, string stepText, int stepLine, int stepChar)
    {
        var text = $"Feature: F\nScenario: S\n\t{scenarioBlock} {stepText}\n";
        var snapshot = new LspTextSnapshot(featureUri, 1, text);
        var stepPrefix = $"\t{scenarioBlock} ";
        var startOffset = text.IndexOf(stepPrefix + stepText) + stepPrefix.Length;
        var range = GherkinRange.FromPoint(snapshot, startOffset: startOffset, length: stepText.Length);
        var items = bindings
            .Select(b => MatchResultItem.CreateMatch(b, ParameterMatch.NotMatch).CloneToAmbiguousItem())
            .ToArray();
        var match = new StepBindingMatch(featureUri, range, MatchResult.CreateMultiMatch(items));

        return new FeatureBindingMatchSet(
            featureUri,
            new ProjectOwner("/workspace/MyProject.csproj", ".NETCoreApp,Version=v8.0"),
            1, 1,
            new[] { match });
    }

    private static LspReqnrollProject MakeTestProject() =>
        new(
            new ReqnrollProjectLoadedParams
            {
                ProjectFile = "/workspace/MyProject.csproj",
                ProjectFolder = "/workspace",
                TargetFrameworkMoniker = ".NETCoreApp,Version=v8.0"
            },
            Substitute.For<Reqnroll.IdeSupport.Common.IIdeScope>());

    // ── A binding discovered from a referenced assembly whose source is not part of the
    //    solution is unalterable: rename and prepareRename refuse it with a reason instead of
    //    editing a file outside the solution, or rewriting only the .feature usages (which
    //    leaves every one of them unbound). ──────────────────────────────────────────────────

    private static readonly DocumentUri ExternalFeatureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
    private const string ExternalStepText = "the external step runs";

    // The implementation's constructor parameter is not null-annotated, but its SourceLocation
    // property is nullable: an assembly without symbols leaves it null.
    private static ProjectStepDefinitionBinding MakeExternalBinding(SourceLocation? location) =>
        new(ScenarioBlock.Given, new Regex($"^{ExternalStepText}$"), null,
            new ProjectBindingImplementation("Lib.ExternalSteps.GivenTheExternalStepRuns()", null, location!),
            ExternalStepText);

    /// <summary>
    /// Wires a <c>.feature</c> step that matches the given bindings, together with its usage, so
    /// that only the binding guard stands between the request and a (feature-side) edit.
    /// </summary>
    private void SetupFeatureStepBoundTo(params ProjectStepDefinitionBinding[] bindings)
    {
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(bindings));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(ExternalFeatureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(ExternalFeatureUri).Returns(project);

        var matchSet = bindings.Length == 1
            ? MakeFeatureMatchSet(ExternalFeatureUri.ToString(), bindings[0], "Given", ExternalStepText, stepLine: 2, stepChar: 6)
            : MakeAmbiguousFeatureMatchSet(ExternalFeatureUri.ToString(), bindings, "Given", ExternalStepText, stepLine: 2, stepChar: 6);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(matchSet.Steps.ToArray());
    }

    private Task<WorkspaceEdit?> RenameExternalStepAsync(RenameHandler sut) =>
        sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = ExternalFeatureUri },
                Position     = new Position(2, 10),
                NewName      = "the external step was renamed"
            },
            CancellationToken.None);

    private Task<RangeOrPlaceholderRange?> PrepareRenameExternalStepAsync(RenameHandler sut) =>
        sut.HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = ExternalFeatureUri },
                Position     = new Position(2, 10)
            },
            CancellationToken.None);

    [Fact]
    public async Task Rename_from_feature_refuses_a_binding_whose_recorded_source_is_not_on_this_machine()
    {
        SetupFeatureStepBoundTo(MakeExternalBinding(
            SourceLocation.Unresolved("/_/src/Lib/ExternalSteps.cs", 12, 9)));
        var telemetry = Substitute.For<ILspTelemetryService>();

        var act = () => RenameExternalStepAsync(CreateSutWithTelemetry(telemetry));

        var exception = await act.Should().ThrowAsync<RpcErrorException>(
            "without the guard the .feature usages alone would be rewritten, leaving them unbound");
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Contain("/_/src/Lib/ExternalSteps.cs")
            .And.Contain("not on this machine");
        telemetry.Received(1).SendEvent(
            "Command.RenameStep",
            Arg.Is<Dictionary<string, object?>>(p => (string?)p["Reason"] == "BindingNotInWorkspace"));
    }

    private const string ExternalStepsCsText =
        "using Reqnroll;\n" +
        "namespace Lib\n" +
        "{\n" +
        "    [Binding]\n" +
        "    public class ExternalSteps\n" +
        "    {\n" +
        $"        [Given(\"{ExternalStepText}\")]\n" +
        "        public void GivenTheExternalStepRuns() { }\n" +   // 1-based line 8
        "    }\n" +
        "}\n";

    [Fact]
    public async Task Rename_from_feature_refuses_a_binding_declared_in_a_file_outside_the_workspace()
    {
        var externalUri = DocumentUri.FromFileSystemPath("/elsewhere/Lib/ExternalSteps.cs");
        // The file is readable, so without the guard its attribute would be found and edited.
        SetupBuffers((externalUri, ExternalStepsCsText));
        SetupFeatureStepBoundTo(MakeExternalBinding(
            new SourceLocation(externalUri.GetFileSystemPath(), 8, 9)));

        var act = () => RenameExternalStepAsync(CreateSut());

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Contain("outside the solution");
    }

    [Fact]
    public async Task Rename_from_feature_edits_a_binding_inside_the_workspace_folder_that_no_registered_project_owns()
    {
        // Rider registers only its runnable projects, so an in-solution binding library can be
        // unknown to the membership index while still living under the solution folder.
        var libraryUri = DocumentUri.FromFileSystemPath("/workspace/Lib/ExternalSteps.cs");
        SetupBuffers((libraryUri, ExternalStepsCsText));
        SetupFeatureStepBoundTo(MakeExternalBinding(
            new SourceLocation(libraryUri.GetFileSystemPath(), 8, 9)));
        _scopeManager.GetScopeForUri(Arg.Is<DocumentUri>(u => u.GetFileSystemPath() == libraryUri.GetFileSystemPath()))
                     .Returns(new LspProjectScope("/workspace", Substitute.For<Reqnroll.IdeSupport.Common.IIdeScope>()));

        var result = await RenameExternalStepAsync(CreateSut());

        result.Should().NotBeNull();
        result!.Changes.Should().ContainKey(libraryUri,
            "a file under the workspace folder is part of the solution even when no registered project claims it");
    }

    [Fact]
    public async Task Rename_from_feature_refuses_a_binding_with_no_source_location()
    {
        SetupFeatureStepBoundTo(MakeExternalBinding(location: null));

        var act = () => RenameExternalStepAsync(CreateSut());

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Contain("no source information",
            "the reason must say the binding is external, not that it 'could not be located'");
    }

    [Fact]
    public async Task Rename_from_visual_studio_does_not_push_an_edit_for_an_external_binding()
    {
        SetupFeatureStepBoundTo(MakeExternalBinding(
            SourceLocation.Unresolved("/_/src/Lib/ExternalSteps.cs", 12, 9)));

        var act = () => RenameExternalStepAsync(CreateSutForVisualStudio());

        await act.Should().ThrowAsync<RpcErrorException>();
        await Task.Delay(100);
        _languageServer.DidNotReceive().SendRequest(Arg.Any<string>(), Arg.Any<ApplyWorkspaceEditParams>());
    }

    [Fact]
    public async Task PrepareRename_from_feature_reports_why_an_external_binding_cannot_be_renamed()
    {
        SetupFeatureStepBoundTo(MakeExternalBinding(
            SourceLocation.Unresolved("/_/src/Lib/ExternalSteps.cs", 12, 9)));

        var act = () => PrepareRenameExternalStepAsync(CreateSut());

        var exception = await act.Should().ThrowAsync<RpcErrorException>(
            "an error (shown by the client) rather than null (silently no rename box)");
        exception.Which.Code.Should().Be(ErrorCodes.RequestFailed);
        exception.Which.Message.Should().Contain("not on this machine");
    }

    [Fact]
    public async Task PrepareRename_from_feature_still_offers_rename_when_an_ambiguous_candidate_is_editable()
    {
        SetupBuffer(
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            $"        [Given(\"{ExternalStepText}\")]\n" +
            "        public void GivenTheExternalStepRuns() { }\n" +
            "    }\n" +
            "}\n");
        var local = MakeBinding(
            ScenarioBlock.Given, new Regex($"^{ExternalStepText}$"), ExternalStepText,
            line: 8, method: "N.Steps.GivenTheExternalStepRuns()");
        var external = MakeExternalBinding(SourceLocation.Unresolved("/_/src/Lib/ExternalSteps.cs", 12, 9));
        SetupFeatureStepBoundTo(external, local);

        var result = await PrepareRenameExternalStepAsync(CreateSut());

        result.Should().NotBeNull(
            "the disambiguation picker can still choose the editable binding; rename re-checks the final choice");
    }

    // ── The disambiguation picker for an ambiguous .feature step leaves out the bindings a rename
    //    would refuse, and every lookup that turns a picked index back into a binding uses the
    //    same filtered list. ─────────────────────────────────────────────────────────────────

    private const string LocalStepsCsText =
        "using Reqnroll;\n" +
        "namespace N\n" +
        "{\n" +
        "    [Binding]\n" +
        "    public class Steps\n" +
        "    {\n" +
        $"        [Given(\"{ExternalStepText}\")]\n" +                // 0-based line 6
        "        public void GivenTheExternalStepRuns() { }\n" +   // 1-based line 8
        "    }\n" +
        "}\n";

    /// <summary>An ambiguous step bound to an external (uneditable) binding first, then a local one.</summary>
    private ProjectStepDefinitionBinding SetupAmbiguousStepWithExternalFirst()
    {
        SetupBuffer(LocalStepsCsText);
        var local = MakeBinding(
            ScenarioBlock.Given, new Regex($"^{ExternalStepText}$"), ExternalStepText,
            line: 8, method: "N.Steps.GivenTheExternalStepRuns()");
        var external = MakeExternalBinding(SourceLocation.Unresolved("/_/src/Lib/ExternalSteps.cs", 12, 9));
        SetupFeatureStepBoundTo(external, local);
        return local;
    }

    private Task<RenameTargetsResponse?> RenameTargetsAtExternalStepAsync() =>
        CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = ExternalFeatureUri },
                Position     = new Position(2, 10)
            },
            CancellationToken.None);

    [Fact]
    public async Task RenameTargets_from_feature_leaves_out_a_binding_whose_source_is_outside_the_solution()
    {
        SetupAmbiguousStepWithExternalFirst();

        var response = await RenameTargetsAtExternalStepAsync();

        response!.Targets.Should().ContainSingle("only the editable binding may be offered for rename");
        response.Targets[0].Label.Should().EndWith("— Steps.GivenTheExternalStepRuns()");
        response.Targets[0].AttributeIndex.Should().Be(0);
    }

    [Fact]
    public async Task RenameTargets_from_feature_lists_every_candidate_when_none_is_editable()
    {
        SetupFeatureStepBoundTo(
            MakeExternalBinding(SourceLocation.Unresolved("/_/src/Lib/ExternalSteps.cs", 12, 9)),
            MakeExternalBinding(location: null));

        var response = await RenameTargetsAtExternalStepAsync();

        response!.Targets.Should().HaveCount(2,
            "an empty list would read as 'no step definition found'; the rename itself refuses with the reason");
    }

    [Fact]
    public async Task Rename_from_feature_resolves_a_picked_index_against_the_filtered_candidates()
    {
        SetupAmbiguousStepWithExternalFirst();
        var sut = CreateSut();

        // Index 0 of the (filtered) picker list is the local binding; in the unfiltered list it
        // would be the external one.
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams
            {
                Uri = ExternalFeatureUri.ToString(),
                Version = 0,
                AttributeIndex = 0,
                Position = new Position(2, 10),
            },
            CancellationToken.None);
        var result = await RenameExternalStepAsync(sut);

        result!.Changes.Should().ContainKey(CsUri, "the picked local binding's attribute is the one renamed");
    }

    [Fact]
    public async Task Rename_from_feature_without_a_pick_renames_the_editable_candidate_of_an_ambiguous_step()
    {
        SetupAmbiguousStepWithExternalFirst();

        // Plain F2 with no picker session falls back to the first candidate, which must be the
        // editable one rather than the external binding listed ahead of it.
        var result = await RenameExternalStepAsync(CreateSut());

        result!.Changes.Should().ContainKey(CsUri);
    }

    [Fact]
    public async Task PrepareRename_from_cs_reports_why_a_binding_outside_every_workspace_project_cannot_be_renamed()
    {
        var binding = MakeBinding(
            ScenarioBlock.Given, new Regex("^the first number is (.*)$"), "the first number is {int}", line: 8);
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));
        var project = MakeTestProject();
        _scopeManager.GetProjectForUri(CsUri).Returns(project);
        _scopeManager.GetIndexedFeatureFiles(project).Returns(new List<string> { "/workspace/test.feature" });
        _scopeManager.ResolveOwners(CsUri).Returns(Array.Empty<LspReqnrollProject>());

        var act = () => CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position     = new Position(7, 8)
            },
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<RpcErrorException>();
        exception.Which.Message.Should().Contain("outside the solution");
    }

    // ── Regression: prepareRename for a .feature step must return the step-text-only range
    //    (excluding the keyword and leading indentation), matching the range HandleRenameAsync
    //    later applies the edit at (usage.Range). A whole-line range would seed the rename
    //    dialog with "\tThen the result should be 120"; submitting an edited version of that back
    //    duplicated the keyword when the edit was applied only at the step-text span, producing
    //    "\tThen \tThen the result should be 120" in the feature file. ──────────────────────────

    [Fact]
    public async Task PrepareRename_from_feature_returns_step_text_range_excluding_keyword_and_indentation()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10)
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.IsPlaceholderRange.Should().BeTrue(
            "a .feature-triggered prepareRename must seed the client with the abstract expression " +
            "as Placeholder, not the concrete step text, so newName always comes back unambiguous");
        result.PlaceholderRange!.Placeholder.Should().Be("to be or not to be",
            "the placeholder is the binding's abstract expression, not whatever is literally in the buffer");

        // MakeFeatureMatchSet builds the line as "\tThen to be or not to be" — the step text
        // starts right after the tab + "Then " (6 chars), not at column 0.
        var range = result.PlaceholderRange.Range!;
        range.Start.Line.Should().Be(2);
        range.Start.Character.Should().Be(6,
            "the range must start at the step text, excluding the keyword and indentation");
        range.End.Character.Should().NotBe(200,
            "a synthetic whole-line range was the bug this regression guards against");
    }

    // ── Regression/repro: F2 rename on a parameterized step pre-highlights the
    //    wrong span in the rename box. Root cause is exactly what HandlePrepareRenameAsync's own
    //    remarks (above) describe: VS Code's built-in rename UI computes the user's pre-selection
    //    offset against the CONCRETE step text, then reapplies that same raw character offset into
    //    Placeholder — a different string whenever a parameter's rendered width differs from its
    //    abstract token (here "1" is 1 char, "{int}" is 5). That reapplication happens inside VS
    //    Code itself, not in this server, so it can't be driven directly from a server-side test —
    //    this test instead proves the drift using the server's own real Range/Placeholder output
    //    for the issue's exact reported scenario. ─────────────────────────────────────────────────

    [Fact]
    public async Task PrepareRename_Range_and_Placeholder_reproduce_issue_456s_selection_drift()
    {
        const string stepText   = "the client added 1 units of \"Electric guitar\" to the basket";
        const string expression = "the client added {int} units of {string} to the basket";

        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var binding = MakeBinding(
            ScenarioBlock.When,
            new Regex("^the client added (\\d+) units of \"(.*)\" to the basket$"),
            specifiedExpression: expression,
            line: 8, column: 9,
            method: "Steps.WhenTheClientAddedUnitsOf()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "And", stepText, stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        // Cursor/selection on "units" in the concrete text.
        var unitsOffset = stepText.IndexOf("units", StringComparison.Ordinal);
        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 5 + unitsOffset) // "\tAnd " prefix is 5 chars
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.PlaceholderRange!.Placeholder.Should().Be(expression,
            "the rename box is seeded with the abstract expression, not the concrete step text");

        // ── Reproduce the client-side drift using the server's real Range/Placeholder ──────────
        // A client that pre-selected "units" computes that selection's offset relative to
        // Range.Start in the CONCRETE text, then reapplies the same raw offset/length into
        // Placeholder verbatim (this is VS Code's built-in behavior, not our code).
        var selectionOffset = unitsOffset;
        var selectionLength = "units".Length;
        var placeholder = result.PlaceholderRange.Placeholder;
        var reapplied = placeholder.Substring(
            selectionOffset, Math.Min(selectionLength, placeholder.Length - selectionOffset));

        reapplied.Should().NotBe("units",
            $"reproduces issue #456: reapplying the concrete-text offset ({selectionOffset}) into " +
            $"Placeholder verbatim no longer lands on \"units\" once the {{int}} parameter (5 chars) " +
            $"has replaced the shorter concrete value \"1\" (1 char) earlier in the string -- got " +
            $"\"{reapplied}\" instead");
    }

    // ── Regression: confirmed live in VS — a .feature step bound to a
    //    method-name-style binding (a bare [Given], no explicit expression) has no attribute
    //    literal to rename at all. Before this fix, CSharpAttributeLiteralResolver's "nearest
    //    candidate method" fallback (finding no literal for THIS binding) silently snapped to a
    //    geometrically nearby, unrelated method that did have a literal — the rename box then
    //    showed that unrelated method's expression as the placeholder. prepareRename must now
    //    refuse the rename entirely (return null) rather than seed the dialog with a wrong or
    //    empty placeholder. ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PrepareRename_from_feature_refuses_when_the_matched_binding_is_method_name_style()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex(@"^(?i)The(?:[^\w\p{Sc}]*)First(?:[^\w\p{Sc}]*)Number(?:[^\w\p{Sc}]*)Is(?:[^\w\p{Sc}]*)(?<p0>.*?)(?:[^\w\p{Sc}]*)$"),
            specifiedExpression: null,
            line: 8, column: 9,
            method: "Steps.The_First_Number_Is_P0()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Given", "the first number is 50", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        // No .cs file text is ever set up (no SetupBuffer call) — irrelevant, since a
        // method-name-style binding must be refused before any file is even parsed.
        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10)
            },
            CancellationToken.None);

        result.Should().BeNull(
            "a method-name-style binding has no attribute literal to rename, so the dialog must not open at all");
    }

    // ── Regression: confirmed live in VS — after a successful rename, invoking
    //    F2 again on the same step showed the OLD (pre-rename) text in the "Rename to:" box,
    //    even though the editor and the .cs file both visibly showed the new text. Root cause:
    //    IDocumentBufferService deliberately never tracks .cs files (only .feature — see
    //    TextDocumentSyncHandler), so FindAttributeLiteralAsync's buffer lookup was always a
    //    no-op for .cs paths and it fell back to disk — which a rename applied via
    //    workspace/applyEdit never touches (edits only reach the buffer, not disk, until saved).
    //    A second rename attempt before saving therefore always read the pre-rename text back
    //    off disk. RenameHandler now remembers its own last-computed .cs edit and prefers it
    //    over disk for exactly this window. ──────────────────────────────────────────────────

    [Fact]
    public async Task PrepareRename_after_a_rename_reflects_the_new_text_not_the_stale_disk_copy()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"to be or not to be\")]\n" +
            "        public void ThenToBeOrNotToBe() { }\n" +
            "    }\n" +
            "}\n";
        // Registered once, up front — matching production, where .cs files are never re-synced
        // into the buffer after a rename, so this stays the only (stale) copy available anywhere
        // outside the handler's own memory of its edit.
        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);

        const string featureText = "Feature: F\nScenario: S\n\tThen to be or not to be\n";
        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "to be or not to be";
        var stepOffset = featureText.IndexOf("\tThen " + stepText) + "\tThen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();

        // First rename: succeeds, edits the .cs attribute to "to be and not to be". The buffer
        // set up above is never updated by this — it stays frozen at the pre-rename text, same
        // as production where a rename applied via workspace/applyEdit is never re-synced back
        // into a buffer we track (.cs isn't tracked at all) and is never saved to disk.
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);
        var renameResult = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "to be and not to be"
            },
            CancellationToken.None);
        renameResult.Should().NotBeNull();

        // The client applied it — which is what commits the handler's memory of its own .cs edit;
        // without this the staged edit is dropped and prepareRename would
        // correctly fall back to the stale buffer text.
        await ConfirmAppliedAsync(sut, featureUri);

        // Second attempt, same step, before any save or reopen — this is what F2 does.
        var prepareResult = await sut.HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10)
            },
            CancellationToken.None);

        prepareResult.Should().NotBeNull();
        prepareResult!.PlaceholderRange!.Placeholder.Should().Be("to be and not to be",
            "the second prepareRename must reflect the first rename's edit, not the stale " +
            "pre-rename text still sitting in the (untouched) buffer/disk copy");
    }

    // ── Regression guard: FindBindingsAtFeatureStep must not re-derive its own
    //    start/end-character bounds check from step.Range.StartLinePosition/EndLinePosition —
    //    that is the narrow, exact-text-span-only check StepBindingMatch.Contains deliberately
    //    avoids. A cursor on the step's keyword or leading indentation (as opposed to the
    //    concrete step text itself) would silently return zero bindings, so F2 rename would show
    //    no prompt at all. ──

    [Fact]
    public async Task PrepareRename_from_feature_resolves_when_cursor_is_on_the_keyword_not_the_step_text()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        // Line is "\tThen to be or not to be" — the step text span starts at character 6.
        // Character 2 sits on "Then" itself, well before that span.
        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 2)
            },
            CancellationToken.None);

        result.Should().NotBeNull("a cursor on the step's keyword should still resolve the binding");
        result!.PlaceholderRange!.Placeholder.Should().Be("to be or not to be");
    }

    // ── Regression: prepareRename at a position with no renameable binding must
    //    return null quietly rather than throwing. The textDocument/prepareRename JSON-RPC
    //    handler in LanguageServerOptionsExtensions passes this return value straight through
    //    (LspRange?), so vscode-languageclient can treat it as "rename not supported here" and
    //    stay silent instead of surfacing a raw exception popup. ─────────────────────────────

    [Fact]
    public async Task PrepareRename_from_feature_returns_null_when_no_binding_matches_the_step()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(Array.Empty<ProjectStepDefinitionBinding>()));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);
        _scopeManager.GetIndexedFeatureFiles(project).Returns(new List<string> { featureUri.GetFileSystemPath()! });

        // No match set registered for this key → FindBindingsAtFeatureStep finds nothing.
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(false);

        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10)
            },
            CancellationToken.None);

        result.Should().BeNull("rename is not available at this position and must be a silent no-op, not an exception");
    }

    [Fact]
    public async Task RenameTargets_from_feature_returns_matched_binding()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var response = await CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14)
            },
            CancellationToken.None);

        response.Should().NotBeNull();
        var target = response!.Targets.Should().ContainSingle().Subject;
        target.Expression.Should().Be("to be or not to be");
        target.Label.Should().Be("Then to be or not to be — Steps.ThenToBeOrNotToBe()");
    }

    [Fact]
    public async Task RenameTargets_from_feature_no_match_returns_empty_response()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        _scopeManager.ResolveOwners(featureUri).Returns(Array.Empty<LspReqnrollProject>());

        var response = await CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14)
            },
            CancellationToken.None);

        response.Should().NotBeNull();
        response!.Targets.Should().BeEmpty();
    }

    // ── Regression: an ambiguous feature step (2+ matching bindings) must still surface
    //    every candidate through the rename-targets picker, and prepareRename must not report
    //    "no defined binding" for it. MatchResult.HasDefined is false for ambiguous steps (their
    //    items are typed Ambiguous, not Defined) — FindBindingsAtFeatureStep must not gate on
    //    HasDefined alone, which would silently exclude exactly the steps this feature exists to handle. ──

    [Fact]
    public async Task RenameTargets_from_feature_returns_all_targets_for_ambiguous_step()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var bindingInt = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^the result should be (-?\\d+)$"),
            specifiedExpression: "the result should be {int}",
            line: 8, column: 9,
            method: "Steps.ThenResultInt(Int32)");
        var bindingAny = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^the result should be (.*)$"),
            specifiedExpression: "the result should be (.*)",
            line: 10, column: 9,
            method: "Steps.ThenResultAny(String)");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { bindingInt, bindingAny }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeAmbiguousFeatureMatchSet(
            featureUri.ToString(), new[] { bindingInt, bindingAny },
            "Then", "the result should be 120", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var response = await CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14)
            },
            CancellationToken.None);

        response.Should().NotBeNull();
        response!.Targets.Should().HaveCount(2,
            "both ambiguous bindings must be offered, not silently dropped because neither is individually 'Defined'");
        response.Targets.Select(t => t.Expression).Should()
            .BeEquivalentTo(new[] { "the result should be {int}", "the result should be (.*)" });
        response.Targets.Select(t => t.Label).Should().OnlyHaveUniqueItems(
            "identical-looking picker entries leave the user unable to tell which binding they're choosing — " +
            "the implementing method must be part of the label");
        response.Targets.Should().Contain(t => t.Label.EndsWith("Steps.ThenResultInt(Int32)"));
        response.Targets.Should().Contain(t => t.Label.EndsWith("Steps.ThenResultAny(String)"));
    }

    [Fact]
    public async Task PrepareRename_from_feature_succeeds_for_ambiguous_step()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var bindingInt = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^the result should be (-?\\d+)$"),
            specifiedExpression: "the result should be {int}",
            line: 8, column: 9,
            method: "Steps.ThenResultInt(Int32)");
        var bindingAny = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^the result should be (.*)$"),
            specifiedExpression: "the result should be (.*)",
            line: 10, column: 9,
            method: "Steps.ThenResultAny(String)");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { bindingInt, bindingAny }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });
        _scopeManager.GetProjectForUri(featureUri).Returns(project);

        var matchSet = MakeAmbiguousFeatureMatchSet(
            featureUri.ToString(), new[] { bindingInt, bindingAny },
            "Then", "the result should be 120", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var result = await CreateSut().HandlePrepareRenameAsync(
            new PrepareRenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10)
            },
            CancellationToken.None);

        result.Should().NotBeNull(
            "an ambiguous-but-defined step must still offer rename — this used to return null " +
            "and the server's null->throw wiring surfaced that as a visible client error popup");
    }

    [Fact]
    public async Task SelectRenameTarget_then_Rename_from_feature_edits_only_selected_ambiguous_binding()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"the result should be {int}\")]\n" +   // 0-based line 6
            "        public void ThenResultInt(int result) { }\n" + // 0-based line 7
            "        [Then(\"the result should be (.*)\")]\n" +     // 0-based line 8
            "        public void ThenResultAny(string result) { }\n" + // 0-based line 9
            "    }\n" +
            "}\n";
        SetupBuffers((csUri, csText));

        var bindingInt = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^the result should be (-?\\d+)$"),
            specifiedExpression: "the result should be {int}",
            line: 8, column: 9,
            method: "Steps.ThenResultInt(Int32)");
        var bindingAny = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^the result should be (.*)$"),
            specifiedExpression: "the result should be (.*)",
            line: 10, column: 9,
            method: "Steps.ThenResultAny(String)");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { bindingInt, bindingAny }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeAmbiguousFeatureMatchSet(
            featureUri.ToString(), new[] { bindingInt, bindingAny },
            "Then", "the result should be 120", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var sut = CreateSut();

        // Discover the target index for the "(.*)" binding rather than assuming ordering —
        // FindBindingsAtFeatureStep collects candidates via a HashSet, so index isn't contractual.
        // RenameTargetsHandler is a separate instance from `sut`, but both share the same
        // underlying _matchService/_scopeManager substitutes, so FindBindingsAtFeatureStep
        // resolves the identical candidate set/order for both.
        var targets = await CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14)
            },
            CancellationToken.None);
        var anyTarget = targets!.Targets.Should()
            .ContainSingle(t => t.Expression == "the result should be (.*)").Subject;

        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = anyTarget.AttributeIndex },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "the total should be (.*)"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Changes!.Should().ContainKey(csUri);
        var csEdit = result.Changes[csUri].ToList();
        csEdit.Should().ContainSingle();
        csEdit[0].NewText.Should().Be("\"the total should be (.*)\"",
            "only the selected (ThenResultAny) attribute should be edited");
        csEdit[0].Range.Start.Line.Should().Be(8,
            "the edit must land on the ThenResultAny attribute line, not ThenResultInt's");
    }

    // ── Regression: a namespace-qualified method name (as real discovery actually produces,
    //    e.g. "MyProj.StepDefinitions.CalculatorSteps.GivenX(Int32)") must not dominate the
    //    picker label — two ambiguous bindings in the same project share that namespace prefix,
    //    so keeping it pushes the only actually-distinguishing part (class + method) past the
    //    picker's visible width before the two labels diverge. ─────────────────────────────────

    [Fact]
    public async Task RenameTargets_from_feature_label_omits_namespace_from_method_qualifier()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var bindingInt = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (-?\\d+)$"),
            specifiedExpression: "the first number is {int}",
            line: 8, column: 9,
            method: "Minimal.StepDefinitions.CalculatorStepDefinitions.GivenTheFirstNumberIs(Int32)");
        var bindingAny = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^the first number is (.*)$"),
            specifiedExpression: "the first number is {int}",
            line: 10, column: 9,
            method: "Minimal.StepDefinitions.OtherStepDefinitions.GivenTheFirstNumberIs(Int32)");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { bindingInt, bindingAny }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeAmbiguousFeatureMatchSet(
            featureUri.ToString(), new[] { bindingInt, bindingAny },
            "Given", "the first number is 50", stepLine: 2, stepChar: 6);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var response = await CreateTargetsSut().HandleRenameTargetsAsync(
            new RenameTargetsParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14)
            },
            CancellationToken.None);

        response.Should().NotBeNull();
        response!.Targets.Should().HaveCount(2);
        response.Targets.Should().OnlyContain(t => !t.Label.Contains("Minimal.StepDefinitions"),
            "the shared namespace prefix must be dropped — it doesn't help distinguish ambiguous bindings and crowds out the part that does");
        response.Targets.Should().Contain(t => t.Label.EndsWith("CalculatorStepDefinitions.GivenTheFirstNumberIs(Int32)"));
        response.Targets.Should().Contain(t => t.Label.EndsWith("OtherStepDefinitions.GivenTheFirstNumberIs(Int32)"));
    }

    [Fact]
    public async Task Rename_from_feature_edits_both_feature_text_and_csharp_attribute()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"to be or not to be\")]\n" +
            "        public void ThenToBeOrNotToBe() { }\n" +
            "    }\n" +
            "}\n";

        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        const string featureText = "Feature: F\nScenario: S\n\tThen to be or not to be\n";
        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "to be or not to be";
        var stepOffset = featureText.IndexOf("\tThen " + stepText) + "\tThen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "to be and not to be"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Changes!.Should().ContainKey(featureUri);
        result.Changes.Should().ContainKey(csUri);

        var featureEdit = result.Changes[featureUri].ToList();
        featureEdit.Should().ContainSingle();
        featureEdit[0].NewText.Should().Be("to be and not to be");

        var csEdit = result.Changes[csUri].ToList();
        csEdit.Should().ContainSingle();
        csEdit[0].NewText.Should().Be("\"to be and not to be\"");
    }

    // ── Change-annotation negotiation:
    //    a client that advertises documentChanges + changeAnnotationSupport gets a
    //    DocumentChanges-shaped, annotated WorkspaceEdit instead of the legacy Changes map. ──

    [Fact]
    public async Task Rename_returns_annotated_DocumentChanges_when_the_client_supports_change_annotations()
    {
        SetChangeAnnotationSupport(documentChanges: true, changeAnnotationSupport: true);

        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"to be or not to be\")]\n" +
            "        public void ThenToBeOrNotToBe() { }\n" +
            "    }\n" +
            "}\n";

        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        const string featureText = "Feature: F\nScenario: S\n\tThen to be or not to be\n";
        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "to be or not to be";
        var stepOffset = featureText.IndexOf("\tThen " + stepText) + "\tThen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "to be and not to be"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Changes.Should().BeNull();
        result.DocumentChanges.Should().NotBeNull();

        var docChanges = result.DocumentChanges!.ToList();
        docChanges.Should().HaveCount(2);

        var featureEdit = docChanges.Single(c => c.TextDocumentEdit!.TextDocument.Uri == featureUri).TextDocumentEdit!;
        featureEdit.TextDocument.Version.Should().BeNull(); // condition 5: versionless identifier
        var featureAnnotated = featureEdit.Edits.Single().Should().BeOfType<AnnotatedTextEdit>().Subject;
        featureAnnotated.NewText.Should().Be("to be and not to be");
        ((string)featureAnnotated.AnnotationId).Should().Be(RenameChangeAnnotations.Feature);

        var csEditEntry = docChanges.Single(c => c.TextDocumentEdit!.TextDocument.Uri == csUri).TextDocumentEdit!;
        var csAnnotated = csEditEntry.Edits.Single().Should().BeOfType<AnnotatedTextEdit>().Subject;
        csAnnotated.NewText.Should().Be("\"to be and not to be\"");
        ((string)csAnnotated.AnnotationId).Should().Be(RenameChangeAnnotations.Binding);

        result.ChangeAnnotations.Should().ContainKey(RenameChangeAnnotations.Feature);
        result.ChangeAnnotations.Should().ContainKey(RenameChangeAnnotations.Binding);
    }

    [Fact]
    public async Task Rename_falls_back_to_the_legacy_Changes_shape_when_the_client_lacks_changeAnnotationSupport()
    {
        // documentChanges alone (no changeAnnotationSupport) is exactly Visual Studio's
        // negotiated capability per Phase 0 — see docs/Rename-ChangeAnnotations-Implementation-Plan.md.
        SetChangeAnnotationSupport(documentChanges: true, changeAnnotationSupport: false);

        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"to be or not to be\")]\n" +
            "        public void ThenToBeOrNotToBe() { }\n" +
            "    }\n" +
            "}\n";

        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        const string featureText = "Feature: F\nScenario: S\n\tThen to be or not to be\n";
        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "to be or not to be";
        var stepOffset = featureText.IndexOf("\tThen " + stepText) + "\tThen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "to be and not to be"
            },
            CancellationToken.None);

        // Regression guard: structurally identical to the legacy (un-annotated) output.
        result.Should().NotBeNull();
        result!.DocumentChanges.Should().BeNull();
        result.ChangeAnnotations.Should().BeNull();
        result.Changes!.Should().ContainKey(featureUri);
        result.Changes.Should().ContainKey(csUri);
        result.Changes[featureUri].Should().ContainSingle(e => e.NewText == "to be and not to be");
        result.Changes[csUri].Should().ContainSingle(e => e.NewText == "\"to be and not to be\"");
    }

    // ── Regression: confirmed live in VS — after a successful rename, inlay
    //    hints silently disappeared for every step in the open feature file. HandleRenameAsync
    //    unconditionally invalidated the .feature match cache for every modified feature file,
    //    including ones still open in the editor. But applying the edit already triggers a real
    //    textDocument/didChange for open files, which reparses and correctly rebuilds the match
    //    cache through the normal sync pipeline — running our own invalidate afterward (it runs
    //    after awaiting the VS applyEdit round-trip, so it reliably loses that race) wipes out
    //    the freshly-rebuilt cache with nothing left to repopulate it, since the file's content
    //    isn't changing again. Invalidation should only apply to closed files, which never get a
    //    didChange and so would otherwise never get reparsed at all. ─────────────────────────────

    [Fact]
    public async Task Rename_does_not_invalidate_the_match_cache_for_an_open_feature_file()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"to be or not to be\")]\n" +
            "        public void ThenToBeOrNotToBe() { }\n" +
            "    }\n" +
            "}\n";
        const string featureText = "Feature: F\nScenario: S\n\tThen to be or not to be\n";

        // Both files are open — this is what makes applying the edit trigger a real didChange
        // (and thus a correct reparse) rather than needing our own invalidation as a fallback.
        SetupBuffers((csUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "to be or not to be";
        var stepOffset = featureText.IndexOf("\tThen " + stepText) + "\tThen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "to be and not to be"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        _matchService.DidNotReceive().InvalidateAllForDocument(featureUri.ToString());
    }

    [Fact]
    public async Task Rename_still_invalidates_the_match_cache_for_a_closed_feature_file()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Then(\"to be or not to be\")]\n" +
            "        public void ThenToBeOrNotToBe() { }\n" +
            "    }\n" +
            "}\n";

        // Only the .cs file is open; the .feature file is closed, so applying the edit will not
        // produce a didChange for it, and our own invalidation is the only way its stale match
        // cache entry ever gets cleared.
        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.Then,
            new Regex("^to be or not to be$"),
            specifiedExpression: "to be or not to be",
            line: 8, column: 9,
            method: "Steps.ThenToBeOrNotToBe()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        const string featureText = "Feature: F\nScenario: S\n\tThen to be or not to be\n";
        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Then", "to be or not to be", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "to be or not to be";
        var stepOffset = featureText.IndexOf("\tThen " + stepText) + "\tThen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 14),
                NewName = "to be and not to be"
            },
            CancellationToken.None);

        result.Should().NotBeNull();

        // Staged only until the client confirms.
        _matchService.DidNotReceive().InvalidateAllForDocument(Arg.Any<string>());

        await ConfirmAppliedAsync(sut, featureUri);

        _matchService.Received(1).InvalidateAllForDocument(featureUri.ToString());
    }

    [Fact]
    public async Task Rename_from_feature_without_session_resolves_binding_via_match_cache()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"I press add\")]\n" +
            "        public void GivenIPressAdd() { }\n" +
            "    }\n" +
            "}\n";

        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^I press add$"),
            specifiedExpression: "I press add",
            line: 8, column: 9,
            method: "Steps.GivenIPressAdd()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Given", "I press add", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        const string featureText = "Feature: F\nScenario: S\n\tGiven I press add\n";
        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "I press add";
        var stepOffset = featureText.IndexOf("\tGiven " + stepText) + "\tGiven ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10),
                NewName = "I choose add"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Changes!.Should().ContainKey(featureUri);
        result.Changes.Should().ContainKey(csUri);
    }

    // ── Regression: VS Code seeds the .feature rename dialog with the step's concrete text
    //    (real parameter values), not the abstract expression, since prepareRename returns a
    //    whole-line range. A rename submitted from the feature file must therefore be
    //    reconciled back to an abstract expression before validation/propagation — otherwise
    //    the parameter-count check always fails and the rename silently no-ops. ──────────────

    [Fact]
    public async Task Rename_from_feature_with_concrete_parameter_value_updates_feature_and_csharp()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"I have {int} cukes\")]\n" +
            "        public void GivenIHaveCukes(int count) { }\n" +
            "    }\n" +
            "}\n";

        const string featureText = "Feature: F\nScenario: S\n\tGiven I have 5 cukes\n";
        SetupBuffers((csUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^I have (-?\\d+) cukes$"),
            specifiedExpression: "I have {int} cukes",
            line: 8, column: 9,
            method: "Steps.GivenIHaveCukes()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Given", "I have 5 cukes", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "I have 5 cukes";
        var stepOffset = featureText.IndexOf("\tGiven " + stepText) + "\tGiven ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();

        // Simulates F2 on "cukes": VS Code seeds the dialog with the whole concrete line and the
        // user edits only the static wording, keeping the parameter value (5) untouched.
        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 15),
                NewName = "I have 5 pickles"
            },
            CancellationToken.None);

        result.Should().NotBeNull("a parameterized step rename from the .feature file must not silently no-op");
        result!.Changes!.Should().ContainKey(featureUri);
        result.Changes.Should().ContainKey(csUri);

        var featureEdit = result.Changes[featureUri].ToList();
        featureEdit.Should().ContainSingle();
        featureEdit[0].NewText.Should().Be("I have 5 pickles",
            "the concrete parameter value must be preserved in the feature file");

        var csEdit = result.Changes[csUri].ToList();
        csEdit.Should().ContainSingle();
        csEdit[0].NewText.Should().Be("\"I have {int} pickles\"",
            "the {int} parameter type must be preserved in the binding attribute, not the concrete value 5");
    }

    [Fact]
    public async Task Rename_from_feature_with_already_abstract_new_name_is_used_as_is()
    {
        // VS's custom "Rename Step" command (RenameStepCommand.cs) seeds its own prompt with the
        // binding's abstract expression (placeholders intact) regardless of whether the cursor was
        // in the .cs or .feature file, then submits that abstract text verbatim as `newName`. This
        // must not be mistaken for VS Code's concrete-text submission and rejected/mangled by the
        // parameter-value reconciliation added for that case.
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"I have {int} cukes\")]\n" +
            "        public void GivenIHaveCukes(int count) { }\n" +
            "    }\n" +
            "}\n";

        const string featureText = "Feature: F\nScenario: S\n\tGiven I have 5 cukes\n";
        SetupBuffers((csUri, csText), (featureUri, featureText));

        var binding = MakeBinding(
            ScenarioBlock.Given,
            new Regex("^I have (-?\\d+) cukes$"),
            specifiedExpression: "I have {int} cukes",
            line: 8, column: 9,
            method: "Steps.GivenIHaveCukes()");
        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "Given", "I have 5 cukes", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        var snapshot = new LspTextSnapshot(featureUri.ToString(), 1, featureText);
        const string stepText = "I have 5 cukes";
        var stepOffset = featureText.IndexOf("\tGiven " + stepText) + "\tGiven ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(snapshot, startOffset: stepOffset, length: stepText.Length),
            MatchResult.CreateMultiMatch(new[]
            {
                MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch)
            }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();

        // Simulates VS's custom command: the prompt was seeded with, and the user edited, the
        // abstract expression "I have {int} cukes" directly — not the concrete feature line.
        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 15),
                NewName = "I have {int} pickles"
            },
            CancellationToken.None);

        result.Should().NotBeNull("an already-abstract newName must not be rejected as an unreconcilable parameter-value change");
        result!.Changes!.Should().ContainKey(featureUri);
        result.Changes.Should().ContainKey(csUri);

        var featureEdit = result.Changes[featureUri].ToList();
        featureEdit.Should().ContainSingle();
        featureEdit[0].NewText.Should().Be("I have 5 pickles",
            "the concrete parameter value must still be preserved in the feature file");

        var csEdit = result.Changes[csUri].ToList();
        csEdit.Should().ContainSingle();
        csEdit[0].NewText.Should().Be("\"I have {int} pickles\"");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_redirects_from_feature_to_csharp_source()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");
        var csUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");
        var csPath = csUri.GetFileSystemPath();

        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [When(\"something happens\")]\n" +
            "        public void WhenSomethingHappens() { }\n" +
            "    }\n" +
            "}\n";

        SetupBuffers((csUri, csText));

        var binding = MakeBinding(
            ScenarioBlock.When,
            new Regex("^something happens$"),
            specifiedExpression: "something happens",
            line: 8, column: 9,
            method: "Steps.WhenSomethingHappens()");

        binding = new ProjectStepDefinitionBinding(
            binding.StepDefinitionType,
            binding.Regex,
            binding.Scope,
            new ProjectBindingImplementation(
                "Steps.WhenSomethingHappens()",
                null,
                new SourceLocation(csPath, 8, 9)),
            binding.Expression);

        _registryLookup.GetRegistryForUri(Arg.Any<DocumentUri>())
                       .Returns(ProjectBindingRegistry.FromBindings(new[] { binding }));

        var project = MakeTestProject();
        _scopeManager.ResolveOwners(featureUri).Returns(new[] { project });

        var matchSet = MakeFeatureMatchSet(
            featureUri.ToString(), binding,
            "When", "something happens", stepLine: 2, stepChar: 5);
        _matchService.TryGet(Arg.Any<MatchSetKey>(), out Arg.Any<FeatureBindingMatchSet>())
            .Returns(ci =>
            {
                ci[1] = matchSet;
                return true;
            });

        const string whenFeatureText = "Feature: F\nScenario: S\n\tWhen something happens\n";
        const string whenStepText = "something happens";
        var whenStepOffset = whenFeatureText.IndexOf("\tWhen " + whenStepText) + "\tWhen ".Length;
        var usageMatch = new StepBindingMatch(
            featureUri.ToString(),
            GherkinRange.FromPoint(
                new LspTextSnapshot(featureUri.ToString(), 1, whenFeatureText),
                startOffset: whenStepOffset, length: whenStepText.Length),
            MatchResult.CreateMultiMatch(new[] { MatchResultItem.CreateMatch(binding, ParameterMatch.NotMatch) }));
        _matchService.FindUsages(Arg.Any<SourceLocation>(), Arg.Any<IReadOnlyCollection<ProjectOwner>>())
                     .Returns(new[] { usageMatch });

        var sut = CreateSut();
        await sut.HandleSelectRenameTargetAsync(
            new SelectRenameTargetParams { Uri = featureUri.ToString(), Version = 0, AttributeIndex = 0 },
            CancellationToken.None);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10),
                NewName = "something changed"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Changes!.Should().ContainKey(csUri);

        var csEdit = result.Changes[csUri].ToList();
        csEdit.Should().ContainSingle();
        csEdit[0].NewText.Should().Be("\"something changed\"");
        csEdit[0].Range.Start.Line.Should().Be(6, "the [When] attribute literal is on 0-based line 6");
    }

    // ── Telemetry ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task HandleRenameAsync_emits_rename_telemetry_on_success()
    {
        // Arrange — set up a minimal rename that produces an edit
        const string csText = """
            using Reqnroll;
            namespace S;
            class C
            {
                [When("something")]
                void M() { }
            }
            """;
        var binding = new ProjectStepDefinitionBinding(
            ScenarioBlock.When,
            new Regex("^something$"),
            null,
            new ProjectBindingImplementation("C.M", null, new SourceLocation(CsPath, 5, 1)),
            "something");
        var registry = ProjectBindingRegistry.FromBindings(new[] { binding });
        _registryLookup.GetRegistryForUri(CsUri).Returns(registry);
        SetupBuffer(csText);

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);

        var result = await sut.HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position = new Position(4, 0),
                NewName = "something changed"
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        telemetry.Received(1).SendEvent(
            "Command.RenameStep",
            Arg.Is<Dictionary<string, object?>>(d =>
                false.Equals(d["Erroneous"])
                && (string)d["Origin"]! == "CSharpBinding"
                && 0.Equals(d["OccurrenceCount"])
                && d["DurationBucket"] is string));
    }

    [Fact]
    public async Task HandleRenameAsync_emits_erroneous_telemetry_with_a_reason_for_an_empty_new_name()
    {
        var telemetry = Substitute.For<ILspTelemetryService>();

        var act = () => CreateSutWithTelemetry(telemetry).HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position = new Position(4, 0),
                NewName = ""
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<RpcErrorException>();
        telemetry.Received(1).SendEvent(
            "Command.RenameStep",
            Arg.Is<Dictionary<string, object?>>(d =>
                true.Equals(d["Erroneous"]) && "InvalidRequest".Equals(d["Reason"])));
    }

    [Fact]
    public async Task HandleRenameAsync_reports_feature_origin_and_duration_on_a_rejected_rename()
    {
        var telemetry = Substitute.For<ILspTelemetryService>();
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/test.feature");

        var act = () => CreateSutWithTelemetry(telemetry).HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = featureUri },
                Position = new Position(2, 10),
                NewName = ""
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<RpcErrorException>();
        telemetry.Received(1).SendEvent(
            "Command.RenameStep",
            Arg.Is<Dictionary<string, object?>>(d =>
                "Feature".Equals(d["Origin"]) && d["DurationBucket"] is string && !d.ContainsKey("OccurrenceCount")));
    }

    [Fact]
    public async Task HandleRenameAsync_emits_erroneous_telemetry_with_a_reason_when_the_registry_is_invalid()
    {
        _registryLookup.GetRegistryForUri(CsUri).Returns(ProjectBindingRegistry.Invalid);
        var telemetry = Substitute.For<ILspTelemetryService>();

        var act = () => CreateSutWithTelemetry(telemetry).HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position = new Position(4, 0),
                NewName = "something changed"
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<RpcErrorException>();
        telemetry.Received(1).SendEvent(
            "Command.RenameStep",
            Arg.Is<Dictionary<string, object?>>(d =>
                true.Equals(d["Erroneous"]) && "RegistryInvalid".Equals(d["Reason"])));
    }

    [Fact]
    public async Task HandleRenameAsync_emits_erroneous_telemetry_with_a_reason_when_no_binding_resolves()
    {
        // A valid but empty registry: no binding at the cursor position.
        _registryLookup.GetRegistryForUri(CsUri)
            .Returns(ProjectBindingRegistry.FromBindings(Array.Empty<ProjectStepDefinitionBinding>()));
        var telemetry = Substitute.For<ILspTelemetryService>();

        var act = () => CreateSutWithTelemetry(telemetry).HandleRenameAsync(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier { Uri = CsUri },
                Position = new Position(4, 0),
                NewName = "something changed"
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<RpcErrorException>();
        telemetry.Received(1).SendEvent(
            "Command.RenameStep",
            Arg.Is<Dictionary<string, object?>>(d =>
                true.Equals(d["Erroneous"]) && "BindingNotResolved".Equals(d["Reason"])));
    }
}
