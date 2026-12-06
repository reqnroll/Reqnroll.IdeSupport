using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery.Roslyn;

/// <summary>
/// Branch switch with the solution closed: when a switch changes a closed <c>.cs</c> file (edited, added, or its hooks changed) and
/// the startup reconciliation re-reads it (<c>UpdateFromSourceForProjectAsync</c>), the registry must
/// follow the file's new content, not keep what the previous content contributed.
/// </summary>
/// <remarks>
/// "Branch A" is modelled by applying the old file text through the same Roslyn entry point; "branch B"
/// by applying the new text for the same path. That isolates the per-file replace semantics from the
/// connector, which is exercised separately in <c>ConnectorDiscoveryStaleBindingTests</c>.
/// </remarks>
public class CSharpBindingDiscoveryBranchSwitchTests : IDisposable
{
    private readonly ILspWorkspaceScopeManager _scopeManager = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly LspIdeScope _ideScope = new(Substitute.For<IIdeSupportLogger>());
    private readonly ICSharpFileTextCache _csharpFileTextCache = new CSharpFileTextCache();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CsBranchSwitch_" + Guid.NewGuid().ToString("N"));
    private readonly LspReqnrollProject _project;
    private readonly ConnectorBindingRegistryProvider _provider;

    public CSharpBindingDiscoveryBranchSwitchTests()
    {
        Directory.CreateDirectory(_root);
        _project = DiscoveryTestSupport.MakeProject(_ideScope, _root);
        _provider = new ConnectorBindingRegistryProvider(_project, _logger);
        _project.Properties[typeof(ConnectorBindingRegistryProvider)] = _provider;
    }

    public void Dispose()
    {
        _provider.Dispose();
        _project.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task Apply(string fileName, string source)
        => await new CSharpBindingDiscoveryService(_scopeManager, _logger, _csharpFileTextCache)
            .UpdateFromSourceForProjectAsync(
                _project, Path.Combine(_root, fileName), source, CancellationToken.None, notify: false);

    private static string Steps(string expression, string className = "Steps") => $$"""
        using Reqnroll;
        [Binding]
        public class {{className}}
        {
            [Given("{{expression}}")] public void A() { }
        }
        """;

    private static string HookFile(string attribute) => $$"""
        using Reqnroll;
        [Binding]
        public class Hooks
        {
            {{attribute}} public void H() { }
        }
        """;

    // ── A3: a closed step-definition file's regex changed on the other branch ──

    [Fact]
    public async Task A3_modified_step_definition_replaces_the_old_expression()
    {
        await Apply("Steps.cs", Steps("the old wording"));
        await Apply("Steps.cs", Steps("the new wording"));

        _provider.Current.StepDefinitions.Should().ContainSingle()
            .Which.Expression.Should().Be("the new wording");
    }

    [Fact]
    public async Task A3_step_definition_removed_from_a_file_is_dropped()
    {
        await Apply("Steps.cs", Steps("a soon to be removed step"));
        await Apply("Steps.cs", "using Reqnroll;\n[Binding] public class Steps { }");

        _provider.Current.StepDefinitions.Should().BeEmpty();
    }

    // ── A2: the other branch adds bindings ────────────────────────────────────

    [Fact]
    public async Task A2_hook_added_to_an_existing_file_appears()
    {
        await Apply("Hooks.cs", "using Reqnroll;\n[Binding] public class Hooks { }");
        await Apply("Hooks.cs", HookFile("[BeforeScenario]"));

        _provider.Current.Hooks.Should().ContainSingle();
    }

    [Fact]
    public async Task A2_binding_file_added_by_the_other_branch_adds_to_existing_bindings()
    {
        await Apply("Steps.cs", Steps("an existing step"));
        await Apply("MoreSteps.cs", Steps("a step from the new file", "MoreSteps"));

        _provider.Current.StepDefinitions.Select(s => s.Expression)
            .Should().BeEquivalentTo("an existing step", "a step from the new file");
    }

    // ── A5: hook-only file edited ─────────────────────────────────────────────

    [Fact]
    public async Task A5_hook_scope_tag_change_is_reflected_without_duplicating_the_hook()
    {
        await Apply("Hooks.cs", HookFile("[BeforeScenario(\"@old\")]"));
        await Apply("Hooks.cs", HookFile("[BeforeScenario(\"@new\")]"));

        var hook = _provider.Current.Hooks.Should().ContainSingle().Subject;
        hook.Scope!.Tag!.ToString().Should().Contain("new").And.NotContain("old");
    }

    [Fact]
    public async Task A5_hook_removed_from_a_hook_only_file_is_dropped()
    {
        await Apply("Hooks.cs", HookFile("[BeforeScenario]"));
        await Apply("Hooks.cs", "using Reqnroll;\n[Binding] public class Hooks { }");

        _provider.Current.Hooks.Should().BeEmpty();
    }

    [Fact]
    public async Task A5_hook_type_change_replaces_the_hook()
    {
        await Apply("Hooks.cs", HookFile("[BeforeScenario]"));
        await Apply("Hooks.cs", HookFile("[AfterScenario]"));

        _provider.Current.Hooks.Should().ContainSingle()
            .Which.HookType.Should().Be(HookType.AfterScenario);
    }
}
