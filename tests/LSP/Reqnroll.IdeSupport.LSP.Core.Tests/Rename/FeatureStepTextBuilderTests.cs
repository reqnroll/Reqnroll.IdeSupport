#nullable enable

using System.Text.RegularExpressions;
using Reqnroll.IdeSupport.LSP.Core.Rename;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Rename;

public class FeatureStepTextBuilderTests
{
    [Fact]
    public void Build_single_param_replaces_value_preserving_concrete_value()
    {
        var result = FeatureStepTextBuilder.Build(
            "the first no is (.*)", "the first number is (.*)",
            new Regex("^the first number is (.*)$"),
            "the first number is 50");

        result.Should().Be("the first no is 50");
    }

    [Fact]
    public void Build_multiple_params_preserve_values_in_order()
    {
        var result = FeatureStepTextBuilder.Build(
            "the (.*) was (\\d+)", "the (.*) is (\\d+)",
            new Regex("^the (.*) is (\\d+)$"),
            "the foo is 42");

        result.Should().Be("the foo was 42");
    }

    [Fact]
    public void Build_cucumber_expression_param_preserves_value()
    {
        var result = FeatureStepTextBuilder.Build(
            "I ate {int} cukes", "I have {int} cukes",
            new Regex("^I have (\\d+) cukes$"),
            "I have 42 cukes");

        result.Should().Be("I ate 42 cukes");
    }

    [Fact]
    public void Build_no_parameters_returns_new_expression()
    {
        var result = FeatureStepTextBuilder.Build(
            "hello there", "hello world",
            new Regex("^hello world$"),
            "hello world");

        result.Should().Be("hello there");
    }

    [Fact]
    public void Build_static_text_does_not_align_returns_null_for_a_regex()
    {
        // No strategy applies, and the regex source "new (.*)" is not step text.
        var result = FeatureStepTextBuilder.Build(
            "new (.*)", "first (.*)",
            new Regex("^first (.*)$"),
            "does not match");

        result.Should().BeNull();
    }

    [Fact]
    public void Build_null_stepText_returns_null_for_a_regex()
    {
        var result = FeatureStepTextBuilder.Build(
            "hi (.*)", "hello (.*)",
            new Regex("^hello (.*)$"), null);

        result.Should().BeNull();
    }

    [Fact]
    public void Build_empty_stepText_returns_null_for_a_regex()
    {
        var result = FeatureStepTextBuilder.Build(
            "hi (.*)", "hello (.*)",
            new Regex("^hello (.*)$"), "");

        result.Should().BeNull();
    }

    [Fact]
    public void Build_null_stepText_returns_new_expression_for_a_cucumber_expression()
    {
        var result = FeatureStepTextBuilder.Build(
            "hi {word}", "hello {word}",
            new Regex(@"^hello ([^\s]+)$"), null);

        result.Should().Be("hi {word}");
    }

    // ── Scenario Outline placeholder: the parameter value is "<secondNumber>", which does not
    //    match the binding's numeric regex. It must be preserved, not replaced by "{int}". ─────

    [Fact]
    public void Build_preserves_scenario_outline_placeholder()
    {
        var result = FeatureStepTextBuilder.Build(
            "the second no is {int}", "the second number is {int}",
            new Regex("^the second number is (-?\\d+)$"),
            "the second number is <secondNumber>");

        result.Should().Be("the second no is <secondNumber>");
    }

    [Fact]
    public void Build_preserves_quoted_string_argument_including_quotes()
    {
        // The {string} regex captures the inner text without quotes; static-segment substitution
        // keeps the quoted value verbatim.
        var result = FeatureStepTextBuilder.Build(
            "the two numbers {string} summed", "the two numbers {string} added",
            new Regex("^the two numbers (?:\"([^\"]*)\"|'([^']*)') added$"),
            "the two numbers 'are' added");

        result.Should().Be("the two numbers 'are' summed");
    }

    // ── Regex fallback: static text contains regex syntax (a non-capturing group) that does not
    //    appear verbatim in the step, so static-segment alignment fails and the regex path runs. ─

    [Fact]
    public void Build_falls_back_to_regex_when_static_text_is_regex_syntax()
    {
        // " (?:green )?bananas" has no single literal form, but the rename left it as it was, so
        // the step keeps its own text for it.
        var result = FeatureStepTextBuilder.Build(
            "I consumed (\\d+) (?:green )?bananas", "I ate (\\d+) (?:green )?bananas",
            new Regex("^I ate (\\d+) (?:green )?bananas$"),
            "I ate 5 green bananas");

        result.Should().Be("I consumed 5 green bananas");
    }

