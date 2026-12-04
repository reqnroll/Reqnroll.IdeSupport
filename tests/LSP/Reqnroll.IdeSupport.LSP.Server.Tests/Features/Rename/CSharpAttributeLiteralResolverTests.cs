using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.Documents;
using Reqnroll.IdeSupport.LSP.Core.Parsing.CSharp;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Server.Features.Rename;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Features.Rename;

public class CSharpAttributeLiteralResolverTests
{
    // ── ReconcileParameterTokens unit behaviour ─────────────────────────────────────────

    [Theory]
    // regex-form edit over a Cucumber source → Cucumber type retained
    [InlineData("the first number is {int}", "the first no is (.*)", "the first no is {int}")]
    // Cucumber-form edit over a Cucumber source → verbatim
    [InlineData("the first number is {int}", "the first no is {int}", "the first no is {int}")]
    // regex source stays regex
    [InlineData("the first number is (.*)", "the first no is (.*)", "the first no is (.*)")]
    // multiple params, mixed forms → each slot takes the source token positionally
    [InlineData("a {int} b {string}", "x (.*) y (.*)", "x {int} y {string}")]
    // no parameters → verbatim
    [InlineData("just text", "renamed text", "renamed text")]
    // slot-count mismatch → user text honoured verbatim
    [InlineData("a {int}", "a {int} {word}", "a {int} {word}")]
    public void ReconcileParameterTokens_preserves_original_slot_tokens(
        string source, string newName, string expected)
    {
        CSharpAttributeLiteralResolver.ReconcileParameterTokens(source, newName).Should().Be(expected);
    }

    // ── FindAttributeLiteralAsync: method-name-style bindings ────

    private static readonly DocumentUri CsUri = DocumentUri.FromFileSystemPath("/workspace/Steps.cs");

