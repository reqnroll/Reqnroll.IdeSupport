#nullable enable

using System.Text.RegularExpressions;
using Gherkin;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Core.Scaffolding;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Scaffolding;

public class StepSkeletonRendererTests
{
    // ── BuildDescriptor — expression building ─────────────────────────────────

    [Theory]
    [InlineData("I press add",  SnippetExpressionStyle.CucumberExpression, "I press add")]
    [InlineData("I press add",  SnippetExpressionStyle.RegularExpression,  "I press add")]
    public void Plain_step_text_with_no_literals_is_preserved(
        string text, SnippetExpressionStyle style, string expectedExpression)
    {
        var step       = MakeStep(text, ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, style);
        descriptor.ExpressionText.Should().Be(expectedExpression);
    }

    [Theory]
    [InlineData("the operand {int} has been entered", "the operand {int} has been entered", "int",    "p0")]
    [InlineData("the client added {int} pcs",         "the client added {int} pcs",          "int",    "p0")]
    [InlineData("{string} is entered",                "{string} is entered",                 "string", "p0")]
    public void Cucumber_explicit_placeholder_preserved_in_expression_and_typed_in_params(
        string text, string expectedExpression, string expectedType, string expectedName)
    {
        var step       = MakeStep(text, ScenarioBlock.Given);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);

