namespace Reqnroll.IdeSupport.LSP.Core.Tests.Bindings;

/// <summary>
/// Source-level discovery tells an argument that was not given apart from one it cannot evaluate
/// (a constant, <c>nameof</c>, a concatenation, an interpolated string), for every attribute
/// argument that decides what a binding matches or when a hook runs.
/// </summary>
public class StepDefinitionFileParserUnresolvedArgumentTests
{
    private const string FilePath = @"C:\Project\Steps.cs";

    public static TheoryData<string> NonLiteralStrings => new()
    {
        "Texts.Login",
        "nameof(Method)",
        @"""I log "" + ""in""",
        @"$""I log {Suffix}""",
        "Suffix"
    };

    private static Task<StepDefinitionFileBindings> ParseBindings(string body, string classAttributes = "")
    {
        var content = $@"
using Reqnroll;
namespace TestProject
{{
    public static class Texts {{ public const string Login = ""I log in""; }}

    [Binding]
    {classAttributes}
    public class Steps
    {{
        private const string Suffix = ""in"";
{body}
    }}
}}";
        var file = FileDetails.FromPath(FilePath).WithCSharpContent(content);
        return new StepDefinitionFileParser().ParseBindings(file);
    }

    // ── Step expression ─────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(NonLiteralStrings))]
    public async Task Non_literal_step_expression_is_unresolved_and_matches_nothing(string argument)
    {
        var bindings = await ParseBindings($@"[Given({argument})] public void I_log_in() {{ }}");

        var binding = bindings.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.Expression);
        binding.HasUnresolvedExpression.Should().BeTrue();
        binding.IsMethodNameStyle.Should().BeFalse("the expression was given, just not as a literal");
        binding.Regex.Should().BeNull("a regex derived from the method name would link steps the binding does not bind");
        binding.SpecifiedExpression.Should().BeNull();
        binding.IsValid.Should().BeFalse();
        binding.Error.Should().BeNull("an unresolved value is not a mistake in the user's code");
    }

    [Fact]
    public async Task Non_literal_named_expression_is_unresolved()
    {
        var bindings = await ParseBindings(@"[Given(Expression = Texts.Login)] public void I_log_in() { }");

        bindings.StepDefinitions.Should().ContainSingle()
            .Which.Unresolved.Should().Be(BindingArguments.Expression);
    }

    [Theory]
    [InlineData("[Given]")]
    [InlineData("[Given()]")]
    [InlineData("[Given(null)]")]
    public async Task Absent_step_expression_stays_a_method_name_binding(string attribute)
    {
        var bindings = await ParseBindings($@"{attribute} public void I_log_in() {{ }}");

        var binding = bindings.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.None);
        binding.IsMethodNameStyle.Should().BeTrue();
        binding.Regex!.IsMatch("I log in").Should().BeTrue();
    }

    [Theory]
    [InlineData(@"""I log in""")]
    [InlineData(@"@""I log in""")]
    [InlineData("\"\"\"I log in\"\"\"")]
    public async Task Literal_step_expression_is_resolved(string argument)
    {
        var bindings = await ParseBindings($@"[Given({argument})] public void Method() {{ }}");

        var binding = bindings.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.None);
        binding.Expression.Should().Be("I log in");
        binding.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Unresolved_expression_on_StepDefinition_attribute_marks_every_block()
    {
        var bindings = await ParseBindings(@"[StepDefinition(Texts.Login)] public void I_log_in() { }");

        bindings.StepDefinitions.Should().HaveCount(3)
            .And.OnlyContain(b => b.HasUnresolvedExpression && b.Regex == null);
    }

    // ── [Scope] ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Tag")]
    [InlineData("Feature")]
    [InlineData("Scenario")]
    public async Task Non_literal_method_scope_value_is_unresolved(string property)
    {
        var bindings = await ParseBindings(
            $@"[Given(""I log in"")] [Scope({property} = Texts.Login)] public void Method() {{ }}");

        var binding = bindings.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.Scope);
        binding.Expression.Should().Be("I log in");
        binding.IsValid.Should().BeFalse("matching with the value dropped would widen the scope");
        binding.Error.Should().BeNull();
    }

    [Fact]
    public async Task Non_literal_class_scope_value_marks_every_binding_of_the_class()
    {
        var bindings = await ParseBindings(
            @"[Given(""a"")] public void A() { }
              [BeforeScenario] public void Hook() { }",
            classAttributes: "[Scope(Tag = Texts.Login)]");

        bindings.StepDefinitions.Should().ContainSingle()
            .Which.Unresolved.Should().Be(BindingArguments.Scope);
        bindings.Hooks.Should().ContainSingle()
            .Which.Unresolved.Should().Be(BindingArguments.Scope);
    }

    [Fact]
    public async Task Literal_scope_values_are_resolved()
    {
        var bindings = await ParseBindings(
            @"[Given(""a"")] [Scope(Tag = ""t"", Feature = ""F"", Scenario = ""S"")] public void Method() { }");

        var binding = bindings.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.None);
        binding.Scope!.FeatureTitle.Should().Be("F");
        binding.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Scope_error_is_not_reported_while_a_scope_value_is_unresolved()
    {
        // The tag expression alone is invalid, but the real scope also has the unknown feature
        // value; reporting an error computed from part of the scope could be wrong.
        var bindings = await ParseBindings(
            @"[Given(""a"")] [Scope(Tag = ""@a and"", Feature = Texts.Login)] public void Method() { }");

        bindings.StepDefinitions.Should().ContainSingle().Which.Error.Should().BeNull();
    }

    // ── Hook tags ───────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(NonLiteralStrings))]
    public async Task Non_literal_hook_tag_is_unresolved(string argument)
    {
        var bindings = await ParseBindings($@"[BeforeScenario(""@known"", {argument})] public void Hook() {{ }}");

        var hook = bindings.Hooks.Should().ContainSingle().Subject;
        hook.Unresolved.Should().Be(BindingArguments.HookTags);
        hook.IsValid.Should().BeFalse("a tagged hook must not look untagged");
    }

    [Theory]
    [InlineData(@"new[] { ""@a"", ""@b"" }")]
    [InlineData(@"new string[] { ""@a"", ""@b"" }")]
    [InlineData(@"[""@a"", ""@b""]")]
    [InlineData(@"""@a"", ""@b""")]
    public async Task Literal_hook_tags_are_resolved_whether_or_not_written_as_an_array(string arguments)
    {
        var bindings = await ParseBindings($@"[BeforeScenario({arguments})] public void Hook() {{ }}");

        var hook = bindings.Hooks.Should().ContainSingle().Subject;
        hook.Unresolved.Should().Be(BindingArguments.None);
        hook.Scope!.ToString().Should().Contain("@a").And.Contain("@b");
    }

    [Theory]
    [InlineData(@"new[] { ""@a"", Texts.Login }")]
    [InlineData("SomeTags")]
    public async Task Array_with_a_non_literal_or_an_array_reference_is_unresolved(string arguments)
    {
        var bindings = await ParseBindings($@"[BeforeScenario({arguments})] public void Hook() {{ }}");

        bindings.Hooks.Should().ContainSingle().Which.Unresolved.Should().Be(BindingArguments.HookTags);
    }

    [Fact]
    public async Task Hook_without_tags_is_resolved_and_unscoped()
    {
        var bindings = await ParseBindings(@"[BeforeScenario] public void Hook() { }");

        var hook = bindings.Hooks.Should().ContainSingle().Subject;
        hook.Unresolved.Should().Be(BindingArguments.None);
        hook.Scope.Should().BeNull();
        hook.IsValid.Should().BeTrue();
    }

    // ── Hook Order ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("5", 5)]
    [InlineData("-5", -5)]
    [InlineData("+5", 5)]
    public async Task Literal_hook_order_is_resolved(string argument, int expected)
    {
        var bindings = await ParseBindings($@"[BeforeScenario(Order = {argument})] public void Hook() {{ }}");

        var hook = bindings.Hooks.Should().ContainSingle().Subject;
        hook.HookOrder.Should().Be(expected);
        hook.HasUnresolvedOrder.Should().BeFalse();
    }

    [Theory]
    [InlineData("HookOrders.First")]
    [InlineData("int.MaxValue")]
    [InlineData("1 + 1")]
    public async Task Non_literal_hook_order_is_unresolved_but_the_hook_still_applies(string argument)
    {
        var bindings = await ParseBindings($@"[BeforeScenario(Order = {argument})] public void Hook() {{ }}");

        var hook = bindings.Hooks.Should().ContainSingle().Subject;
        hook.Unresolved.Should().Be(BindingArguments.HookOrder);
        hook.HasUnresolvedOrder.Should().BeTrue();
        hook.HookOrder.Should().Be(ProjectHookBinding.DefaultHookOrder);
        hook.IsValid.Should().BeTrue("the order does not decide which scenarios the hook applies to");
    }

    [Fact]
    public async Task Absent_hook_order_is_the_default_and_resolved()
    {
        var bindings = await ParseBindings(@"[BeforeScenario] public void Hook() { }");

        var hook = bindings.Hooks.Should().ContainSingle().Subject;
        hook.HookOrder.Should().Be(ProjectHookBinding.DefaultHookOrder);
        hook.HasUnresolvedOrder.Should().BeFalse();
    }
}
