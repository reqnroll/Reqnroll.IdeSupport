using Reqnroll.IdeSupport.LSP.Core.TagExpressions;

namespace Reqnroll.IdeSupport.LSP.Core.Tests.Bindings;

/// <summary>
/// When an edit re-parses a <c>.cs</c> file, arguments the parse cannot evaluate keep the value of
/// the binding being replaced (the connector's compiled value after a build), while locations come
/// from the fresh parse.
/// </summary>
public class UnresolvedArgumentCarryOverTests
{
    private const string FilePath = @"C:\Project\Steps.cs";
    private const string Method = "TestProject.Steps.I_log_in";

    private static CSharpStepDefinitionFile File(string body) =>
        FileDetails.FromPath(FilePath).WithCSharpContent($@"using Reqnroll;
namespace TestProject
{{
    [Binding]
    public class Steps
    {{
{body}
    }}
}}");

    private static ProjectStepDefinitionBinding Connector(string expression, string method = Method,
        ScenarioBlock block = ScenarioBlock.Given, int? attributeSourceLine = null, BindingScope? scope = null,
        string? error = null, bool withRegex = true) =>
        new(block, withRegex ? new Regex($"^{expression}$") : null, scope,
            new ProjectBindingImplementation(method, Array.Empty<string>(), new SourceLocation(FilePath, 40, 5)),
            expression, error, attributeSourceLine);

    private static ProjectHookBinding ConnectorHook(BindingScope? scope, int? order, string method = "TestProject.Steps.Hook") =>
        new(new ProjectBindingImplementation(method, Array.Empty<string>(), new SourceLocation(FilePath, 40, 5)),
            scope, HookType.BeforeScenario, order, error: null);

    private static BindingScope Scope(string tag) =>
        ScopeNormalizer.Build(new[] { new ScopeSpec(tag, null, null) }, new ReqnrollTagExpressionParser())!;

    private static ProjectBindingRegistry Registry(IEnumerable<ProjectStepDefinitionBinding> steps,
        IEnumerable<ProjectHookBinding>? hooks = null) =>
        new(steps, hooks ?? Array.Empty<ProjectHookBinding>(), projectHash: 1);

    [Fact]
    public async Task Unresolved_expression_keeps_the_connector_value_and_takes_the_fresh_location()
    {
        var registry = Registry(new[] { Connector("I log in", attributeSourceLine: 39) });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        var binding = updated.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.None);
        binding.SpecifiedExpression.Should().Be("I log in");
        binding.Regex!.IsMatch("I log in").Should().BeTrue();
        binding.IsValid.Should().BeTrue();
        binding.AttributeSourceLine.Should().Be(8, "line numbers come from the fresh parse");
        binding.Implementation.SourceLocation!.SourceFileLine.Should().Be(9);
    }

    [Fact]
    public async Task Kept_value_survives_further_edits()
    {
        var registry = Registry(new[] { Connector("I log in") });
        var source = File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }");

        var afterFirstEdit = await registry.ReplaceBindings(source);
        var afterSecondEdit = await afterFirstEdit.ReplaceBindings(source);