    [Fact]
    public void Build_regex_fallback_ignores_nested_capture_groups()
    {
        var result = FeatureStepTextBuilder.Build(
            @"I consumed ((\d+) green) (\w+) (?:ripe )?bananas", @"I ate ((\d+) green) (\w+) (?:ripe )?bananas",
            new Regex(@"^I ate ((\d+) green) (\w+) (?:ripe )?bananas$"),
            "I ate 5 green fast ripe bananas");

        result.Should().Be("I consumed 5 green fast ripe bananas");
    }

    // ── Regex fallback: an optional group that does not take part in the match still owns its
    //    parameter slot, so the values after it stay in their own slots. The new expressions
    //    below carry no quantifier, so only the slot alignment is under test. ─────────────────

    [Fact]
    public void Build_regex_fallback_keeps_later_value_in_its_slot_when_leading_optional_group_did_not_match()
    {
        var result = FeatureStepTextBuilder.Build(
            @"I ate (\d+ )big (\w+) cukes", oldExpression: null,
            new Regex(@"^I have (\d+ )?big (\w+) cukes$"),
            "I have big green cukes");

        result.Should().Be("I ate big green cukes");
    }

    [Fact]
    public void Build_regex_fallback_keeps_values_in_their_slots_when_middle_optional_group_did_not_match()
    {
        var result = FeatureStepTextBuilder.Build(
            @"I ate (\d+) (\w+ )and (\w+)", oldExpression: null,
            new Regex(@"^I have (\d+) (\w+ )?and (\w+)$"),
            "I have 3 and pickles");

        result.Should().Be("I ate 3 and pickles");
    }

    [Fact]
    public void Build_regex_fallback_leaves_trailing_slot_empty_when_trailing_optional_group_did_not_match()
    {
        var result = FeatureStepTextBuilder.Build(
            @"I ate (\d+) cukes( today)", oldExpression: null,
            new Regex(@"^I have (\d+) cukes( today)?$"),
            "I have 3 cukes");

        result.Should().Be("I ate 3 cukes");
    }

    [Fact]
    public void Build_regex_fallback_skips_groups_nested_in_an_optional_group_that_did_not_match()
    {
        // The outer optional group owns one slot; "(\d+)" and "( big)?" inside it are not slots of
        // their own, whether or not they take part in the match.
        var result = FeatureStepTextBuilder.Build(
            @"I ate ((\d+)( big)? )lots of (\w+)", oldExpression: null,
            new Regex(@"^I have ((\d+)( big)? )?lots of (\w+)$"),
            "I have lots of cukes");

        result.Should().Be("I ate lots of cukes");
    }

    [Fact]
    public void Build_regex_fallback_skips_nested_groups_of_an_optional_group_that_matched()
    {
        var result = FeatureStepTextBuilder.Build(
            @"I ate ((\d+)( big)? )lots of (\w+)", oldExpression: null,
            new Regex(@"^I have ((\d+)( big)? )?lots of (\w+)$"),
            "I have 3 lots of cukes");

        result.Should().Be("I ate 3 lots of cukes");
    }

    [Fact]
    public void Build_cucumber_multi_param_preserves_values()
    {
        var result = FeatureStepTextBuilder.Build(
            "I ate {int} {string}", "I have {int} {string}",
            new Regex("^I have (\\d+) (\\w+)$"),
            "I have 42 apples");

        result.Should().Be("I ate 42 apples");
    }

    [Fact]
    public void Build_no_oldExpression_falls_back_to_regex()
    {
        var result = FeatureStepTextBuilder.Build(
            "hi (.*)", oldExpression: null,
            new Regex("^hello (.*)$"),
            "hello world");

        result.Should().Be("hi world");
    }

    [Fact]
    public void Build_recognizes_unescaped_capturing_group_after_an_escaped_backslash()
    {
        // Two literal backslashes before '(' is an *escaped backslash* followed by a genuine,
        // unescaped capturing group -- not an escaped '(' (which would be a single backslash).
        // A naive one-character-lookback escape check misclassifies this as escaped and skips
        // the group entirely, silently leaving the captured value un-injected. The anchors mark the
        // expression as a regex; unanchored, "(is captured)" would be Cucumber optional text. The
        // step text carries neither the anchors nor the escaping backslash.
        var result = FeatureStepTextBuilder.Build(
            @"^value \\(is captured)$", oldExpression: null,
            new Regex(@"^value (\d+)$"),
            "value 42");

        result.Should().Be(@"value \42");
    }