        descriptor.ExpressionText.Should().Be(expectedExpression);
        descriptor.Parameters.Should().HaveCount(1);
        descriptor.Parameters[0].Type.Should().Be(expectedType);
        descriptor.Parameters[0].Name.Should().Be(expectedName);
    }

    // ── Parameter inference from step text literals ───────────────────────────

    [Theory]
    [InlineData("the result is 42",          "the result is {int}",   "int",    "p0")]
    [InlineData("I enter 3.14 in the field", "I enter {float} in the field", "float", "p0")]
    [InlineData("I search for 'hello world'","I search for {string}", "string", "p0")]
    [InlineData("I search for \"hello\"",    "I search for {string}", "string", "p0")]
    public void Cucumber_infers_single_parameter_from_literal_value(
        string text, string expectedExpression, string expectedType, string expectedName)
    {
        var step       = MakeStep(text, ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);

        descriptor.ExpressionText.Should().Be(expectedExpression);
        descriptor.Parameters.Should().HaveCount(1);
        descriptor.Parameters[0].Type.Should().Be(expectedType);
        descriptor.Parameters[0].Name.Should().Be(expectedName);
    }

    [Fact]
    public void Cucumber_infers_multiple_typed_parameters_from_literals()
    {
        var step       = MakeStep("the walrus said 'hello' and the result was 1100", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);

        descriptor.ExpressionText.Should().Be("the walrus said {string} and the result was {int}");
        descriptor.Parameters.Should().HaveCount(2);
        descriptor.Parameters[0].Should().Be(("string", "p0"));
        descriptor.Parameters[1].Should().Be(("int",    "p1"));
    }

    [Fact]
    public void Cucumber_float_takes_priority_over_int_when_decimal_present()
    {
        var step       = MakeStep("the ratio is 3.14 exactly", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);

        descriptor.ExpressionText.Should().Be("the ratio is {float} exactly");
        descriptor.Parameters.Should().HaveCount(1);
        descriptor.Parameters[0].Type.Should().Be("float");
    }

    [Fact]
    public void Cucumber_ordinal_like_1st_is_not_inferred_as_parameter()
    {
        var step       = MakeStep("the 1st result is shown", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);

        // "1" inside "1st" must not be extracted as a parameter
        descriptor.Parameters.Should().BeEmpty();
        descriptor.ExpressionText.Should().Be("the 1st result is shown");
    }

    // ── Method name generation ────────────────────────────────────────────────

    [Theory]
    [InlineData("I press add",                    ScenarioBlock.When,  false, "WhenIPressAdd")]
    [InlineData("the result is calculated",       ScenarioBlock.Then,  false, "ThenTheResultIsCalculated")]
    [InlineData("the operands have been entered", ScenarioBlock.Given, false, "GivenTheOperandsHaveBeenEntered")]
    [InlineData("I press add",                    ScenarioBlock.When,  true,  "WhenIPressAddAsync")]
    public void Method_name_is_PascalCase_of_keyword_plus_step_text(
        string text, ScenarioBlock block, bool isAsync, string expected)
    {
        var style = isAsync ? SnippetExpressionStyle.AsyncCucumberExpression
                            : SnippetExpressionStyle.CucumberExpression;
        var step       = MakeStep(text, block);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, style);
        descriptor.MethodName.Should().Be(expected);
    }

    [Fact]
    public void Explicit_placeholder_excluded_from_method_name()
    {
        var step       = MakeStep("the operand {int} has been entered", ScenarioBlock.Given);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        descriptor.MethodName.Should().Be("GivenTheOperandHasBeenEntered");
    }

    [Fact]
    public void Literal_values_excluded_from_method_name()
    {
        var step       = MakeStep("the walrus said 'hello' and the result was 1100", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        descriptor.MethodName.Should().Be("ThenTheWalrusSaidAndTheResultWas");
    }

    [Fact]
    public void Regex_parenthesised_group_excluded_from_method_name()
    {
        var step       = MakeStep("I use (paren) now", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        descriptor.MethodName.Should().Be("WhenIUseNow");
        descriptor.Parameters.Should().HaveCount(1);
    }

    // ── Escaping — CucumberExpression ─────────────────────────────────────────

    [Theory]
    [InlineData("I use (parenthesis)",          "I use \\(parenthesis\\)")]
    [InlineData("I use {curly braces}",         "I use \\{curly braces}")]
    [InlineData("I use \\ backslash",           "I use \\\\ backslash")]
    [InlineData("yes/no maybe",                 "yes\\/no maybe")]
    public void Cucumber_expression_escapes_special_chars(string text, string expected)
    {
        var result = StepSkeletonRenderer.EscapeForCucumber(text);
        result.Should().Be(expected);
    }

    // ── Escaping — Regex ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("I use (parenthesis)",      "I use \\(parenthesis\\)")]
    [InlineData("I use {curly braces}",     "I use \\{curly braces}")]
    [InlineData("I use \\ backslash",       "I use \\\\ backslash")]
    [InlineData("I use . period",           "I use \\. period")]
    [InlineData("Are you sure?",            "Are you sure\\?")]
    [InlineData("2 * 3 + 4",                "2 \\* 3 \\+ 4")]
    [InlineData("the range [0..9]",         "the range \\[0\\.\\.9]")]
    [InlineData("start ^ and $ end",        "start \\^ and \\$ end")]
    [InlineData("pipe | and # hash",        "pipe \\| and \\# hash")]
    public void Regex_expression_escapes_special_chars(string text, string expected)
    {
        var result = StepSkeletonRenderer.EscapeForRegex(text);
        result.Should().Be(expected);
    }

    // ── Round-trip — the escaped expression must match its own step text ──────

    [Theory]
    [InlineData("Are you sure?")]
    [InlineData("I have 2 * 3 apples")]
    [InlineData("a + b + c")]
    [InlineData("the range [0..9]")]
    [InlineData("start ^ and $ end")]
    [InlineData("dot.dot and (paren)")]
    [InlineData("pipe | char")]
    [InlineData("curly {brace}")]
    [InlineData("hash # tag")]
    [InlineData("back\\slash")]
    public void Regex_escaped_expression_matches_its_own_step_text(string stepText)
    {
        var escaped = StepSkeletonRenderer.EscapeForRegex(stepText);
        Regex.IsMatch(stepText, "^" + escaped + "$")
             .Should().BeTrue($"the escaped expression '{escaped}' must match its own step text");
    }

    // ── Regex mode — parameter group substitution ─────────────────────────────

    [Fact]
    public void Regex_parenthesised_step_text_is_substituted_before_escaping()
    {
        var step       = MakeStep("(foo)", ScenarioBlock.Given);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        descriptor.ExpressionText.Should().Be("(.*)");
        descriptor.Parameters.Should().HaveCount(1);
        descriptor.Parameters[0].Should().Be(("string", "p0"));
    }

    [Fact]
    public void Regex_parenthesised_step_text_produces_valid_matching_regex()
    {
        var step       = MakeStep("I use (parenthesis)", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        descriptor.ExpressionText.Should().Be("I use (.*)");
        descriptor.Parameters.Should().HaveCount(1);
        descriptor.Parameters[0].Should().Be(("string", "p0"));

        // The generated pattern must be a valid regex that matches its own step text.
        var regex = new Regex(descriptor.ExpressionText);
        regex.IsMatch(step.StepText).Should().BeTrue();
    }

    [Fact]
    public void Regex_multiple_parameter_groups_substituted_and_indexed()
    {
        var step       = MakeStep("(first) then (second)", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        descriptor.ExpressionText.Should().Be("(.*) then (.*)");
        descriptor.Parameters.Should().HaveCount(2);
        descriptor.Parameters[0].Should().Be(("string", "p0"));
        descriptor.Parameters[1].Should().Be(("string", "p1"));

        new Regex(descriptor.ExpressionText).IsMatch(step.StepText).Should().BeTrue();
    }

    [Fact]
    public void Regex_literal_segments_are_still_escaped_around_parameter_groups()
    {
        var step       = MakeStep("the value {a} (is) done.", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        descriptor.ExpressionText.Should().Be(@"the value \{a} (.*) done\.");
        descriptor.Parameters.Should().HaveCount(1);
        descriptor.Parameters[0].Should().Be(("string", "p0"));
    }

    [Theory]
    [InlineData("()",             "(.*)",            1)]
    [InlineData("(a)(b)",         "(.*)(.*)",        2)]
    [InlineData("(a) mid (b)",    "(.*) mid (.*)",   2)]
    [InlineData("a ( b",          @"a \( b",         0)]
    [InlineData("a ) b",          @"a \) b",         0)]
    [InlineData("f(a(b)c)",       @"f(.*)c\)",       1)] // group ends at the first ')': pinned, not endorsed
    public void Regex_parameter_group_edge_cases(string text, string expected, int parameterCount)
    {
        var step       = MakeStep(text, ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        descriptor.ExpressionText.Should().Be(expected);
        descriptor.Parameters.Should().HaveCount(parameterCount);
        new Regex(descriptor.ExpressionText).IsMatch(text).Should().BeTrue();
    }

    // Shared with the descriptor-level round-trip below: step texts mixing parameter
    // groups with every kind of character the escaper or the C# literal must handle.
    public static TheoryData<string> RegexRoundTripStepTexts => new()
    {
        "Are you sure?",
        "I have 2 * 3 apples",
        "the range [0..9]",
        "start ^ and $ end",
        "dot.dot and (paren)",
        "pipe | char",
        "curly {brace}",
        "hash # tag",
        "back\\slash",
        "I say \"hi\" (x) a.b\\c",
        "(first) then (second) and [third]",
        "price is $5.00 (usd)",
    };

    [Theory]
    [MemberData(nameof(RegexRoundTripStepTexts))]
    public void Regex_descriptor_compiles_matches_its_step_and_has_one_group_per_parameter(string stepText)
    {
        var step       = MakeStep(stepText, ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);

        var regex = new Regex("^" + descriptor.ExpressionText + "$");
        var match = regex.Match(stepText);

        match.Success.Should().BeTrue($"'{descriptor.ExpressionText}' must match its own step text");
        // Group 0 is the whole match; every remaining capture group is a method parameter.
        (match.Groups.Count - 1).Should().Be(descriptor.Parameters.Count);
    }

    [Theory]
    [MemberData(nameof(RegexRoundTripStepTexts))]
    public void Regex_rendered_attribute_literal_evaluates_back_to_the_expression(string stepText)
    {
        var step       = MakeStep(stepText, ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        // The C# compiler's own reading of the verbatim literal must equal the
        // expression the renderer meant to emit (C# literal escaping and regex
        // escaping composed).
        var tree    = CSharpSyntaxTree.ParseText("public class Snippet\n{\n" + snippet + "}\n");
        var literal = tree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeArgumentSyntax>()
            .Select(a => a.Expression)
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>()
            .Single();

        literal.Token.ValueText.Should().Be(descriptor.ExpressionText);
    }

    // ── Render — output format ────────────────────────────────────────────────

    [Fact]
    public void Renders_cucumber_sync_method()
    {
        var step       = MakeStep("I press add", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[When(\"I press add\")]");
        snippet.Should().Contain("public void WhenIPressAdd()");
        snippet.Should().Contain("throw new PendingStepException();");
    }

    [Fact]
    public void Renders_regex_sync_method()
    {
        var step       = MakeStep("I press add", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[When(@\"I press add\")]");
        snippet.Should().Contain("public void WhenIPressAdd()");
    }

    [Fact]
    public void Renders_async_method()
    {
        var step       = MakeStep("I press add", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.AsyncCucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("public async Task WhenIPressAddAsync()");
    }

    [Fact]
    public void Renders_inferred_int_parameter_in_method_signature()
    {
        var step       = MakeStep("the result is 42", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[Then(\"the result is {int}\")]");
        snippet.Should().Contain("public void ThenTheResultIs(int p0)");
    }

    [Fact]
    public void Renders_inferred_string_and_int_parameters_in_method_signature()
    {
        var step       = MakeStep("the walrus said 'hello' and the result was 1100", ScenarioBlock.Then);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[Then(\"the walrus said {string} and the result was {int}\")]");
        snippet.Should().Contain("public void ThenTheWalrusSaidAndTheResultWas(string p0, int p1)");
    }

    [Fact]
    public void Renders_explicit_placeholder_parameter_in_method_signature()
    {
        var step       = MakeStep("the operand {int} has been entered", ScenarioBlock.Given);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[Given(\"the operand {int} has been entered\")]");
        snippet.Should().Contain("public void GivenTheOperandHasBeenEntered(int p0)");
    }

    // ── Render — Gherkin step argument (data table / doc string) ──────────────

    [Theory]
    [InlineData(SnippetExpressionStyle.CucumberExpression, "[Given(\"the client added\")]")]
    [InlineData(SnippetExpressionStyle.RegularExpression,  "[Given(@\"the client added\")]")]
    public void Renders_a_data_table_parameter_for_a_step_with_only_a_table(
        SnippetExpressionStyle style, string expectedAttribute)
    {
        var step       = MakeStep("the client added", ScenarioBlock.Given, MakeDataTable());
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, style);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain(expectedAttribute);
        snippet.Should().Contain("public void GivenTheClientAdded(DataTable dataTable)");
    }

    [Fact]
    public void Renders_the_data_table_parameter_after_the_cucumber_placeholder_parameters()
    {
        var step       = MakeStep("the client added 2 'guitar' products", ScenarioBlock.Given, MakeDataTable());
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[Given(\"the client added {int} {string} products\")]");
        snippet.Should().Contain("public void GivenTheClientAddedProducts(int p0, string p1, DataTable dataTable)");
    }

    [Fact]
    public void Renders_the_data_table_parameter_after_the_regex_group_parameters()
    {
        var step       = MakeStep("the client added (two) products", ScenarioBlock.Given, MakeDataTable());
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[Given(@\"the client added (.*) products\")]");
        snippet.Should().Contain("public void GivenTheClientAddedProducts(string p0, DataTable dataTable)");
    }

    [Theory]
    [InlineData(SnippetExpressionStyle.CucumberExpression)]
    [InlineData(SnippetExpressionStyle.RegularExpression)]
    public void Renders_a_multiline_text_parameter_for_a_step_with_a_doc_string(SnippetExpressionStyle style)
    {
        var step       = MakeStep("the request body is", ScenarioBlock.When, MakeDocString());
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, style);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("public void WhenTheRequestBodyIs(string multilineText)");
    }

    [Fact]
    public void Renders_the_step_argument_parameter_on_an_async_method()
    {
        var step       = MakeStep("the client added", ScenarioBlock.Given, MakeDataTable());
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.AsyncCucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("public async Task GivenTheClientAddedAsync(DataTable dataTable)");
    }

    [Fact]
    public void Step_argument_does_not_change_the_expression_or_method_name()
    {
        var plain     = StepSkeletonRenderer.BuildDescriptor(
            MakeStep("the client added", ScenarioBlock.Given), SnippetExpressionStyle.CucumberExpression);
        var withTable = StepSkeletonRenderer.BuildDescriptor(
            MakeStep("the client added", ScenarioBlock.Given, MakeDataTable()), SnippetExpressionStyle.CucumberExpression);

        withTable.ExpressionText.Should().Be(plain.ExpressionText);
        withTable.MethodName.Should().Be(plain.MethodName);
        plain.Parameters.Should().BeEmpty();
    }

    [Fact]
    public void Same_step_text_with_and_without_a_table_has_distinct_deduplication_keys()
    {
        // One binding cannot serve both parameter counts, so both skeletons must be generated.
        var plain     = StepSkeletonRenderer.BuildDescriptor(
            MakeStep("the client added", ScenarioBlock.Given), SnippetExpressionStyle.CucumberExpression);
        var withTable = StepSkeletonRenderer.BuildDescriptor(
            MakeStep("the client added", ScenarioBlock.Given, MakeDataTable()), SnippetExpressionStyle.CucumberExpression);
        var withTableAgain = StepSkeletonRenderer.BuildDescriptor(
            MakeStep("the client added", ScenarioBlock.Given, MakeDataTable()), SnippetExpressionStyle.CucumberExpression);

        withTable.DeduplicationKey.Should().NotBe(plain.DeduplicationKey);
        withTableAgain.DeduplicationKey.Should().Be(withTable.DeduplicationKey);
    }

    // ── Render — C# literal escaping of the expression text ─────────────

    [Theory]
    [InlineData("a cart (empty)",        SnippetExpressionStyle.CucumberExpression)]
    [InlineData("I use {unmatched",      SnippetExpressionStyle.CucumberExpression)]
    [InlineData("I say \"hi",            SnippetExpressionStyle.CucumberExpression)]
    [InlineData("a \\ b",                SnippetExpressionStyle.CucumberExpression)]
    [InlineData("I say \"hello\"",       SnippetExpressionStyle.RegularExpression)]
    [InlineData("I use (paren)",         SnippetExpressionStyle.RegularExpression)]
    [InlineData("I say \"hi\" (x) a.b\\c", SnippetExpressionStyle.RegularExpression)]
    public void Rendered_snippet_has_no_csharp_syntax_errors(
        string text, SnippetExpressionStyle style)
    {
        var step       = MakeStep(text, ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, style);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        // Wrap the generated method body in a class and parse it. The escaping
        // defect surfaces here as a lexer/parser error (CS1009 unrecognized
        // escape sequence / CS1010 newline in constant / CS1039 unterminated
        // literal) without needing a full semantic compilation.
        var source = "public class Snippet\n{\n" + snippet + "}\n";
        var errors = CSharpSyntaxTree.ParseText(source)
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        errors.Should().BeEmpty();
    }

    [Fact]
    public void Render_cucumber_escapes_parenthesis_for_the_csharp_literal()
    {
        var step       = MakeStep("a cart (empty)", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        // Cucumber escaping turns '(' and ')' into '\(' and '\)'; the C# literal must
        // then escape each backslash again -> "a cart \\(empty\\)" in the emitted source.
        snippet.Should().Contain("[When(\"a cart \\\\(empty\\\\)\")]");
    }

    [Fact]
    public void Render_cucumber_escapes_unmatched_brace_for_the_csharp_literal()
    {
        var step       = MakeStep("I use {unmatched", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[When(\"I use \\\\{unmatched\")]");
    }

    [Fact]
    public void Render_cucumber_escapes_embedded_quote_for_the_csharp_literal()
    {
        var step       = MakeStep("I say \"hi", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[When(\"I say \\\"hi\")]");
    }

    [Fact]
    public void Render_cucumber_escapes_backslash_for_the_csharp_literal()
    {
        var step       = MakeStep("a \\ b", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.CucumberExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        // EscapeForCucumber doubles the backslash -> "a \\ b"; the C# literal then
        // doubles each of those again -> "a \\\\ b" in the emitted source.
        snippet.Should().Contain("[When(\"a \\\\\\\\ b\")]");
    }

    [Fact]
    public void Render_regex_doubles_embedded_quotes_for_the_verbatim_literal()
    {
        var step       = MakeStep("I say \"hello\"", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        snippet.Should().Contain("[When(@\"I say \"\"hello\"\"\")]");
    }

    [Fact]
    public void Render_regex_does_not_re_escape_backslashes_in_the_verbatim_literal()
    {
        var step       = MakeStep("I use a.b", ScenarioBlock.When);
        var descriptor = StepSkeletonRenderer.BuildDescriptor(step, SnippetExpressionStyle.RegularExpression);
        var snippet    = StepSkeletonRenderer.Render(descriptor, "    ", "\n");

        // EscapeForRegex produces "a\.b"; a verbatim literal keeps the backslash
        // as-is (NOT doubled).
        snippet.Should().Contain("[When(@\"I use a\\.b\")]");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static global::Gherkin.Ast.DataTable MakeDataTable() =>
        new(new List<global::Gherkin.Ast.TableRow>
        {
            new global::Gherkin.Ast.TableRow(new global::Gherkin.Ast.Location(1, 1),
                new[] { new global::Gherkin.Ast.TableCell(new global::Gherkin.Ast.Location(1, 3), "product") }),
            new global::Gherkin.Ast.TableRow(new global::Gherkin.Ast.Location(2, 1),
                new[] { new global::Gherkin.Ast.TableCell(new global::Gherkin.Ast.Location(2, 3), "Guitar pick") }),
        });

    private static global::Gherkin.Ast.DocString MakeDocString() =>
        new(new global::Gherkin.Ast.Location(1, 1), "\"\"\"", "some text");

    private static UndefinedStepDescriptor MakeStep(
        string text, ScenarioBlock block, global::Gherkin.Ast.StepArgument? argument = null)
    {
        var keyword = block switch
        {
            ScenarioBlock.Given => "Given ",
            ScenarioBlock.When  => "When ",
            ScenarioBlock.Then  => "Then ",
            _                   => "Given "
        };
        var gherkinStep = new IdeSupportGherkinStep(
            new global::Gherkin.Ast.Location(0, 0), keyword, StepKeywordType.Context,
            text, argument: argument!, StepKeyword.Given, block);
        return new UndefinedStepDescriptor(gherkinStep, text);
    }
}