        afterSecondEdit.StepDefinitions.Should().ContainSingle()
            .Which.SpecifiedExpression.Should().Be("I log in");
    }

    [Fact]
    public async Task Without_a_build_the_expression_stays_unresolved()
    {
        var updated = await ProjectBindingRegistry.Invalid.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        var binding = updated.StepDefinitions.Should().ContainSingle().Subject;
        binding.HasUnresolvedExpression.Should().BeTrue();
        binding.Regex.Should().BeNull();
    }

    [Fact]
    public async Task A_replaced_binding_of_another_method_is_not_used()
    {
        var registry = Registry(new[] { Connector("I log in", method: "TestProject.Steps.Other") });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Should().ContainSingle()
            .Which.HasUnresolvedExpression.Should().BeTrue();
    }

    [Fact]
    public async Task A_replaced_binding_of_another_step_type_is_not_used()
    {
        var registry = Registry(new[] { Connector("I log in", block: ScenarioBlock.When) });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Should().ContainSingle()
            .Which.HasUnresolvedExpression.Should().BeTrue();
    }

    [Fact]
    public async Task An_invalid_replaced_binding_is_not_used()
    {
        var registry = Registry(new[] { Connector("I log in", withRegex: false, error: "Invalid step definition: x") });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Should().ContainSingle()
            .Which.HasUnresolvedExpression.Should().BeTrue();
    }

    [Fact]
    public async Task A_literal_sibling_claims_its_own_value_and_the_unresolved_one_gets_the_rest()
    {
        var registry = Registry(new[] { Connector("I log in"), Connector("I sign in") });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(""I sign in"")]
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Select(b => b.SpecifiedExpression)
            .Should().BeEquivalentTo("I sign in", "I log in");
        updated.StepDefinitions.Should().OnlyContain(b => b.Unresolved == BindingArguments.None);
    }

    [Fact]
    public async Task Several_unresolved_expressions_are_paired_in_attribute_line_order()
    {
        var registry = Registry(new[]
        {
            Connector("second", attributeSourceLine: 8),
            Connector("first", attributeSourceLine: 7)
        });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.First)]
        [Given(Texts.Second)]
        public void I_log_in() { }"));

        updated.StepDefinitions.OrderBy(b => b.AttributeSourceLine).Select(b => b.SpecifiedExpression)
            .Should().Equal("first", "second");
    }

    [Fact]
    public async Task Several_unresolved_expressions_stay_unresolved_when_the_pairing_is_ambiguous()
    {
        // The connector's attribute lines are unknown, so which value belongs to which attribute is too.
        var registry = Registry(new[] { Connector("first"), Connector("second") });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.First)]
        [Given(Texts.Second)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Should().HaveCount(2).And.OnlyContain(b => b.HasUnresolvedExpression);
    }

    [Fact]
    public async Task Unresolved_scope_keeps_the_connector_scope()
    {
        var registry = Registry(new[] { Connector("I log in", scope: Scope("@smoke")) });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(""I log in"")]
        [Scope(Tag = Tags.Smoke)]
        public void I_log_in() { }"));

        var binding = updated.StepDefinitions.Should().ContainSingle().Subject;
        binding.Unresolved.Should().Be(BindingArguments.None);
        binding.Scope!.ToString().Should().Contain("@smoke");
        binding.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Unresolved_hook_tag_and_order_keep_the_connector_values()
    {
        var registry = Registry(
            Array.Empty<ProjectStepDefinitionBinding>(),
            new[] { ConnectorHook(Scope("@db"), order: 3) });

        var updated = await registry.ReplaceBindings(File(@"
        [BeforeScenario(Tags.Db, Order = HookOrders.Early)]
        public void Hook() { }"));

        var hook = updated.Hooks.Should().ContainSingle().Subject;
        hook.Unresolved.Should().Be(BindingArguments.None);
        hook.Scope!.ToString().Should().Contain("@db");
        hook.HookOrder.Should().Be(3);
        hook.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Carrying_the_connector_values_over_reports_no_change()
    {
        var registry = Registry(
            new[] { Connector("I log in") },
            new[] { ConnectorHook(Scope("@db"), order: 3) });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }

        [BeforeScenario(Tags.Db, Order = HookOrders.Early)]
        public void Hook() { }"));

        ProjectBindingRegistry.HasExpressionChanges(registry, updated, FilePath).Should().BeFalse();
        ProjectBindingRegistry.HasHookChanges(registry, updated, FilePath).Should().BeFalse();
    }

    [Fact]
    public async Task A_literal_replaced_by_a_constant_is_not_kept_as_the_constants_value()
    {
        var registry = await ProjectBindingRegistry.Invalid.ReplaceBindings(File(@"
        [Given(""I log in"")]
        public void I_log_in() { }"));

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        var binding = updated.StepDefinitions.Should().ContainSingle().Subject;
        binding.HasUnresolvedExpression.Should().BeTrue("the old literal was read from the source text, not compiled");
        ProjectBindingRegistry.HasExpressionChanges(registry, updated, FilePath).Should().BeTrue();
    }

    [Fact]
    public async Task A_literal_replaced_by_a_constant_after_a_build_keeps_the_compiled_value()
    {
        // After a build the predecessor is the connector's binding, whose value is the compiled
        // literal. The new constant's value is unknown until the next build; keeping the compiled
        // value is the documented limitation that an edited value stays stale until then.
        var registry = Registry(new[] { Connector("I log in") });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Should().ContainSingle().Which.SpecifiedExpression.Should().Be("I log in");
    }

    [Fact]
    public async Task A_carried_value_is_marked_as_compiled_and_the_fresh_parse_values_are_not()
    {
        var registry = Registry(new[] { Connector("I log in"), Connector("I sign in") });

        var updated = await registry.ReplaceBindings(File(@"
        [Given(""I sign in"")]
        [Given(Texts.Login)]
        public void I_log_in() { }"));

        updated.StepDefinitions.Single(b => b.SpecifiedExpression == "I log in")
            .CompiledValues.Should().Be(BindingArguments.Expression);
        updated.StepDefinitions.Single(b => b.SpecifiedExpression == "I sign in")
            .CompiledValues.Should().Be(BindingArguments.None);
    }
}