    // ── Anchored regex bindings: "^" and "$" are not part of the step, and the static text is
    //    regex source that has to be turned back into the literal text the step carries. ──────

    [Fact]
    public void Build_anchored_regex_renames_via_static_segments()
    {
        // "<count>" does not match (\d+), so only static-segment substitution can keep it.
        var result = FeatureStepTextBuilder.Build(
            @"^I ate (\d+) cukes$", @"^I have (\d+) cukes$",
            new Regex(@"^I have (\d+) cukes$"),
            "I have <count> cukes");

        result.Should().Be("I ate <count> cukes");
    }

    [Fact]
    public void Build_anchored_regex_preserves_concrete_value()
    {
        var result = FeatureStepTextBuilder.Build(
            @"^I ate (\d+) cukes$", @"^I have (\d+) cukes$",
            new Regex(@"^I have (\d+) cukes$"),
            "I have 3 cukes");

        result.Should().Be("I ate 3 cukes");
    }

    [Fact]
    public void Build_anchored_regex_with_escaped_character_renames_via_static_segments()
    {
        var result = FeatureStepTextBuilder.Build(
            @"^the sum is (.*)\.$", @"^the total is (.*)\.$",
            new Regex(@"^the total is (\d+)\.$"),
            "the total is <amount>.");

        result.Should().Be("the sum is <amount>.");
    }

    [Fact]
    public void Build_anchored_regex_without_parameters_returns_the_step_text_without_anchors()
    {
        var result = FeatureStepTextBuilder.Build(
            "^hello there$", "^hello world$",
            new Regex("^hello world$"),
            "hello world");

        result.Should().Be("hello there");
    }

    [Fact]
    public void Build_regex_fallback_unescapes_the_new_static_text()
    {
        var result = FeatureStepTextBuilder.Build(
            @"^I paid \(about\) (\d+) \$\.$", oldExpression: null,
            new Regex(@"^I spent \(about\) (\d+) \$\.$"),
            "I spent (about) 5 $.");

        result.Should().Be("I paid (about) 5 $.");
    }

    [Fact]
    public void Build_regex_fallback_keeps_the_step_text_of_an_unchanged_optional_suffix()
    {
        var result = FeatureStepTextBuilder.Build(
            @"^I ate (\d+) cukes?$", @"^I have (\d+) cukes?$",
            new Regex(@"^I have (\d+) cukes?$"),
            "I have 1 cuke");

        result.Should().Be("I ate 1 cuke");
    }

    [Fact]
    public void Build_regex_fallback_keeps_slots_aligned_and_unchanged_suffix_when_optional_group_did_not_match()
    {
        // The leading optional group owns its slot with an empty value, and the unchanged
        // " cukes?" suffix, which has no literal form, is measured from the group that matched.
        var result = FeatureStepTextBuilder.Build(
            @"^I ate (\d+ )?(\w+) cukes?$", @"^I have (\d+ )?(\w+) cukes?$",
            new Regex(@"^I have (\d+ )?(\w+) cukes?$"),
            "I have green cuke");

        result.Should().Be("I ate green cuke");
    }

    [Fact]
    public void Build_regex_fallback_drops_the_optional_marker_of_a_parameter()
    {
        var result = FeatureStepTextBuilder.Build(
            @"^I ate (\d+ )?big (\w+)$", oldExpression: null,
            new Regex(@"^I have (\d+ )?big (\w+)$"),
            "I have 3 big cukes");

        result.Should().Be("I ate 3 big cukes");
    }

    [Theory]
    [InlineData(@"^I ate (\d+) (?:green )?apples$")]
    [InlineData(@"^I ate (\d+) green|red apples$")]
    [InlineData(@"^I ate (\d+) [gG]reen apples$")]
    [InlineData(@"^I ate (\d+) greens? apples$")]
    [InlineData(@"^I ate (\d+) \w+ apples$")]
    public void Build_returns_null_rather_than_regex_source_when_the_new_static_text_has_no_literal_form(string newExpression)
    {
        // The new static text was changed and holds regex syntax with no single literal form, so
        // there is no step text to write.
        var result = FeatureStepTextBuilder.Build(
            newExpression, @"^I ate (\d+) (?:green )?bananas$",
            new Regex(@"^I ate (\d+) (?:green )?bananas$"),
            "I ate 5 green bananas");

        result.Should().BeNull();
    }

