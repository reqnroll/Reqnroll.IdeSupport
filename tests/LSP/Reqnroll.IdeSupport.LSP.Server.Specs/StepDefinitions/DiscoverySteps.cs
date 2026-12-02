using AwesomeAssertions;
using Reqnroll;
using Reqnroll.IdeSupport.LSP.Server.Specs.Support;
using Xunit;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.StepDefinitions;

/// <summary>
/// Binding-discovery specs, re-homed from the Visual Studio specs.  The discovery implementation
/// they target (the ported out-of-process connector) lives only in the net10 LSP server, so the
/// specs run here rather than in the net481 VS specs project.
/// <para>
/// Every scenario runs the <em>real</em> connector against a prebuilt fixture (latest Reqnroll,
/// built for net481, net8.0 and net10.0) and asserts on the resulting <c>ProjectBindingRegistry</c>.
/// Discovery uses the net10.0 build unless a scenario names another target framework; the other
/// project-shape steps name the fixture's features and do not change what is discovered.
/// </para>
/// </summary>
[Binding]
public sealed class DiscoverySteps
{
    private readonly DiscoveryContext _ctx;

    public DiscoverySteps(DiscoveryContext ctx) => _ctx = ctx;

    // ── Given: project shapes served by the prebuilt fixture ────────────────────

    [Given("there is a small Reqnroll project")]
    [Given("there is a small Reqnroll project with hooks")]
    [Given("there is a small Reqnroll project with async bindings")]
    [Given("there is a simple Reqnroll project for the latest version")]
    [Given("there is a simple Reqnroll project with plugin for the latest version")]
    [Given("there is a simple Reqnroll project with external bindings for the latest version")]
    [Given("there is a simple Reqnroll project with unicode bindings for the latest version")]
    [Given("the project is built")]
    public void GivenAProjectServedByTheFixture() { }

    [Given(@"there is a simple Reqnroll project targeting (.*)")]
    public void GivenAProjectTargeting(string targetFramework)
        => _ctx.TargetFramework = targetFramework;

    // ── When ────────────────────────────────────────────────────────────────────

    [When("the binding discovery performed")]
    public void WhenTheBindingDiscoveryPerformed()
    {
        Skip.IfNot(FixtureDiscovery.IsAvailableFor(_ctx.TargetFramework),
            $"The connector and/or the bindings fixture's {_ctx.TargetFramework} build are not deployed next to the test host.");

        _ctx.Registry = FixtureDiscovery.Discover(_ctx.TargetFramework);
        _ctx.Registry.Should().NotBeSameAs(
            Reqnroll.IdeSupport.LSP.Core.Bindings.ProjectBindingRegistry.Invalid,
            "discovery should produce a populated registry");
    }

    // ── Then ────────────────────────────────────────────────────────────────────

    [Then("the discovery succeeds with several step definitions")]
    public void ThenSeveralStepDefinitions()
        => _ctx.Registry!.StepDefinitions.Length.Should().BeGreaterThan(1);

    [Then("the discovery succeeds with hooks")]
    public void ThenHooks()
        => _ctx.Registry!.Hooks.Length.Should().BeGreaterThan(0);

    [Then(@"there is a ""(.*)"" step with regex ""(.*)""")]
    public void ThenThereIsAStepWithRegex(ScenarioBlock stepType, string regexFragment)
        => _ctx.Registry!.StepDefinitions.Should().Contain(sd =>
            sd.StepDefinitionType.ToString() == stepType.ToString() &&
            sd.Regex != null && sd.Regex.ToString().Contains(regexFragment));

    [Then(@"there is a step definition matching ""(.*)""")]
    public void ThenThereIsAStepDefinitionMatching(string stepText)
        => _ctx.Registry!.StepDefinitions.Should().Contain(
            sd => sd.Regex != null && sd.Regex.IsMatch(stepText),
            $"a discovered step definition should match '{stepText}'");

    [Then("there is a step definition with Unicode regex")]
    public void ThenThereIsAUnicodeStep()
        => _ctx.Registry!.StepDefinitions.Should().Contain(sd =>
            sd.Regex != null && sd.Regex.ToString().Contains("Árvíztűrő"));

    [Then("the step definitions contain source file and line")]
    public void ThenStepDefinitionsContainSourceFileAndLine()
    {
        var withSource = _ctx.Registry!.StepDefinitions
            .Where(sd => sd.Implementation?.SourceLocation is not null)
            .ToList();

        withSource.Should().NotBeEmpty("the connector should emit source locations for a Debug build");
        foreach (var sd in withSource)
        {
            var loc = sd.Implementation.SourceLocation!;
            loc.SourceFile.Should().NotBeNullOrEmpty();
            File.Exists(loc.SourceFile).Should().BeTrue($"source file '{loc.SourceFile}' should exist");
            loc.SourceFileLine.Should().BeGreaterThan(1);
        }
    }

    [Then(@"every step definition and hook carries a method identity from the ""(.*)"" assembly")]
    public void ThenEveryBindingCarriesAMethodIdentity(string assemblyName)
    {
        var implementations = _ctx.Registry!.StepDefinitions.Select(sd => sd.Implementation)
            .Concat(_ctx.Registry.Hooks.Select(h => h.Implementation))
            .ToList();

        implementations.Should().NotBeEmpty();
        foreach (var implementation in implementations)
        {
            implementation.Identity.Should().NotBeNull($"'{implementation.Method}' should carry a method identity");
            implementation.Identity!.AssemblyIdentity.Should().StartWith(assemblyName + ",");
            implementation.Identity.DocumentationCommentId.Should().StartWith("M:");
        }
    }

    [Then(@"the step ""(.*)"" is located at its own method declaration")]
    public void ThenTheStepIsLocatedAtItsOwnMethodDeclaration(string stepText)
    {
        var binding = _ctx.Registry!.StepDefinitions
            .Where(sd => sd.Regex != null && sd.Regex.IsMatch(stepText))
            .Should().ContainSingle($"exactly one step definition should match '{stepText}'").Subject;
        var location = binding.Implementation.SourceLocation;
        location.Should().NotBeNull();

        // The declaration is the first "public" line after the binding's own attribute.
        var lines = File.ReadAllLines(location!.SourceFile);
        var attributeIndex = Array.FindIndex(lines, l => l.Contains($"(\"{binding.Expression}\")"));
        attributeIndex.Should().BeGreaterThanOrEqualTo(0, $"the attribute for '{binding.Expression}' should be in the source");
        var declarationIndex = Array.FindIndex(lines, attributeIndex + 1, l => l.TrimStart().StartsWith("public "));

        location.SourceFileLine.Should().Be(declarationIndex + 1);
    }

    [Then(@"the step ""(.*)"" is bound to ""(.*)""")]
    public void ThenTheStepIsBoundTo(string stepText, string documentationCommentId)
        => _ctx.Registry!.StepDefinitions
            .Where(sd => sd.Regex != null && sd.Regex.IsMatch(stepText))
            .Should().ContainSingle($"exactly one step definition should match '{stepText}'")
            .Which.Implementation.Identity!.DocumentationCommentId.Should().Be(documentationCommentId);
}