    private static CSharpAttributeLiteralResolver CreateSut(string csText)
    {
        var documentBuffer = Substitute.For<IDocumentBufferService>();
        documentBuffer
            .TryGet(Arg.Any<DocumentUri>(), out Arg.Any<DocumentBuffer?>())
            .Returns(ci =>
            {
                ci[1] = new DocumentBuffer(CsUri, 1, csText);
                return true;
            });

        return new CSharpAttributeLiteralResolver(
            new CSharpFileTextCache(),
            documentBuffer,
            Substitute.For<IIdeSupportLogger>(),
            new FileSystemForIDE());
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_returns_null_for_a_method_name_style_binding_instead_of_a_nearby_methods_literal()
    {
        // Regression: a bare [Given] with no explicit expression (method-name-style)
        // has no string-literal attribute argument anywhere in the file, by definition. The
        // resolver's "nearest candidate method" fallback has nothing of this binding's own
        // to find and must not silently snap to a geometrically nearby method that DOES carry a literal —
        // misattributing that unrelated method's expression to this binding's rename (confirmed live
        // in VS: renaming a lone "the first number is 50" step offered "the second number is {int}"
        // from an unrelated nearby method as the placeholder).
        const string csText =
            "using Reqnroll;\n" +                                        // line 1
            "namespace N\n" +                                            // 2
            "{\n" +                                                     // 3
            "    [Binding]\n" +                                          // 4
            "    public class Steps\n" +                                 // 5
            "    {\n" +                                                 // 6
            "        [Given]\n" +                                       // 7 (0-based line 6)
            "        public void The_First_Number_Is_P0(int p0) { }\n" + // 8
            "\n" +                                                       // 9
            "        [Given(\"the second number is {int}\")]\n" +       // 10
            "        public void GivenTheSecondNumberIs(int p0) { }\n" + // 11
            "    }\n" +
            "}\n";

        var implementation = new ProjectBindingImplementation(
            "N.Steps.The_First_Number_Is_P0(Int32)", new[] { "System.Int32" },
            new SourceLocation(CsUri.GetFileSystemPath()!, sourceFileLine: 8, sourceFileColumn: 9));
        var binding = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given,
            new Regex(@"^(?i)The(?:[^\w\p{Sc}]*)First(?:[^\w\p{Sc}]*)Number(?:[^\w\p{Sc}]*)Is(?:[^\w\p{Sc}]*)(?<p0>.*?)(?:[^\w\p{Sc}]*)$"),
            null, implementation, specifiedExpression: null, error: null, attributeSourceLine: 7);

        var literal = await CreateSut(csText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().BeNull(
            "a method-name-style binding has no literal to find, and must not fall back to an unrelated method's");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_returns_null_for_a_constant_expression_instead_of_a_nearby_methods_literal()
    {
        // A binding whose expression is a constant carries the compiled value (from the connector,
        // or kept from it across edits) and its attribute line. That attribute has no literal to
        // rewrite, so the resolver must not fall back to a nearby method that does have one.
        const string csText =
            "using Reqnroll;\n" +                                         // line 1
            "namespace N\n" +                                             // 2
            "{\n" +                                                      // 3
            "    [Binding]\n" +                                           // 4
            "    public class Steps\n" +                                  // 5
            "    {\n" +                                                  // 6
            "        [Given(Texts.Login)]\n" +                           // 7
            "        public void GivenILogIn() { }\n" +                  // 8
            "\n" +                                                        // 9
            "        [Given(\"the second number is {int}\")]\n" +        // 10
            "        public void GivenTheSecondNumberIs(int p0) { }\n" +  // 11
            "    }\n" +
            "}\n";

        var implementation = new ProjectBindingImplementation(
            "N.Steps.GivenILogIn", Array.Empty<string>(),
            new SourceLocation(CsUri.GetFileSystemPath()!, sourceFileLine: 8, sourceFileColumn: 21));
        var binding = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex("^I log in$"), null, implementation,
            specifiedExpression: "I log in", error: null, attributeSourceLine: 7);

        var literal = await CreateSut(csText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().BeNull("the binding's own attribute has no literal, and another method's must not be rewritten");
    }

    // ── Several same-type attributes on one method ─────────────────────────
    //    The binding being renamed is the SECOND [Given] on the method. A connector-discovered
    //    binding either carries no AttributeSourceLine, or carries the one ConnectorDiscoveryService
    //    backfills via BindingImporter.TryGetAttributeSourceLine — which returns the FIRST matching
    //    attribute of the method for every binding on it. The resolver must not silently fall back
    //    to the first literal: pick the one the binding's expression identifies, or refuse.

    private const string TwoGivenAttributesText =
        "using Reqnroll;\n" +                                       // line 1
        "namespace N\n" +                                           // 2
        "{\n" +                                                     // 3
        "    [Binding]\n" +                                         // 4
        "    public class Steps\n" +                                // 5
        "    {\n" +                                                 // 6
        "        [Given(\"the first number is {int}\")]\n" +        // 7 (0-based line 6)
        "        [Given(\"the second number is {int}\")]\n" +       // 8 (0-based line 7)
        "        public void GivenANumber(int p0) { }\n" +          // 9
        "    }\n" +
        "}\n";

    private static ProjectStepDefinitionBinding MakeGivenBinding(
        string regex, string specifiedExpression, int? attributeSourceLine)
    {
        var implementation = new ProjectBindingImplementation(
            "Steps.GivenANumber(Int32)", new[] { "System.Int32" },
            new SourceLocation(CsUri.GetFileSystemPath()!, sourceFileLine: 9, sourceFileColumn: 21));
        return new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex(regex), null, implementation,
            specifiedExpression, error: null, attributeSourceLine: attributeSourceLine);
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_picks_the_second_attribute_by_its_authored_expression_when_there_is_no_attribute_line()
    {
        var binding = MakeGivenBinding(
            "^the second number is (-?\\d+)$", "the second number is {int}", attributeSourceLine: null);

        var literal = await CreateSut(TwoGivenAttributesText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().NotBeNull();
        literal!.Token.ValueText.Should().Be("the second number is {int}");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_picks_the_second_attribute_when_the_registry_holds_a_regex_projection()
    {
        // The registry expression is the regex projection of the Cucumber expression (the F16
        // shape), so it never equals either literal's text; the static text around the
        // parameter slots still identifies the second attribute.
        var binding = MakeGivenBinding(
            "^the second number is (.*)$", "the second number is (.*)", attributeSourceLine: null);

        var literal = await CreateSut(TwoGivenAttributesText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().NotBeNull();
        literal!.Token.ValueText.Should().Be("the second number is {int}");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_picks_the_second_attribute_when_the_backfilled_attribute_line_points_at_the_first()
    {
        // ConnectorDiscoveryService backfills line 7 (the method's first [Given]) for both bindings.
        var binding = MakeGivenBinding(
            "^the second number is (-?\\d+)$", "the second number is {int}", attributeSourceLine: 7);

        var literal = await CreateSut(TwoGivenAttributesText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().NotBeNull();
        literal!.Token.ValueText.Should().Be("the second number is {int}");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_keeps_the_exact_attribute_line_match_when_its_literal_was_edited_since_discovery()
    {
        // Syntax-discovered binding on line 8 whose literal was edited in the buffer after
        // discovery: no literal matches the stale expression, so the exact line still decides.
        var binding = MakeGivenBinding(
            "^the 2nd number is (-?\\d+)$", "the 2nd number is {int}", attributeSourceLine: 8);

        var literal = await CreateSut(TwoGivenAttributesText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().NotBeNull();
        literal!.Token.ValueText.Should().Be("the second number is {int}");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_refuses_when_no_attribute_matches_the_expression_and_there_is_no_attribute_line()
    {
        // A stale expression (the source changed since the last build) that matches neither
        // literal: guessing the first one would rewrite an unrelated step definition.
        var binding = MakeGivenBinding(
            "^the 2nd number is (-?\\d+)$", "the 2nd number is {int}", attributeSourceLine: null);

        var literal = await CreateSut(TwoGivenAttributesText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().BeNull("neither attribute can be identified as this binding's, so none may be rewritten");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_refuses_when_the_projected_expression_matches_several_attributes()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"a {int} item\")]\n" +
            "        [Given(\"a {word} item\")]\n" +
            "        public void GivenAnItem(string p0) { }\n" +
            "    }\n" +
            "}\n";
        var binding = MakeGivenBinding("^a (.*) item$", "a (.*) item", attributeSourceLine: null);

        var literal = await CreateSut(csText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().BeNull("both attributes have the same shape, so neither can be identified as this binding's");
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_still_selects_a_single_attribute_regardless_of_its_text()
    {
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"the only number is {int}\")]\n" +
            "        public void GivenANumber(int p0) { }\n" +
            "    }\n" +
            "}\n";
        var binding = MakeGivenBinding(
            "^the stale number is (.*)$", "the stale number is {int}", attributeSourceLine: null);

        var literal = await CreateSut(csText).FindAttributeLiteralAsync(CsUri, binding);

        literal.Should().NotBeNull();
        literal!.Token.ValueText.Should().Be("the only number is {int}");
    }

    // ── Shared syntax-tree cache wiring ────────────────────────────────────

    /// <summary>Wraps a real <see cref="CSharpSyntaxTreeCache"/>, recording the root returned on
    /// each call — used to confirm <see cref="CSharpAttributeLiteralResolver"/> routes through the
    /// shared cache instead of parsing the file itself on every call.</summary>
    private sealed class RecordingSyntaxTreeCache : ICSharpSyntaxTreeCache
    {
        private readonly CSharpSyntaxTreeCache _inner = new();
        public List<SyntaxNode> ReturnedRoots { get; } = new();

        public SyntaxNode? GetOrParseFromDisk(string filePath, IFileSystemForIDE fileSystem)
            => _inner.GetOrParseFromDisk(filePath, fileSystem);

        public SyntaxNode GetOrParse(string filePath, string text)
        {
            var root = _inner.GetOrParse(filePath, text);
            ReturnedRoots.Add(root);
            return root;
        }

        public void Invalidate(string filePath) => _inner.Invalidate(filePath);
    }

    [Fact]
    public async Task FindAttributeLiteralAsync_reuses_the_cached_parse_for_a_second_binding_in_the_same_unchanged_file()
    {
        // RenameTargetsHandler's multi-attribute picker calls
        // FindAttributeLiteralAsync once per binding attribute found on the same method — which must
        // not re-parse the whole file from scratch on every call. Two bindings against the same
        // unchanged file must share one parsed root.
        const string csText =
            "using Reqnroll;\n" +
            "namespace N\n" +
            "{\n" +
            "    [Binding]\n" +
            "    public class Steps\n" +
            "    {\n" +
            "        [Given(\"a step\")]\n" +
            "        [When(\"a step\")]\n" +
            "        public void AStep() { }\n" +
            "    }\n" +
            "}\n";

        var documentBuffer = Substitute.For<IDocumentBufferService>();
        documentBuffer
            .TryGet(Arg.Any<DocumentUri>(), out Arg.Any<DocumentBuffer?>())
            .Returns(ci =>
            {
                ci[1] = new DocumentBuffer(CsUri, 1, csText);
                return true;
            });

        var cache = new RecordingSyntaxTreeCache();
        var sut = new CSharpAttributeLiteralResolver(
            new CSharpFileTextCache(), documentBuffer, Substitute.For<IIdeSupportLogger>(),
            new FileSystemForIDE(), cache);

        var implementation = new ProjectBindingImplementation(
            "N.Steps.AStep()", Array.Empty<string>(),
            new SourceLocation(CsUri.GetFileSystemPath()!, sourceFileLine: 9, sourceFileColumn: 9));
        var givenBinding = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex("^a step$"), null, implementation,
            specifiedExpression: "a step", error: null, attributeSourceLine: 7);
        var whenBinding = new ProjectStepDefinitionBinding(
            ScenarioBlock.When, new Regex("^a step$"), null, implementation,
            specifiedExpression: "a step", error: null, attributeSourceLine: 8);

        await sut.FindAttributeLiteralAsync(CsUri, givenBinding);
        await sut.FindAttributeLiteralAsync(CsUri, whenBinding);

        cache.ReturnedRoots.Should().HaveCount(2);
        cache.ReturnedRoots[1].Should().BeSameAs(cache.ReturnedRoots[0]);
    }

    // ── Shared helpers for the tests below ─────────────────────────────────

    /// <summary>A step class whose single method <c>GivenCukes</c> carries <paramref name="attributeLines"/>,
    /// which start on line 7 (0-based line 6).</summary>
    private static string StepsClassWith(params string[] attributeLines) =>
        "using Reqnroll;\n" +
        "namespace N\n" +
        "{\n" +
        "    [Binding]\n" +
        "    public class Steps\n" +
        "    {\n" +
        string.Concat(attributeLines.Select(l => l + "\n")) +
        "        public void GivenCukes(int n) { }\n" +
        "    }\n" +
        "}\n";

    private static ProjectStepDefinitionBinding MakeBinding(
        ScenarioBlock stepType, string specifiedExpression, int sourceFileLine, int? attributeSourceLine,
        string? sourceFile = null) =>
        new(stepType, new Regex(".*"), null,
            new ProjectBindingImplementation(
                "N.Steps.GivenCukes(Int32)", new[] { "System.Int32" },
                new SourceLocation(sourceFile ?? CsUri.GetFileSystemPath()!, sourceFileLine, sourceFileColumn: 9)),
            specifiedExpression, error: null, attributeSourceLine: attributeSourceLine);

    private static async Task<LiteralExpressionSyntax> ResolveSingleAttributeLiteralAsync(string csText)
    {
        var binding = MakeBinding(ScenarioBlock.Given, "I have (\\d+) cukes", sourceFileLine: 0, attributeSourceLine: null);
        var literal = await CreateSut(csText).FindAttributeLiteralAsync(CsUri, binding);
        literal.Should().NotBeNull();
        return literal!;
    }

    private static string TextAt(string text, LspRange range)
    {
        var lines = text.Split('\n');
        range.Start.Line.Should().Be(range.End.Line, "the tests below only take single-line ranges");
        return lines[range.Start.Line].Substring(range.Start.Character, range.End.Character - range.Start.Character);
    }

    private static int LineOf(LiteralExpressionSyntax literal) =>
        literal.GetLocation().GetLineSpan().StartLinePosition.Line;

    private static void ShouldBeRange(LspRange range, int startLine, int startCharacter, int endLine, int endCharacter)
    {
        range.Start.Line.Should().Be(startLine);
        range.Start.Character.Should().Be(startCharacter);
        range.End.Line.Should().Be(endLine);
        range.End.Character.Should().Be(endCharacter);
    }

    // ── GetLiteralInnerRange: the text the rename box is seeded with ──────

    [Fact]
    public async Task GetLiteralInnerRange_excludes_the_quotes_of_a_regular_literal()
    {
        var csText = StepsClassWith("        [Given(\"I have (\\\\d+) cukes\")]");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        ShouldBeRange(range, 6, 16, 6, 35);
        TextAt(csText, range).Should().Be("I have (\\\\d+) cukes");
    }

    [Fact]
    public async Task GetLiteralInnerRange_excludes_the_at_sign_and_quotes_of_a_verbatim_literal()
    {
        var csText = StepsClassWith("        [Given(@\"I have (\\d+) cukes\")]");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        ShouldBeRange(range, 6, 17, 6, 35);
        TextAt(csText, range).Should().Be("I have (\\d+) cukes");
    }

    [Fact]
    public async Task GetLiteralInnerRange_excludes_every_delimiter_quote_of_a_single_line_raw_literal()
    {
        var csText = StepsClassWith("        [Given(\"\"\"I have (\\d+) cukes\"\"\")]");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        ShouldBeRange(range, 6, 18, 6, 36);
        TextAt(csText, range).Should().Be("I have (\\d+) cukes");
    }

    [Fact]
    public async Task GetLiteralInnerRange_excludes_a_longer_raw_delimiter()
    {
        var csText = StepsClassWith("        [Given(\"\"\"\"the \"\"\"OK\"\"\" button\"\"\"\")]");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        TextAt(csText, range).Should().Be("the \"\"\"OK\"\"\" button");
    }

    [Fact]
    public async Task GetLiteralInnerRange_covers_only_the_content_line_of_a_multi_line_raw_literal()
    {
        var csText = StepsClassWith(
            "        [Given(\"\"\"",
            "            I have (\\d+) cukes",
            "            \"\"\")]");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        ShouldBeRange(range, 7, 12, 7, 30);
        TextAt(csText, range).Should().Be("I have (\\d+) cukes");
    }

    [Fact]
    public async Task GetLiteralInnerRange_handles_crlf_line_breaks_in_a_multi_line_raw_literal()
    {
        var csText = StepsClassWith(
            "        [Given(\"\"\"\r",
            "            I have (\\d+) cukes\r",
            "            \"\"\")]\r");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        ShouldBeRange(range, 7, 12, 7, 30);
    }

    [Fact]
    public async Task GetLiteralInnerRange_starts_a_multi_line_raw_literal_with_a_blank_first_line_on_that_line()
    {
        var csText = StepsClassWith(
            "        [Given(\"\"\"",
            "",
            "            I have cukes",
            "            \"\"\")]");

        var range = CSharpAttributeLiteralResolver.GetLiteralInnerRange(await ResolveSingleAttributeLiteralAsync(csText));

        ShouldBeRange(range, 7, 0, 8, 24);
    }

    // ── BuildEdit: the literal written back keeps the literal's own form ─

    private static TextEdit BuildEdit(LiteralExpressionSyntax literal, string newName) =>
        CreateSut(string.Empty).BuildEdit(literal, newName)!;

    [Fact]
    public async Task BuildEdit_keeps_a_single_line_raw_literal_raw_and_unescaped()
    {
        var csText = StepsClassWith("        [Given(\"\"\"I have (\\d+) cukes\"\"\")]");

        var edit = BuildEdit(await ResolveSingleAttributeLiteralAsync(csText), "I have (\\d+) apples");

        ShouldBeRange(edit.Range, 6, 15, 6, 39);
        edit.NewText.Should().Be("\"\"\"I have (\\d+) apples\"\"\"");
    }

    [Fact]
    public async Task BuildEdit_keeps_the_delimiters_and_indentation_of_a_multi_line_raw_literal()
    {
        var csText = StepsClassWith(
            "        [Given(\"\"\"",
            "            I have (\\d+) cukes",
            "            \"\"\")]");

        var edit = BuildEdit(await ResolveSingleAttributeLiteralAsync(csText), "I have (\\d+) apples");

        ShouldBeRange(edit.Range, 6, 15, 8, 15);
        edit.NewText.Should().Be("\"\"\"\n            I have (\\d+) apples\n            \"\"\"");
    }

    [Theory]
    // quotes inside the content are fine in a raw literal
    [InlineData("the \"OK\" button", "\"\"\"the \"OK\" button\"\"\"")]
    // a single-line raw literal cannot end with a quote: a regular literal has the same value
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    // nor start with one
    [InlineData("\"hi\" said", "\"\\\"hi\\\" said\"")]
    // a quote run as long as the delimiter would close the literal early
    [InlineData("a \"\"\" b", "\"a \\\"\\\"\\\" b\"")]
    public async Task BuildEdit_writes_a_regular_literal_only_when_the_new_text_cannot_stay_raw(
        string newName, string expectedNewText)
    {
        var csText = StepsClassWith("        [Given(\"\"\"I have cukes\"\"\")]");

        var edit = BuildEdit(await ResolveSingleAttributeLiteralAsync(csText), newName);

        edit.NewText.Should().Be(expectedNewText);
    }

    [Fact]
    public async Task BuildEdit_keeps_a_multi_line_raw_literal_raw_when_the_new_text_ends_with_a_quote()
    {
        var csText = StepsClassWith(
            "        [Given(\"\"\"",
            "            I have cukes",
            "            \"\"\")]");

        var edit = BuildEdit(await ResolveSingleAttributeLiteralAsync(csText), "say \"hi\"");

        edit.NewText.Should().Be("\"\"\"\n            say \"hi\"\n            \"\"\"");
    }

    [Fact]
    public async Task BuildEdit_writes_a_regular_literal_for_a_raw_literal_whose_content_spans_several_lines()
    {
        // The written content differs from the value by the indentation the compiler removes, so
        // it cannot be replaced in place.
        var csText = StepsClassWith(
            "        [Given(\"\"\"",
            "            I have",
            "            cukes",
            "            \"\"\")]");

        var edit = BuildEdit(await ResolveSingleAttributeLiteralAsync(csText), "I have apples");

        edit.NewText.Should().Be("\"I have apples\"");
    }

    [Fact]
    public async Task BuildEdit_keeps_a_verbatim_literal_verbatim()
    {
        var csText = StepsClassWith("        [Given(@\"I have (\\d+) cukes\")]");

        var edit = BuildEdit(await ResolveSingleAttributeLiteralAsync(csText), "I have (\\d+) apples");

        ShouldBeRange(edit.Range, 6, 15, 6, 36);
        edit.NewText.Should().Be("@\"I have (\\d+) apples\"");
    }

    // ── Choosing the literal: non-literal arguments ───────────────────────

    private const string NameofThenLiteralText =
        "using Reqnroll;\n" +                                        // line 1
        "namespace N\n" +                                            // 2
        "{\n" +                                                      // 3
        "    [Binding]\n" +                                          // 4
        "    public class Steps\n" +                                 // 5
        "    {\n" +                                                  // 6
        "        [Given(nameof(GivenILogIn))]\n" +                   // 7
        "        public void GivenILogIn() { }\n" +                  // 8
        "\n" +                                                       // 9
        "        [Given(\"the second number is {int}\")]\n" +        // 10
        "        public void GivenTheSecondNumberIs(int p0) { }\n" + // 11
        "    }\n" +
        "}\n";

    [Fact]
    public async Task ResolveAttributeLiteralAsync_finds_nothing_to_rewrite_for_a_nameof_argument()
    {
        var binding = MakeBinding(ScenarioBlock.Given, "GivenILogIn", sourceFileLine: 8, attributeSourceLine: 7);

        var resolution = await CreateSut(NameofThenLiteralText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull("the binding's own attribute has no literal, and another method's must not be rewritten");
        resolution.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_falls_back_to_the_nearest_method_when_the_attribute_line_holds_no_attribute()
    {
        // The recorded attribute line (9, blank) drifted from the live buffer: no attribute of any
        // kind is on it, so this is not a non-literal argument and the nearest method decides.
        var binding = MakeBinding(ScenarioBlock.Given, "the second number is {int}", sourceFileLine: 11, attributeSourceLine: 9);

        var resolution = await CreateSut(NameofThenLiteralText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().NotBeNull();
        resolution.Literal!.Token.ValueText.Should().Be("the second number is {int}");
    }

    // ── Choosing the literal: nearest-method fallback ─────────────────────

    private const string TwoMethodsText =
        "using Reqnroll;\n" +                    // line 1
        "namespace N\n" +                        // 2
        "{\n" +                                  // 3
        "    [Binding]\n" +                      // 4
        "    public class Steps\n" +             // 5
        "    {\n" +                              // 6
        "        [Given(\"first\")]\n" +         // 7
        "        public void First() { }\n" +    // 8
        "        [Given(\"second\")]\n" +        // 9
        "        public void Second() { }\n" +   // 10
        "    }\n" +
        "}\n";

    [Theory]
    // line 9 is as far from First (line 8) as from Second (line 10): the earlier method wins
    [InlineData(9, "first")]
    [InlineData(8, "first")]
    [InlineData(10, "second")]
    [InlineData(11, "second")]
    public async Task ResolveAttributeLiteralAsync_without_an_attribute_line_picks_the_method_nearest_to_the_binding_line(
        int sourceFileLine, string expectedLiteral)
    {
        var binding = MakeBinding(ScenarioBlock.Given, "a stale expression", sourceFileLine, attributeSourceLine: null);

        var resolution = await CreateSut(TwoMethodsText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().NotBeNull();
        resolution.Literal!.Token.ValueText.Should().Be(expectedLiteral);
    }

    // ── Choosing the literal: several attributes on one line or one method ─

    [Fact]
    public async Task ResolveAttributeLiteralAsync_refuses_a_stale_expression_when_several_attributes_share_the_attribute_line()
    {
        // Several attributes on line 7 give the line no deciding power, and the text matches neither.
        var csText = StepsClassWith("        [Given(\"a\")][Given(\"b\")]");
        var binding = MakeBinding(ScenarioBlock.Given, "c", sourceFileLine: 8, attributeSourceLine: 7);

        var resolution = await CreateSut(csText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeTrue();
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task ResolveAttributeLiteralAsync_picks_by_text_among_several_attributes_on_the_attribute_line(string expression)
    {
        var csText = StepsClassWith("        [Given(\"a\")][Given(\"b\")]");
        var binding = MakeBinding(ScenarioBlock.Given, expression, sourceFileLine: 8, attributeSourceLine: 7);

        var resolution = await CreateSut(csText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().NotBeNull();
        resolution.Literal!.Token.ValueText.Should().Be(expression);
    }

    private static readonly string SameTextTwiceText = StepsClassWith(
        "        [Given(\"a step\")]",   // line 7 (0-based 6)
        "        [Given(\"a step\")]");  // line 8 (0-based 7)

    [Theory]
    [InlineData(7, 6)]
    [InlineData(8, 7)]
    public async Task ResolveAttributeLiteralAsync_picks_the_attribute_line_among_attributes_with_the_same_text(
        int attributeSourceLine, int expectedZeroBasedLine)
    {
        var binding = MakeBinding(ScenarioBlock.Given, "a step", sourceFileLine: 9, attributeSourceLine);

        var resolution = await CreateSut(SameTextTwiceText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().NotBeNull();
        LineOf(resolution.Literal!).Should().Be(expectedZeroBasedLine);
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_refuses_attributes_with_the_same_text_when_there_is_no_attribute_line()
    {
        var binding = MakeBinding(ScenarioBlock.Given, "a step", sourceFileLine: 9, attributeSourceLine: null);

        var resolution = await CreateSut(SameTextTwiceText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeTrue();
    }

    private static readonly string SameShapeTwiceText = StepsClassWith(
        "        [Given(\"a {int} item\")]",   // line 7 (0-based 6)
        "        [Given(\"a {word} item\")]");  // line 8 (0-based 7)

    [Theory]
    [InlineData(7, "a {int} item")]
    [InlineData(8, "a {word} item")]
    public async Task ResolveAttributeLiteralAsync_picks_the_attribute_line_among_attributes_with_the_same_shape(
        int attributeSourceLine, string expectedLiteral)
    {
        // The registry holds the regex projection, which matches both attributes by shape.
        var binding = MakeBinding(ScenarioBlock.Given, "a (.*) item", sourceFileLine: 9, attributeSourceLine);

        var resolution = await CreateSut(SameShapeTwiceText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().NotBeNull();
        resolution.Literal!.Token.ValueText.Should().Be(expectedLiteral);
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_refuses_when_the_shape_matches_another_attribute_than_the_attribute_line()
    {
        // Line 7 holds "the first number is {int}", but the expression's shape matches only the
        // second attribute: the two pieces of evidence disagree.
        var binding = MakeGivenBinding("^the second number is (.*)$", "the second number is (.*)", attributeSourceLine: 7);

        var resolution = await CreateSut(TwoGivenAttributesText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeTrue();
    }

    // ── NotFound vs Ambiguous ─────────────────────────────────────────────

    [Fact]
    public async Task ResolveAttributeLiteralAsync_reports_a_method_name_style_binding_as_not_found_rather_than_ambiguous()
    {
        var binding = new ProjectStepDefinitionBinding(
            ScenarioBlock.Given, new Regex("^I have cukes$"), null,
            new ProjectBindingImplementation(
                "N.Steps.GivenCukes(Int32)", new[] { "System.Int32" },
                new SourceLocation(CsUri.GetFileSystemPath()!, sourceFileLine: 8, sourceFileColumn: 9)),
            specifiedExpression: null, error: null, attributeSourceLine: 7);

        var resolution = await CreateSut(StepsClassWith("        [Given]")).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_reports_a_file_without_step_attribute_literals_as_not_found()
    {
        var binding = MakeBinding(ScenarioBlock.Given, "I have cukes", sourceFileLine: 8, attributeSourceLine: null);

        var resolution = await CreateSut(StepsClassWith("        [Obsolete(\"I have cukes\")]"))
            .ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_reports_an_unmatched_expression_among_several_attributes_as_ambiguous()
    {
        var binding = MakeGivenBinding("^the 2nd number is (-?\\d+)$", "the 2nd number is {int}", attributeSourceLine: null);

        var resolution = await CreateSut(TwoGivenAttributesText).ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeTrue();
    }

    // ── Attribute names ───────────────────────────────────────────────────

    [Theory]
    [InlineData("StepDefinition", ScenarioBlock.Given, true)]
    [InlineData("StepDefinition", ScenarioBlock.When, true)]
    [InlineData("StepDefinitionAttribute", ScenarioBlock.Then, true)]
    [InlineData("GivenAttribute", ScenarioBlock.Given, true)]
    [InlineData("Reqnroll.Given", ScenarioBlock.Given, true)]
    [InlineData("Reqnroll.WhenAttribute", ScenarioBlock.When, true)]
    [InlineData("When", ScenarioBlock.When, true)]
    [InlineData("Then", ScenarioBlock.Then, true)]
    [InlineData("When", ScenarioBlock.Given, false)]
    [InlineData("Given", ScenarioBlock.Then, false)]
    [InlineData("ThenAttribute", ScenarioBlock.When, false)]
    // a binding of unknown kind accepts any of Given/When/Then, but no other attribute
    [InlineData("Given", ScenarioBlock.Unknown, true)]
    [InlineData("When", ScenarioBlock.Unknown, true)]
    [InlineData("Then", ScenarioBlock.Unknown, true)]
    [InlineData("Obsolete", ScenarioBlock.Unknown, false)]
    [InlineData("Attribute", ScenarioBlock.Unknown, false)]
    public async Task ResolveAttributeLiteralAsync_recognizes_step_attributes_by_name(
        string attributeName, ScenarioBlock stepType, bool expectFound)
    {
        var csText = StepsClassWith($"        [{attributeName}(\"I have cukes\")]");
        var binding = MakeBinding(stepType, "I have cukes", sourceFileLine: 8, attributeSourceLine: 7);

        var resolution = await CreateSut(csText).ResolveAttributeLiteralAsync(CsUri, binding);

        if (expectFound)
            resolution.Literal!.Token.ValueText.Should().Be("I have cukes");
        else
            resolution.Literal.Should().BeNull();
    }

    // ── Text sources ──────────────────────────────────────────────────────

    private static string StepsClassSaying(string text) => StepsClassWith($"        [Given(\"{text}\")]");

    private static CSharpAttributeLiteralResolver CreateSut(
        ICSharpFileTextCache csharpFileTextCache, string? documentBufferText, IFileSystemForIDE fileSystem)
    {
        var documentBuffer = Substitute.For<IDocumentBufferService>();
        documentBuffer
            .TryGet(Arg.Any<DocumentUri>(), out Arg.Any<DocumentBuffer?>())
            .Returns(ci =>
            {
                ci[1] = documentBufferText == null ? null : new DocumentBuffer(CsUri, 1, documentBufferText);
                return documentBufferText != null;
            });

        return new CSharpAttributeLiteralResolver(
            csharpFileTextCache, documentBuffer, Substitute.For<IIdeSupportLogger>(), fileSystem);
    }

    private static IFileSystemForIDE FileSystemWith(string path, string? text)
    {
        var fileSystem = Substitute.For<IFileSystemForIDE>();
        fileSystem.File.Exists(path).Returns(text != null);
        if (text != null)
            fileSystem.File.ReadAllTextAsync(path, Arg.Any<CancellationToken>()).Returns(text);
        return fileSystem;
    }

    private static ICSharpFileTextCache CacheWith(DocumentUri uri, string? text)
    {
        var cache = new CSharpFileTextCache();
        if (text != null)
            cache.Update(uri, text);
        return cache;
    }

    [Theory]
    [InlineData(true, true, "from the open editor")]
    [InlineData(true, false, "from the open editor")]
    [InlineData(false, true, "from the document buffer")]
    [InlineData(false, false, "from disk")]
    public async Task ResolveAttributeLiteralAsync_reads_the_open_editor_text_before_the_document_buffer_before_disk(
        bool editorOpen, bool bufferPresent, string expectedLiteral)
    {
        var csPath = CsUri.GetFileSystemPath()!;
        var sut = CreateSut(
            CacheWith(CsUri, editorOpen ? StepsClassSaying("from the open editor") : null),
            bufferPresent ? StepsClassSaying("from the document buffer") : null,
            FileSystemWith(csPath, StepsClassSaying("from disk")));
        var binding = MakeBinding(ScenarioBlock.Given, "stale", sourceFileLine: 8, attributeSourceLine: 7);

        var resolution = await sut.ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal!.Token.ValueText.Should().Be(expectedLiteral);
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_reports_not_found_when_no_text_source_has_the_file()
    {
        var sut = CreateSut(new CSharpFileTextCache(), null, FileSystemWith(CsUri.GetFileSystemPath()!, null));
        var binding = MakeBinding(ScenarioBlock.Given, "stale", sourceFileLine: 8, attributeSourceLine: 7);

        var resolution = await sut.ResolveAttributeLiteralAsync(CsUri, binding);

        resolution.Literal.Should().BeNull();
        resolution.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_looks_up_the_open_editor_text_by_the_request_uri_of_a_cs_request()
    {
        // The client's own URI spelling is the cache key; a URI rebuilt from the path may not match it.
        var cache = Substitute.For<ICSharpFileTextCache>();
        cache.TryGet(Arg.Any<DocumentUri>(), out Arg.Any<string?>())
            .Returns(ci =>
            {
                ci[1] = StepsClassSaying("from the open editor");
                return true;
            });
        var sut = CreateSut(cache, null, FileSystemWith(CsUri.GetFileSystemPath()!, null));
        var binding = MakeBinding(ScenarioBlock.Given, "stale", sourceFileLine: 8, attributeSourceLine: 7);

        await sut.ResolveAttributeLiteralAsync(CsUri, binding);

        cache.Received(1).TryGet(Arg.Is<DocumentUri>(u => ReferenceEquals(u, CsUri)), out Arg.Any<string?>());
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_reads_the_bindings_source_file_for_a_feature_request()
    {
        var featureUri = DocumentUri.FromFileSystemPath("/workspace/Cukes.feature");
        var csPath = CsUri.GetFileSystemPath()!;
        var sut = CreateSut(
            CacheWith(DocumentUri.FromFileSystemPath(csPath), StepsClassSaying("from the open editor")),
            null, FileSystemWith(csPath, StepsClassSaying("from disk")));
        var binding = MakeBinding(ScenarioBlock.Given, "stale", sourceFileLine: 8, attributeSourceLine: 7, sourceFile: csPath);

        var resolution = await sut.ResolveAttributeLiteralAsync(featureUri, binding);

        resolution.Literal!.Token.ValueText.Should().Be("from the open editor");
    }

    [Fact]
    public async Task ResolveAttributeLiteralAsync_reads_the_bindings_source_file_for_a_request_uri_without_a_file_path()
    {
        var untitledUri = DocumentUri.Parse("untitled:");
        var csPath = CsUri.GetFileSystemPath()!;
        var sut = CreateSut(new CSharpFileTextCache(), null, FileSystemWith(csPath, StepsClassSaying("from disk")));
        var binding = MakeBinding(ScenarioBlock.Given, "stale", sourceFileLine: 8, attributeSourceLine: 7, sourceFile: csPath);

        var resolution = await sut.ResolveAttributeLiteralAsync(untitledUri, binding);

        resolution.Literal!.Token.ValueText.Should().Be("from disk");
    }
}