    [Fact]
    public void Build_cucumber_expression_keeps_dollar_and_backslash_free_text_as_written()
    {
        // In a Cucumber expression "$" is plain text, not an anchor.
        var result = FeatureStepTextBuilder.Build(
            "the cost is ${float}", "the price is ${float}",
            new Regex(@"^the price is \$(\d+\.\d+)$"),
            "the price is $5.50");

        result.Should().Be("the cost is $5.50");
    }

    // ── Scenario Outline with divergent step text ──────────────────────────────
    //    When the step text has been edited independently (e.g. user typed changes in
    //    the feature file), both static-segment alignment and regex may fail because
    //    the old expression text no longer appears in the step.  The outline-placeholder
    //    strategy must detect <...> tokens and map them to the new expression's slots. ──

    [Fact]
    public void Build_preserves_outline_placeholder_when_step_text_diverged()
    {
        // step text has "might be <result>" but old expression says "shouild be {int}"
        // Regex '^the result shouild be (\d+)$' doesn't match "might be <result>"
        // Static segments fail: "the result shouild be " not found in "the result might be <result>"
        // Outline-placeholder detects <result> and maps to {int} slot
        var result = FeatureStepTextBuilder.Build(
            "the result should be {int}", "the result shouild be {int}",
            new Regex("^the result shouild be (-?\\d+)$"),
            "the result might be <result>");

        result.Should().Be("the result should be <result>");
    }

    [Fact]
    public void Build_outline_placeholder_multi_param_preserved_when_diverged()
    {
        var result = FeatureStepTextBuilder.Build(
            "I ate {int} {string}", "I have {int} {string}",
            new Regex("^I have (\\d+) (\\w+)$"),
            "I consumed <count> <item>");

        result.Should().Be("I ate <count> <item>");
    }

    [Fact]
    public void Build_no_outline_placeholders_falls_through_to_newExpression()
    {
        // Both static and regex fail, but step has no <...> placeholders.
        var result = FeatureStepTextBuilder.Build(
            "the result is {int}", "the result shouild be {int}",
            new Regex("^the result shouild be (-?\\d+)$"),
            "the result should be awesome");

        result.Should().Be("the result is {int}");
    }

    [Fact]
    public void Build_outline_placeholder_count_mismatch_falls_through()
    {
        // 2 placeholders in step but only 1 slot in expression.
        var result = FeatureStepTextBuilder.Build(
            "the result is {int}", "the result is {int} {int}",
            new Regex("^the result is (\\d+) (\\w+)$"),
            "the result is <count> <item>");

        result.Should().Be("the result is {int}");
    }

    // ── DeriveExpressionFromEditedText: the inverse operation, used when a .feature-triggered
    //    rename hands back the edited concrete step text (real parameter values) instead of an
    //    abstract expression, so the rest of the rename pipeline can keep working with the
    //    abstract form. ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void DeriveExpressionFromEditedText_single_param_preserves_slot_and_wording_edit()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "I have {int} cukes", "I have 5 cukes", "I have 5 pickles");

        result.Should().Be("I have {int} pickles");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_multiple_params_preserve_slots_in_order()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "the {int} was {string}", "the 3 was \"ok\"", "the 3 became \"ok\"");

        result.Should().Be("the {int} became {string}");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_no_parameters_returns_edited_text_verbatim()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "to be or not to be", "to be or not to be", "to be and not to be");

        result.Should().Be("to be and not to be");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_anchored_regex_keeps_its_anchors()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"^I have (\d+) cukes$", "I have 5 cukes", "I have 5 pickles");

        result.Should().Be(@"^I have (\d+) pickles$");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_anchored_regex_keeps_unchanged_regex_text_and_escapes_new_text()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"^the total is (\d+)\.$", "the total is 5.", "the sum (net) is 5 today.");

        result.Should().Be(@"^the sum \(net\) is (\d+) today\.$");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_anchored_regex_keeps_an_unchanged_escaped_segment_as_written()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"^the total is (\d+)\.$", "the total is 5.", "the sum is 5.");

        result.Should().Be(@"^the sum is (\d+)\.$");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_keeps_the_optional_marker_of_a_parameter()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"^I have (\d+ )?big (\w+)$", "I have 3 big cukes", "I have 3 large cukes");

        result.Should().Be(@"^I have (\d+ )?large (\w+)$");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_anchored_regex_without_parameters_keeps_its_anchors()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "^hello world$", "hello world", "hello there.");

        result.Should().Be(@"^hello there\.$");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_regex_with_no_literal_form_returns_null()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"^I have (\d+) cukes?$", "I have 5 cukes", "I ate 5 cukes");

        result.Should().BeNull();
    }

    [Fact]
    public void DeriveExpressionFromEditedText_cucumber_expression_keeps_edited_text_as_written()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "the price is ${float}", "the price is $5.50", "the cost is $5.50.");

        result.Should().Be("the cost is ${float}.");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_parameter_value_changed_returns_null()
    {
        // The user changed the value (5 → 6), not just the wording — this rename flow only
        // supports renaming the step's wording, so it should be rejected rather than silently
        // renaming the binding to accept a different concrete value.
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "I have {int} cukes", "I have 5 cukes", "I have 6 cukes");

        result.Should().BeNull();
    }

    // ── Several parameters on the static-segment path: placeholders and concrete values mixed,
    //    so neither the regex (it cannot match "<count>") nor the outline-placeholder strategy
    //    (one placeholder, three slots) can stand in for a wrong static-segment result. ────────

    private const string ThreeParamOldExpression = "the {int} of {string} weigh {word}";
    private const string ThreeParamNewExpression = "the {int} of {string} now weigh {word}";
    private static readonly Regex ThreeParamRegex = new("^the (-?\\d+) of (?:\"([^\"]*)\"|'([^']*)') weigh ([^\\s]+)$");

    [Fact]
    public void Build_three_params_preserve_placeholder_and_values_in_order()
    {
        var result = FeatureStepTextBuilder.Build(
            ThreeParamNewExpression, ThreeParamOldExpression, ThreeParamRegex,
            "the <count> of \"apples\" weigh <weight>");

        result.Should().Be("the <count> of \"apples\" now weigh <weight>");
    }

    [Fact]
    public void Build_three_params_interior_static_text_no_longer_matching_falls_through_to_new_expression()
    {
        // Prefix and suffix still match, but the interior " of " is gone, so the parameter values
        // cannot be located and static-segment substitution must give up rather than guess.
        var result = FeatureStepTextBuilder.Build(
            ThreeParamNewExpression, ThreeParamOldExpression, ThreeParamRegex,
            "the <count> from \"apples\" weigh <weight>");

        result.Should().Be(ThreeParamNewExpression);
    }

    [Fact]
    public void Build_adjacent_params_at_start_of_step_keep_the_parameter_region()
    {
        // No prefix and an empty interior segment between the first two parameters: the first
        // value starts at the very beginning of the step and runs up to the second.
        var result = FeatureStepTextBuilder.Build(
            "{int}{word} and {word} were eaten", "{int}{word} and {word} were left",
            regex: null,
            "<count>kg and <more> were left");

        result.Should().Be("<count>kg and <more> were eaten");
    }

    // ── Empty parameter values ──────────────────────────────────────────────────────────────

    [Fact]
    public void Build_empty_quoted_string_value_keeps_its_quotes()
    {
        // The regex captures only the (empty) inner text, so the regex strategy would drop the
        // quotes; static-segment substitution keeps the parameter region verbatim.
        var result = FeatureStepTextBuilder.Build(
            "I ate {string} cukes", "I have {string} cukes",
            new Regex("^I have (?:\"([^\"]*)\"|'([^']*)') cukes$"),
            "I have \"\" cukes");

        result.Should().Be("I ate \"\" cukes");
    }

    [Fact]
    public void Build_empty_parameter_region_is_preserved()
    {
        // The parameter region between "the name is \"" and "\"" is empty. No regex is available
        // to fall back on, so only static-segment substitution can produce the renamed text.
        var result = FeatureStepTextBuilder.Build(
            "the user name is \"(.*)\"", "the name is \"(.*)\"",
            regex: null,
            "the name is \"\"");

        result.Should().Be("the user name is \"\"");
    }

    // ── Regex fallback: group bookkeeping ───────────────────────────────────────────────────

    [Fact]
    public void Build_regex_fallback_skips_nested_optional_group_that_did_not_participate()
    {
        // "( big)?" sits inside the first parameter and does not take part in the match. It must
        // not take a value of its own, or "cukes" would shift out of the second slot.
        var result = FeatureStepTextBuilder.Build(
            @"I ate ((\d+)( big)?) (\w+)", oldExpression: null,
            new Regex(@"^I have ((\d+)( big)?) (\w+)$"),
            "I have 3 cukes");

        result.Should().Be("I ate 3 cukes");
    }

    [Fact]
    public void Build_regex_fallback_ignores_nested_group_ending_where_outer_group_ends()
    {
        // "(b)" ends exactly where "(a(b))" ends; it is still nested and must not shift "c"
        // out of the second slot.
        var result = FeatureStepTextBuilder.Build(
            @"x(a(b)) (\w+)", oldExpression: null,
            new Regex(@"^(a(b)) (\w+)$"),
            "ab c");

        result.Should().Be("xab c");
    }

    // ── DeriveExpressionFromEditedText with several parameters ──────────────────────────────

    [Fact]
    public void DeriveExpressionFromEditedText_three_params_preserve_slots_in_order()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            ThreeParamOldExpression, "the 3 of \"apples\" weigh 2kg", "the 3 of \"apples\" now weigh 2kg");

        result.Should().Be(ThreeParamNewExpression);
    }

    [Fact]
    public void DeriveExpressionFromEditedText_interior_static_text_mismatch_returns_null()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            ThreeParamOldExpression, "the 3 from \"apples\" weigh 2kg", "the 3 from \"apples\" now weigh 2kg");

        result.Should().BeNull();
    }

    [Fact]
    public void DeriveExpressionFromEditedText_parameter_at_start_of_step_preserves_slot()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "{int} cukes are in {string}", "5 cukes are in \"the bowl\"", "5 pickles are in \"the bowl\"");

        result.Should().Be("{int} pickles are in {string}");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_prefix_no_longer_matching_returns_null()
    {
        // The suffix " cukes" still matches but the prefix "I have " does not.
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "I have {int} cukes", "We have 5 cukes", "We have 5 pickles");

        result.Should().BeNull();
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_quoted_string_value_preserves_slot()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "I have {string} cukes", "I have \"\" cukes", "I ate \"\" cukes");

        result.Should().Be("I ate {string} cukes");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_parameter_value_keeps_slot_in_place()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "the name is \"(.*)\"", "the name is \"\"", "the user name is \"\"");

        result.Should().Be("the user name is \"(.*)\"");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_before_the_edited_wording_keeps_slot_in_place()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "\"(.*)\" is the name", "\"\" is the name", "\"\" is the user name");

        result.Should().Be("\"(.*)\" is the user name");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_after_another_value_keeps_slot_in_place()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "the (\\d+) named \"(.*)\"", "the 3 named \"\"", "the 3 items named \"\"");

        result.Should().Be("the (\\d+) items named \"(.*)\"");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_with_edits_on_both_sides_returns_null()
    {
        // The wording changed both before and after the empty value, so there is no unedited
        // text left to place its slot by.
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "say \"(.*)\" now", "say \"\" now", "shout \"\" later");

        result.Should().BeNull();
    }

    [Fact]
    public void DeriveExpressionFromEditedText_adjacent_params_at_start_of_step_preserve_slots()
    {
        // No prefix and an empty interior segment: the first value starts at the very beginning
        // of the step.
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "{int}{word} and {word} were left", "5kg and more were left", "5kg and more were eaten");

        result.Should().Be("{int}{word} and {word} were eaten");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_when_wording_is_appended()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "the name is \"(.*)\"", "the name is \"\"", "the name is \"\" again");

        result.Should().Be("the name is \"(.*)\" again");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_when_wording_is_prepended()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            "the name is \"(.*)\"", "the name is \"\"", "now the name is \"\"");

        result.Should().Be("now the name is \"(.*)\"");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_directly_after_another_value_keeps_slot_in_place()
    {
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"the (\d+)(\w*) items", "the 3 items", "the 3 big items");

        result.Should().Be(@"the (\d+)(\w*) big items");
    }

    [Fact]
    public void DeriveExpressionFromEditedText_empty_value_placed_before_the_previous_value_returns_null()
    {
        // The first value changed from "bob" to "alice"; "bob" is then only found at the end of
        // the step, after where the empty value belongs, so the values are out of order.
        var result = FeatureStepTextBuilder.DeriveExpressionFromEditedText(
            @"(\w+) said ""(.*)"" to bob", "bob said \"\" to bob", "alice said \"\" to bob");

        result.Should().BeNull();
    }
}
