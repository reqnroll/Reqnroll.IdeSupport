using System.Collections.Immutable;
using System.Diagnostics;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Roslyn;
using Reqnroll.IdeSupport.LSP.Server.Documents;
using Reqnroll.IdeSupport.LSP.Server.Registry;
using Reqnroll.IdeSupport.Common.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Workspace;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Discovery;
using Reqnroll.IdeSupport.LSP.Core.Workspace;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery.Roslyn;

/// <summary>
/// Unit tests for <see cref="CSharpBindingDiscoveryService"/>.
/// Verifies the fan-out to N owning projects and the unowned-gate.
/// </summary>
public class CSharpBindingDiscoveryServiceTests : IDisposable
{
    private readonly ILspWorkspaceScopeManager _scopeManager = Substitute.For<ILspWorkspaceScopeManager>();
    private readonly IIdeSupportLogger           _logger       = Substitute.For<IIdeSupportLogger>();
    private readonly IIdeSupportLogger           _ideLogger    = Substitute.For<IIdeSupportLogger>();
    private readonly LspIdeScope               _ideScope;

    private readonly string _root1 = Path.Combine(Path.GetTempPath(), "CsBDSTests_" + Guid.NewGuid().ToString("N"));
    private readonly string _root2 = Path.Combine(Path.GetTempPath(), "CsBDSTests_" + Guid.NewGuid().ToString("N"));

    private static readonly DocumentUri CsUri =
        DocumentUri.FromFileSystemPath("/workspace/src/StepDefinitions.cs");

    public CSharpBindingDiscoveryServiceTests()
    {
        _ideScope = new LspIdeScope(_ideLogger);
        Directory.CreateDirectory(_root1);
        Directory.CreateDirectory(_root2);
    }

    public void Dispose()
    {
        // LspIdeScope is not IDisposable; no cleanup needed for it.
        try { if (Directory.Exists(_root1)) Directory.Delete(_root1, recursive: true); } catch { }
        try { if (Directory.Exists(_root2)) Directory.Delete(_root2, recursive: true); } catch { }
    }

    private readonly ICSharpFileTextCache _csharpFileTextCache = new CSharpFileTextCache();

    private CSharpBindingDiscoveryService CreateSut() => new(_scopeManager, _logger, _csharpFileTextCache);

    // Non-empty source with a real binding: BindingRegistryChanged is only raised when a
    // binding's matched expression actually changes, so an empty-to-empty "update" (the
    // registry's starting state) would never fire it.
    private const string StepDefinitionSource = @"
namespace S
{
    [Reqnroll.Binding]
    public class Steps
    {
        [Reqnroll.Given(""a step"")]
        public void Method() { }
    }
}";

    private CSharpBindingDiscoveryService CreateSutWithTelemetry(ILspTelemetryService telemetry) =>
        new(_scopeManager, _logger, _csharpFileTextCache, telemetry);

    // ── I2 unowned gate ───────────────────────────────────────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_logs_I2_skip_when_file_is_unowned()
    {
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(Array.Empty<LspReqnrollProject>());
        _scopeManager.GetMembershipState(Arg.Any<DocumentUri>())
            .Returns(MembershipState.Unowned);

        await CreateSut().UpdateFromSourceAsync(CsUri, string.Empty, false, CancellationToken.None);

        // LogVerbose is a static extension method — verify via the underlying Log() call.
        _logger.Received().Log(Arg.Is<LogMessage>(m =>
            m.Level == TraceLevel.Verbose &&
            m.Message.Contains("excluded") && m.Message.Contains("I2")));
    }

    [Fact]
    public async Task UpdateFromSourceAsync_logs_skip_when_file_is_pending()
    {
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(Array.Empty<LspReqnrollProject>());
        _scopeManager.GetMembershipState(Arg.Any<DocumentUri>())
            .Returns(MembershipState.Pending);

        await CreateSut().UpdateFromSourceAsync(CsUri, string.Empty, false, CancellationToken.None);

        _logger.Received().Log(Arg.Is<LogMessage>(m =>
            m.Level == TraceLevel.Verbose &&
            (m.Message.Contains("No project owns") || m.Message.Contains("state=Pending"))));
    }

    [Fact]
    public async Task UpdateFromSourceAsync_logs_skip_when_project_has_no_provider()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        // No ConnectorBindingRegistryProvider in project.Properties.
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project });

        await CreateSut().UpdateFromSourceAsync(CsUri, string.Empty, false, CancellationToken.None);

        _logger.Received().Log(Arg.Is<LogMessage>(m =>
            m.Level == TraceLevel.Verbose && m.Message.Contains("no binding provider")));

        project.Dispose();
    }

    // ── Fan-out to N owners ───────────────────────────────────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_fans_out_to_all_owning_projects()
    {
        // Two projects, each with a real ConnectorBindingRegistryProvider.
        var project1 = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var project2 = DiscoveryTestSupport.MakeProject(_ideScope, _root2);

        var provider1 = new ConnectorBindingRegistryProvider(project1, _logger);
        var provider2 = new ConnectorBindingRegistryProvider(project2, _logger);
        project1.Properties[typeof(ConnectorBindingRegistryProvider)] = provider1;
        project2.Properties[typeof(ConnectorBindingRegistryProvider)] = provider2;

        var changed1 = false;
        var changed2 = false;
        provider1.BindingRegistryChanged += (_, _) => changed1 = true;
        provider2.BindingRegistryChanged += (_, _) => changed2 = true;

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project1, project2 });

        // A URI that GetFileSystemPath() returns a non-empty value for.
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        await CreateSut().UpdateFromSourceAsync(csUri, StepDefinitionSource, false, CancellationToken.None);

        changed1.Should().BeTrue("provider1 should be updated for project1");
        changed2.Should().BeTrue("provider2 should be updated for project2");

        provider1.Dispose();
        provider2.Dispose();
        project1.Dispose();
        project2.Dispose();
    }

    // ── Staleness short-circuit (rapid-typing pileup) ────────────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_skips_when_superseded_by_a_newer_edit_in_the_text_cache()
    {
        // Simulates a rapid-typing pileup: IParseCoordinator chains every scheduled didChange
        // rather than cancelling superseded ones (by design -- see its remarks), so an older
        // scheduled call can still take its turn after a newer edit already landed and updated
        // the live-text cache. That older call's text is stale and its parse result would never
        // be observed, so it must skip before doing any owner-resolution or Roslyn work.
        _csharpFileTextCache.Update(CsUri, "newer text a later edit already wrote");

        await CreateSut().UpdateFromSourceAsync(
            CsUri, "stale text from an older, now-superseded edit", false, CancellationToken.None);

        _scopeManager.DidNotReceive().ResolveOwners(Arg.Any<DocumentUri>());
    }

    [Fact]
    public async Task UpdateFromSourceAsync_proceeds_when_the_text_cache_still_matches()
    {
        _csharpFileTextCache.Update(CsUri, StepDefinitionSource);

        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;

        var changed = false;
        provider.BindingRegistryChanged += (_, _) => changed = true;

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });

        await CreateSut().UpdateFromSourceAsync(CsUri, StepDefinitionSource, false, CancellationToken.None);

        changed.Should().BeTrue("the cache's current text matches this call's text, so it is not superseded");

        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_proceeds_when_nothing_is_cached_yet()
    {
        // No cache entry (TryGet returns false) means nothing to compare against -- must not be
        // treated as "superseded", or the very first parse for a URI would always be skipped.
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;

        var changed = false;
        provider.BindingRegistryChanged += (_, _) => changed = true;

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });

        await CreateSut().UpdateFromSourceAsync(CsUri, StepDefinitionSource, false, CancellationToken.None);

        changed.Should().BeTrue("an uncached URI has nothing to compare against, so the parse must proceed");

        provider.Dispose();
        project.Dispose();
    }

    // ── UpdateFromSourceForProjectAsync (index-bypassing, startup reconciliation) ─

    [Fact]
    public async Task UpdateFromSourceForProjectAsync_applies_to_given_project_without_resolving_owners()
    {
        var project  = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;

        var changed = false;
        provider.BindingRegistryChanged += (_, _) => changed = true;

        var csPath = Path.Combine(_root1, "Steps.cs");

        await CreateSut().UpdateFromSourceForProjectAsync(project, csPath, StepDefinitionSource, CancellationToken.None);

        changed.Should().BeTrue("the known project's provider should be patched directly");
        // The whole point of this overload: it never consults the membership index.
        _scopeManager.DidNotReceive().ResolveOwners(Arg.Any<DocumentUri>());

        provider.Dispose();
        project.Dispose();
    }

    // BindingRegistryChangedHandler.RediscoverCsFilesAsync passes notify: false because
    // its own caller already reparses every open feature file and notifies unconditionally right
    // after RediscoverCsFilesAsync returns -- a second independent event here would duplicate that
    // reparse. The registry must still be patched; only the event is suppressed.
    [Fact]
    public async Task UpdateFromSourceForProjectAsync_still_applies_but_suppresses_the_event_when_notify_is_false()
    {
        var project  = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;

        var changed = false;
        provider.BindingRegistryChanged += (_, _) => changed = true;

        var csPath = Path.Combine(_root1, "Steps.cs");

        await CreateSut().UpdateFromSourceForProjectAsync(
            project, csPath, StepDefinitionSource, CancellationToken.None, notify: false);

        changed.Should().BeFalse("notify: false must suppress BindingRegistryChanged");
        provider.Current.StepDefinitions.Should().ContainSingle("the registry must still be patched regardless of notify");

        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceForProjectAsync_noops_when_project_has_no_provider()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        // No ConnectorBindingRegistryProvider in project.Properties.

        var csPath = Path.Combine(_root1, "Steps.cs");

        // Must not throw, and should log the "no binding provider" skip.
        await CreateSut().UpdateFromSourceForProjectAsync(project, csPath, string.Empty, CancellationToken.None);

        _logger.Received().Log(Arg.Is<LogMessage>(m =>
            m.Level == TraceLevel.Verbose && m.Message.Contains("no binding provider")));

        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceForProjectAsync_noops_on_empty_path()
    {
        var project  = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;

        var changed = false;
        provider.BindingRegistryChanged += (_, _) => changed = true;

        await CreateSut().UpdateFromSourceForProjectAsync(project, string.Empty, string.Empty, CancellationToken.None);

        changed.Should().BeFalse("an empty file path is a no-op");

        provider.Dispose();
        project.Dispose();
    }

    // ── Fan-out (continued) ───────────────────────────────────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_with_single_owner_updates_only_that_provider()
    {
        var project1 = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var project2 = DiscoveryTestSupport.MakeProject(_ideScope, _root2);

        var provider1 = new ConnectorBindingRegistryProvider(project1, _logger);
        var provider2 = new ConnectorBindingRegistryProvider(project2, _logger);
        project1.Properties[typeof(ConnectorBindingRegistryProvider)] = provider1;
        project2.Properties[typeof(ConnectorBindingRegistryProvider)] = provider2;

        var changed1 = false;
        var changed2 = false;
        provider1.BindingRegistryChanged += (_, _) => changed1 = true;
        provider2.BindingRegistryChanged += (_, _) => changed2 = true;

        // Only project1 owns the file.
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project1 });

        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        await CreateSut().UpdateFromSourceAsync(csUri, StepDefinitionSource, false, CancellationToken.None);

        changed1.Should().BeTrue("project1's provider should be updated");
        changed2.Should().BeFalse("project2's provider must not be updated — it doesn't own the file");

        provider1.Dispose();
        provider2.Dispose();
        project1.Dispose();
        project2.Dispose();
    }

    // ── Telemetry ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_emits_roslyn_discovery_telemetry()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project });

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        await sut.UpdateFromSourceAsync(csUri, "class C {}", false, CancellationToken.None);

        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted,
            Arg.Is<Dictionary<string, object?>>(d =>
                "Roslyn".Equals(d["DiscoverySource"]) &&
                "csEdit".Equals(d["TriggerContext"]) &&
                false.Equals(d["IsFailed"])));
        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_roslyn_event_does_not_carry_the_file_name()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project });

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "AcmeCorpSecretSteps.cs"));

        await sut.UpdateFromSourceAsync(csUri, "class C {}", false, CancellationToken.None);

        // Privacy: a user's file name can identify them or their project.
        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted,
            Arg.Is<Dictionary<string, object?>>(d =>
                !d.ContainsKey("AffectedFile") &&
                !d.Values.Any(v => (v != null ? v.ToString() : "")!.Contains("AcmeCorpSecretSteps"))));
        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_roslyn_event_carries_the_owner_registry_binding_counts()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project });

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));
        const string source = """
            using Reqnroll;
            [Binding]
            public class S
            {
                [Given("a thing")] public void A() { }
                [BeforeScenario] public void B() { }
            }
            """;

        await sut.UpdateFromSourceAsync(csUri, source, false, CancellationToken.None);

        provider.Current.StepDefinitions.Length.Should().BeGreaterThan(0);
        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted,
            Arg.Is<Dictionary<string, object?>>(d =>
                "Roslyn".Equals(d["DiscoverySource"]) &&
                provider.Current.StepDefinitions.Length.Equals(d["StepDefinitionCount"]) &&
                provider.Current.Hooks.Length.Equals(d["HookCount"])));
        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_sets_csOpen_trigger_when_isOpen_true()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(new[] { project });

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        await sut.UpdateFromSourceAsync(csUri, "class C {}", true, CancellationToken.None);

        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted,
            Arg.Is<Dictionary<string, object?>>(d =>
                "Roslyn".Equals(d["DiscoverySource"]) &&
                "csOpen".Equals(d["TriggerContext"])));
        provider.Dispose();
        project.Dispose();
    }

    // ── Telemetry: only owners that use Reqnroll are reported ─────────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_sends_no_roslyn_event_when_no_owner_uses_Reqnroll()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });
        var relevance = Substitute.For<IProjectTelemetryRelevance>();
        relevance.Evaluate(project).Returns(ProjectTelemetryState.No);

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = new CSharpBindingDiscoveryService(_scopeManager, _logger, _csharpFileTextCache, telemetry, relevance);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Class1.cs"));

        await sut.UpdateFromSourceAsync(csUri, "class C {}", false, CancellationToken.None);

        telemetry.DidNotReceive().SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted, Arg.Any<Dictionary<string, object?>>());
        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_reports_only_the_owners_that_use_Reqnroll()
    {
        var library = DiscoveryTestSupport.MakeProject(_ideScope, _root1, ".NETStandard,Version=v2.0");
        var specs = DiscoveryTestSupport.MakeProject(_ideScope, _root2);
        var libraryProvider = new ConnectorBindingRegistryProvider(library, _logger);
        var specsProvider = new ConnectorBindingRegistryProvider(specs, _logger);
        library.Properties[typeof(ConnectorBindingRegistryProvider)] = libraryProvider;
        specs.Properties[typeof(ConnectorBindingRegistryProvider)] = specsProvider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { library, specs });
        var relevance = Substitute.For<IProjectTelemetryRelevance>();
        relevance.Evaluate(library).Returns(ProjectTelemetryState.Unknown);
        relevance.Evaluate(specs).Returns(ProjectTelemetryState.Yes);

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = new CSharpBindingDiscoveryService(_scopeManager, _logger, _csharpFileTextCache, telemetry, relevance);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Shared.cs"));

        await sut.UpdateFromSourceAsync(csUri, "class C {}", false, CancellationToken.None);

        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted,
            Arg.Is<Dictionary<string, object?>>(d =>
                1.Equals(d["ProjectCount"]) &&
                ".NETCoreApp,Version=v8.0".Equals(d["ProjectTargetFramework"])));
        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_reports_the_parse_that_finds_a_projects_first_binding()
    {
        // The owner has no Reqnroll signal until this parse adds a step definition to its registry,
        // so both Project.Opened and this parse's discovery event must be sent.
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });
        var lookup = Substitute.For<IProjectFeatureFileLookup>();
        lookup.HasFeatureFiles(Arg.Any<IProjectScope>()).Returns(false);

        var telemetry = Substitute.For<ILspTelemetryService>();
        var relevance = new ProjectTelemetryRelevance(
            _scopeManager, Substitute.For<IReqnrollProjectDetector>(), lookup, _logger, telemetry);
        _scopeManager.ProjectDiscovered += Raise.Event<Action<LspReqnrollProject>>(project);
        relevance.Evaluate(project).Should().Be(ProjectTelemetryState.No);
        var sut = new CSharpBindingDiscoveryService(_scopeManager, _logger, _csharpFileTextCache, telemetry, relevance);
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        await sut.UpdateFromSourceAsync(csUri, StepDefinitionSource, false, CancellationToken.None);

        telemetry.Received(1).SendEvent(TelemetryEvents.ProjectOpened, Arg.Any<Dictionary<string, object?>>());
        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted, Arg.Any<Dictionary<string, object?>>());
        provider.Dispose();
        project.Dispose();
    }

    // ── isOpen gated on HasSuccessfulConnectorRun ────────────────────

    [Fact]
    public async Task UpdateFromSourceAsync_skips_the_parse_on_didOpen_once_this_file_was_already_reconciled()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var discovery = Substitute.For<IConnectorDiscoveryService>();
        discovery.RunDiscovery(Arg.Any<IProjectScope>(), Arg.Any<ProjectBindingRegistry>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ConnectorDiscoveryOutcome.Discovered(new ProjectBindingRegistry(
                ImmutableArray<ProjectStepDefinitionBinding>.Empty, ImmutableArray<ProjectHookBinding>.Empty, projectHash: 1), "hash-1"));
        var provider = new ConnectorBindingRegistryProvider(project, discovery, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });

        // Drive a real, successful connector run first.
        var connectorDone = new TaskCompletionSource();
        provider.BindingRegistryChanged += (_, _) => connectorDone.TrySetResult();
        provider.TriggerRefresh();
        await Task.WhenAny(connectorDone.Task, Task.Delay(5000));
        provider.HasSuccessfulConnectorRun.Should().BeTrue("test setup: the connector run must have landed before asserting the skip");

        var csPath = Path.Combine(_root1, "Steps.cs");
        var csUri = DocumentUri.FromFileSystemPath(csPath);

        // Simulate BindingRegistryChangedHandler.RediscoverCsFilesAsync having already reconciled
        // this exact file (with this exact buffer text) as part of that startup reconciliation pass.
        var file = FileDetails.FromPath(csPath).WithCSharpContent(StepDefinitionSource);
        await provider.ApplyRoslynFileUpdateAsync(file, notify: false);
        provider.Current.StepDefinitions.Should().ContainSingle(
            "test setup: the file must already be reconciled before asserting the didOpen skip");

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);

        await sut.UpdateFromSourceAsync(csUri, StepDefinitionSource, isOpen: true, CancellationToken.None);

        provider.Current.StepDefinitions.Should().ContainSingle(
            "the file was already reconciled; a redundant didOpen parse must not run");
        telemetry.DidNotReceiveWithAnyArgs().SendEvent(default!, default!);

        provider.Dispose();
        project.Dispose();
    }

    // Regression guard: a didOpen arriving after RediscoverCsFilesAsync's snapshot (but before the user's
    // first edit) must still parse the file, even though the project already has a successful
    // connector run -- HasSuccessfulConnectorRun alone proves nothing about *this* file.
    [Fact]
    public async Task UpdateFromSourceAsync_still_parses_on_didOpen_when_this_file_was_never_reconciled()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var discovery = Substitute.For<IConnectorDiscoveryService>();
        discovery.RunDiscovery(Arg.Any<IProjectScope>(), Arg.Any<ProjectBindingRegistry>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ConnectorDiscoveryOutcome.Discovered(new ProjectBindingRegistry(
                ImmutableArray<ProjectStepDefinitionBinding>.Empty, ImmutableArray<ProjectHookBinding>.Empty, projectHash: 1), "hash-1"));
        var provider = new ConnectorBindingRegistryProvider(project, discovery, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });

        // Drive a real, successful connector run -- for the project as a whole -- but this
        // particular file's didOpen arrived too late for RediscoverCsFilesAsync's snapshot, so it
        // was never reconciled: the registry has nothing for it.
        var connectorDone = new TaskCompletionSource();
        provider.BindingRegistryChanged += (_, _) => connectorDone.TrySetResult();
        provider.TriggerRefresh();
        await Task.WhenAny(connectorDone.Task, Task.Delay(5000));
        provider.HasSuccessfulConnectorRun.Should().BeTrue("test setup: the connector run must have landed first");
        provider.Current.StepDefinitions.Should().BeEmpty("test setup: this file must not have been reconciled yet");

        var sut = CreateSut();
        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        await sut.UpdateFromSourceAsync(csUri, StepDefinitionSource, isOpen: true, CancellationToken.None);

        provider.Current.StepDefinitions.Should().ContainSingle(
            "the file was never reconciled, so didOpen must still parse it despite the project's successful connector run");

        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_still_applies_on_didChange_even_after_a_successful_connector_run()
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var discovery = Substitute.For<IConnectorDiscoveryService>();
        discovery.RunDiscovery(Arg.Any<IProjectScope>(), Arg.Any<ProjectBindingRegistry>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ConnectorDiscoveryOutcome.Discovered(new ProjectBindingRegistry(
                ImmutableArray<ProjectStepDefinitionBinding>.Empty, ImmutableArray<ProjectHookBinding>.Empty, projectHash: 1), "hash-1"));
        var provider = new ConnectorBindingRegistryProvider(project, discovery, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });

        var connectorDone = new TaskCompletionSource();
        provider.BindingRegistryChanged += (_, _) => connectorDone.TrySetResult();
        provider.TriggerRefresh();
        await Task.WhenAny(connectorDone.Task, Task.Delay(5000));
        provider.HasSuccessfulConnectorRun.Should().BeTrue("test setup: the connector run must have landed before asserting didChange still applies");

        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));

        // isOpen: false -- an edit, not an open -- must always apply regardless of connector status.
        await CreateSut().UpdateFromSourceAsync(csUri, StepDefinitionSource, isOpen: false, CancellationToken.None);

        provider.Current.StepDefinitions.Should().ContainSingle("a live edit must always be reflected, even once the connector has already run");

        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_applies_on_didOpen_before_the_connector_has_ever_succeeded()
    {
        // The VS Code steady state: no compiled DLL yet, so
        // HasSuccessfulConnectorRun is false and didOpen must still be the source of bindings.
        var project = DiscoveryTestSupport.MakeProject(_ideScope, _root1);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { project });

        provider.HasSuccessfulConnectorRun.Should().BeFalse();

        var csUri = DocumentUri.FromFileSystemPath(Path.Combine(_root1, "Steps.cs"));
        await CreateSut().UpdateFromSourceAsync(csUri, StepDefinitionSource, isOpen: true, CancellationToken.None);

        provider.Current.StepDefinitions.Should().ContainSingle();

        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_skips_telemetry_when_owners_is_empty()
    {
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(Array.Empty<LspReqnrollProject>());
        _scopeManager.GetMembershipState(Arg.Any<DocumentUri>())
            .Returns(MembershipState.Pending);

        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = CreateSutWithTelemetry(telemetry);

        await sut.UpdateFromSourceAsync(CsUri, string.Empty, false, CancellationToken.None);

        telemetry.DidNotReceiveWithAnyArgs().SendEvent(default!, default!);
    }

    // ── Projects that consume a binding library's file without owning it ──────

    private static string StepSource(string expression, string className = "Steps") => $@"
namespace Lib
{{
    [Reqnroll.Binding]
    public class {className}
    {{
        [Reqnroll.When(""{expression}"")]
        public void Method() {{ }}
    }}
}}";

    private (LspReqnrollProject Project, ConnectorBindingRegistryProvider Provider) MakeProjectWithProvider(string root)
    {
        var project = DiscoveryTestSupport.MakeProject(_ideScope, root);
        var provider = new ConnectorBindingRegistryProvider(project, _logger);
        project.Properties[typeof(ConnectorBindingRegistryProvider)] = provider;
        return (project, provider);
    }

    private static string[] Expressions(ConnectorBindingRegistryProvider provider)
        => provider.Current.StepDefinitions.Select(sd => sd.Regex.ToString()).ToArray();

    [Fact]
    public async Task UpdateFromSourceAsync_patches_a_project_that_consumes_the_file_without_owning_it()
    {
        // Library project owns Steps.cs; the test project references the library, so its own
        // registry already reports the library file's binding (as a connector run would).
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var libraryFile = Path.Combine(_root1, "Steps.cs");
        var csUri = DocumentUri.FromFileSystemPath(libraryFile);
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(library, libraryFile, StepSource("the basket is prepared"), CancellationToken.None);
        await sut.UpdateFromSourceForProjectAsync(specs, libraryFile, StepSource("the basket is prepared"), CancellationToken.None);

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { library });
        _scopeManager.GetAllProjects().Returns(new[] { library, specs });

        var specsChanged = false;
        specsProvider.BindingRegistryChanged += (_, _) => specsChanged = true;

        await sut.UpdateFromSourceAsync(csUri, StepSource("the basket was prepared"), false, CancellationToken.None);

        specsChanged.Should().BeTrue("the consuming project must be notified so its open feature files reparse");
        Expressions(specsProvider).Should().ContainSingle().Which.Should().Contain("the basket was prepared");
        Expressions(libraryProvider).Should().ContainSingle().Which.Should().Contain("the basket was prepared");

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_reports_a_consuming_Reqnroll_project_when_the_owning_library_is_not_one()
    {
        // Only the consuming test project counts as Reqnroll; the event reports it alone.
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var libraryFile = Path.Combine(_root1, "Steps.cs");
        var csUri = DocumentUri.FromFileSystemPath(libraryFile);
        await CreateSut().UpdateFromSourceForProjectAsync(
            specs, libraryFile, StepSource("the basket is prepared"), CancellationToken.None);

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { library });
        _scopeManager.GetAllProjects().Returns(new[] { library, specs });
        var relevance = Substitute.For<IProjectTelemetryRelevance>();
        relevance.Evaluate(library).Returns(ProjectTelemetryState.No);
        relevance.Evaluate(specs).Returns(ProjectTelemetryState.Yes);
        var telemetry = Substitute.For<ILspTelemetryService>();
        var sut = new CSharpBindingDiscoveryService(_scopeManager, _logger, _csharpFileTextCache, telemetry, relevance);

        await sut.UpdateFromSourceAsync(csUri, StepSource("the basket was prepared"), false, CancellationToken.None);

        telemetry.Received(1).SendEvent(
            TelemetryEvents.ProjectDiscoveryExecuted,
            Arg.Is<Dictionary<string, object?>>(d =>
                1.Equals(d["ProjectCount"]) &&
                1.Equals(d[TelemetryProperties.StepDefinitionCount])));

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task UpdateFromSourceAsync_leaves_a_project_with_its_own_copy_of_the_same_binding_untouched()
    {
        // A sibling project declares an identical binding in its own file: same content,
        // different physical path, so it is not a consumer of the edited file.
        var (owner, ownerProvider) = MakeProjectWithProvider(_root1);
        var (sibling, siblingProvider) = MakeProjectWithProvider(_root2);
        var ownerFile = Path.Combine(_root1, "Steps.cs");
        var siblingFile = Path.Combine(_root2, "Steps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(owner, ownerFile, StepSource("a step"), CancellationToken.None);
        await sut.UpdateFromSourceForProjectAsync(sibling, siblingFile, StepSource("a step"), CancellationToken.None);

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { owner });
        _scopeManager.GetAllProjects().Returns(new[] { owner, sibling });

        var siblingChanged = false;
        siblingProvider.BindingRegistryChanged += (_, _) => siblingChanged = true;

        await sut.UpdateFromSourceAsync(
            DocumentUri.FromFileSystemPath(ownerFile), StepSource("a renamed step"), false, CancellationToken.None);

        siblingChanged.Should().BeFalse();
        Expressions(siblingProvider).Should().ContainSingle().Which.Should().Contain("a step");
        siblingProvider.Current.StepDefinitions.Should().ContainSingle().Which
            .Implementation.SourceLocation!.SourceFile.Should().Be(siblingFile);
        Expressions(ownerProvider).Should().ContainSingle().Which.Should().Contain("a renamed step");

        ownerProvider.Dispose();
        siblingProvider.Dispose();
        owner.Dispose();
        sibling.Dispose();
    }

    [Fact]
    public async Task RemoveFileAsync_also_clears_the_file_from_a_consuming_project()
    {
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var libraryFile = Path.Combine(_root1, "Steps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(library, libraryFile, StepSource("a step"), CancellationToken.None);
        await sut.UpdateFromSourceForProjectAsync(specs, libraryFile, StepSource("a step"), CancellationToken.None);

        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>()).Returns(new[] { library });
        _scopeManager.GetAllProjects().Returns(new[] { library, specs });

        await sut.RemoveFileAsync(DocumentUri.FromFileSystemPath(libraryFile), CancellationToken.None);

        specsProvider.Current.StepDefinitions.Should().BeEmpty();
        libraryProvider.Current.StepDefinitions.Should().BeEmpty();

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task RemoveFilesFromProjectAsync_also_purges_a_consuming_project_and_returns_it()
    {
        // The membership index has already dropped the file, so no owner resolution is set up:
        // the owner is given, and the consumer is found through its registry.
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var libraryFile = Path.Combine(_root1, "Steps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(library, libraryFile, StepSource("a step"), CancellationToken.None);
        await sut.UpdateFromSourceForProjectAsync(specs, libraryFile, StepSource("a step"), CancellationToken.None);
        _scopeManager.GetAllProjects().Returns(new[] { library, specs });

        var consumers = await sut.RemoveFilesFromProjectAsync(library, new[] { libraryFile }, CancellationToken.None);

        consumers.Should().ContainSingle().Which.Should().BeSameAs(specs);
        libraryProvider.Current.StepDefinitions.Should().BeEmpty();
        specsProvider.Current.StepDefinitions.Should().BeEmpty();

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task RemoveFilesFromProjectAsync_raises_no_registry_change_and_returns_each_consumer_once()
    {
        // The caller reconciles each project once per delta, so purging several files must not
        // raise one registry change per file and project.
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var firstFile = Path.Combine(_root1, "FirstSteps.cs");
        var secondFile = Path.Combine(_root1, "SecondSteps.cs");
        var sut = CreateSut();
        foreach (var file in new[] { firstFile, secondFile })
        {
            var expression = Path.GetFileNameWithoutExtension(file);
            await sut.UpdateFromSourceForProjectAsync(library, file, StepSource(expression), CancellationToken.None);
            await sut.UpdateFromSourceForProjectAsync(specs, file, StepSource(expression), CancellationToken.None);
        }
        _scopeManager.GetAllProjects().Returns(new[] { library, specs });

        var changes = 0;
        libraryProvider.BindingRegistryChanged += (_, _) => changes++;
        specsProvider.BindingRegistryChanged += (_, _) => changes++;

        var consumers = await sut.RemoveFilesFromProjectAsync(
            library, new[] { firstFile, secondFile }, CancellationToken.None);

        changes.Should().Be(0);
        consumers.Should().ContainSingle().Which.Should().BeSameAs(specs);
        libraryProvider.Current.StepDefinitions.Should().BeEmpty();
        specsProvider.Current.StepDefinitions.Should().BeEmpty();

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task RemoveFilesFromProjectAsync_leaves_a_project_with_its_own_copy_of_the_file_untouched()
    {
        var (owner, ownerProvider) = MakeProjectWithProvider(_root1);
        var (sibling, siblingProvider) = MakeProjectWithProvider(_root2);
        var ownerFile = Path.Combine(_root1, "Steps.cs");
        var siblingFile = Path.Combine(_root2, "Steps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(owner, ownerFile, StepSource("a step"), CancellationToken.None);
        await sut.UpdateFromSourceForProjectAsync(sibling, siblingFile, StepSource("a step"), CancellationToken.None);
        _scopeManager.GetAllProjects().Returns(new[] { owner, sibling });

        var consumers = await sut.RemoveFilesFromProjectAsync(owner, new[] { ownerFile }, CancellationToken.None);

        consumers.Should().BeEmpty();
        ownerProvider.Current.StepDefinitions.Should().BeEmpty();
        siblingProvider.Current.StepDefinitions.Should().ContainSingle();

        ownerProvider.Dispose();
        siblingProvider.Dispose();
        owner.Dispose();
        sibling.Dispose();
    }

    // ── Binding files a membership delta added ────────────────────────────────

    private const string HookSource = @"
namespace Lib
{
    [Reqnroll.Binding]
    public class Hooks
    {
        [Reqnroll.BeforeScenario]
        public void Before() { }
    }
}";

    private static string WriteFile(string folder, string name, string content)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    // The membership index as it is after a delta: which files each project owns.
    private void IndexOwnership(params (LspReqnrollProject Project, string[] Files)[] ownership)
    {
        foreach (var (project, files) in ownership)
            _scopeManager.GetBindingFilePathsForProject(project).Returns(files);

        _scopeManager.GetAllProjects().Returns(ownership.Select(o => o.Project).ToArray());
        _scopeManager.GetProjectsForUri(Arg.Any<DocumentUri>()).Returns(call =>
        {
            var file = FileKey.FromPath(call.Arg<DocumentUri>().GetFileSystemPath());
            return ownership
                .Where(o => o.Files.Any(f => FileKey.FromPath(f) == file))
                .Select(o => o.Project)
                .ToArray();
        });
    }

    [Fact]
    public async Task AddFilesToProjectAsync_discovers_step_definitions_and_hooks_from_disk_without_raising_events()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var steps = WriteFile(_root1, "Steps.cs", StepSource("a step"));
        var hooks = WriteFile(_root1, "Hooks.cs", HookSource);
        IndexOwnership((owner, [steps, hooks]));
        var changed = false;
        provider.BindingRegistryChanged += (_, _) => changed = true;

        var consumers = await CreateSut().AddFilesToProjectAsync(owner, [steps, hooks], [], CancellationToken.None);

        Expressions(provider).Should().ContainSingle().Which.Should().Contain("a step");
        provider.Current.Hooks.Should().ContainSingle();
        consumers.Should().BeEmpty();
        changed.Should().BeFalse("the caller reconciles once, after all files");

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task AddFilesToProjectAsync_prefers_the_open_buffer_to_the_file_on_disk()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var steps = WriteFile(_root1, "Steps.cs", StepSource("the saved step"));
        IndexOwnership((owner, [steps]));
        _csharpFileTextCache.Update(DocumentUri.FromFileSystemPath(steps), StepSource("the unsaved step"));

        await CreateSut().AddFilesToProjectAsync(owner, [steps], [], CancellationToken.None);

        Expressions(provider).Should().ContainSingle().Which.Should().Contain("the unsaved step");

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task AddFilesToProjectAsync_skips_a_file_that_is_not_on_disk_and_continues()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var missing = Path.Combine(_root1, "NotWrittenYet.cs");
        var steps = WriteFile(_root1, "Steps.cs", StepSource("a step"));
        IndexOwnership((owner, [missing, steps]));

        await CreateSut().AddFilesToProjectAsync(owner, [missing, steps], [], CancellationToken.None);

        Expressions(provider).Should().ContainSingle();

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task AddFilesToProjectAsync_also_updates_a_project_that_consumes_another_file_of_the_library()
    {
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var existing = Path.Combine(_root1, "Existing.cs");
        var added = WriteFile(_root1, "Added.cs", StepSource("the added step"));
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(specs, existing, StepSource("an existing step", "ExistingSteps"), CancellationToken.None);
        IndexOwnership((library, [existing, added]), (specs, []));

        var consumers = await sut.AddFilesToProjectAsync(library, [added], [], CancellationToken.None);

        consumers.Should().Equal(specs);
        Expressions(specsProvider).Should().HaveCount(2).And.Contain(e => e.Contains("the added step"));
        Expressions(libraryProvider).Should().ContainSingle().Which.Should().Contain("the added step");

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task AddFilesToProjectAsync_finds_a_consumer_by_a_file_the_same_delta_removed()
    {
        // A rename of the library's only binding file: the old file is no longer in the index,
        // but its bindings are still in the consumer's registry.
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var oldFile = Path.Combine(_root1, "OldSteps.cs");
        var newFile = WriteFile(_root1, "NewSteps.cs", StepSource("a step"));
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(specs, oldFile, StepSource("a step"), CancellationToken.None);
        IndexOwnership((library, [newFile]), (specs, []));

        var consumers = await sut.AddFilesToProjectAsync(library, [newFile], [oldFile], CancellationToken.None);

        consumers.Should().Equal(specs);
        specsProvider.Current.HasAnyBindingFor(newFile).Should().BeTrue();

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }

    [Fact]
    public async Task AddFilesToProjectAsync_ignores_a_project_whose_only_common_file_is_shared_with_a_third_project()
    {
        // The unrelated project's bindings from a shared file could come from either of the file's
        // owners, so they are no evidence that it references this one.
        var (owner, ownerProvider) = MakeProjectWithProvider(_root1);
        var (unrelated, unrelatedProvider) = MakeProjectWithProvider(_root2);
        var otherOwner = DiscoveryTestSupport.MakeProject(_ideScope, Path.Combine(_root2, "Other"));
        var shared = Path.Combine(_root1, "Shared.cs");
        var added = WriteFile(_root1, "Added.cs", StepSource("the added step"));
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(unrelated, shared, StepSource("a shared step", "SharedSteps"), CancellationToken.None);
        IndexOwnership((owner, [shared, added]), (otherOwner, [shared]), (unrelated, []));

        var consumers = await sut.AddFilesToProjectAsync(owner, [added], [], CancellationToken.None);

        consumers.Should().BeEmpty();
        Expressions(unrelatedProvider).Should().ContainSingle().Which.Should().Contain("a shared step");

        ownerProvider.Dispose();
        unrelatedProvider.Dispose();
        owner.Dispose();
        otherOwner.Dispose();
        unrelated.Dispose();
    }

    [Fact]
    public async Task AddFilesToProjectAsync_does_not_treat_a_target_framework_sibling_as_a_consumer()
    {
        var (net8, net8Provider) = MakeProjectWithProvider(_root1);
        var net48 = DiscoveryTestSupport.MakeProject(_ideScope, _root1, targetFrameworkMoniker: ".NETFramework,Version=v4.8");
        var net48Provider = new ConnectorBindingRegistryProvider(net48, _logger);
        net48.Properties[typeof(ConnectorBindingRegistryProvider)] = net48Provider;
        var existing = Path.Combine(_root1, "Existing.cs");
        var added = WriteFile(_root1, "Net8Only.cs", StepSource("the added step"));
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(net48, existing, StepSource("an existing step", "ExistingSteps"), CancellationToken.None);
        IndexOwnership((net8, [existing, added]), (net48, [existing]));

        var consumers = await sut.AddFilesToProjectAsync(net8, [added], [], CancellationToken.None);

        consumers.Should().BeEmpty();
        Expressions(net48Provider).Should().ContainSingle().Which.Should().Contain("an existing step");

        net8Provider.Dispose();
        net48Provider.Dispose();
        net8.Dispose();
        net48.Dispose();
    }

    // ── Binding files changed on disk ─────────────────────────────────────────

    // Ownership as ResolveOwners reports it for files the membership index lists.
    private void IndexOwnershipWithOwners(params (LspReqnrollProject Project, string[] Files)[] ownership)
    {
        IndexOwnership(ownership);
        _scopeManager.ResolveOwners(Arg.Any<DocumentUri>())
            .Returns(call => _scopeManager.GetProjectsForUri(call.Arg<DocumentUri>()));
    }

    private static List<bool> RecordChanges(ConnectorBindingRegistryProvider provider)
    {
        var changes = new List<bool>();
        provider.BindingRegistryChanged += (_, isFullReplacement) => changes.Add(isFullReplacement);
        return changes;
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_replaces_the_bindings_and_announces_each_project_once()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var steps = Path.Combine(_root1, "Steps.cs");
        var other = Path.Combine(_root1, "OtherSteps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(owner, steps, StepSource("the old step"), CancellationToken.None);
        WriteFile(_root1, "Steps.cs", StepSource("the new step"));
        WriteFile(_root1, "OtherSteps.cs", StepSource("another step", "OtherSteps"));
        IndexOwnershipWithOwners((owner, [steps, other]));
        var changes = RecordChanges(provider);

        await sut.RefreshClosedFilesAsync([steps, other, steps.ToUpperInvariant()], CancellationToken.None);

        Expressions(provider).Should().HaveCount(2)
            .And.Contain(e => e.Contains("the new step"))
            .And.Contain(e => e.Contains("another step"));
        changes.Should().Equal([false], "one patch announcement per project, however many files changed");

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_leaves_an_open_file_to_its_editor_buffer()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var steps = WriteFile(_root1, "Steps.cs", StepSource("the saved step"));
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(owner, steps, StepSource("the unsaved step"), CancellationToken.None);
        _csharpFileTextCache.Update(DocumentUri.FromFileSystemPath(steps), StepSource("the unsaved step"));
        IndexOwnershipWithOwners((owner, [steps]));
        var changes = RecordChanges(provider);

        await sut.RefreshClosedFilesAsync([steps], CancellationToken.None);

        Expressions(provider).Should().ContainSingle().Which.Should().Contain("the unsaved step");
        changes.Should().BeEmpty();

        provider.Dispose();
        owner.Dispose();
    }

    [Theory]
    [InlineData(@"obj\Debug\net8.0\Generated.cs")]
    [InlineData(@"bin\Debug\net8.0\Copied.cs")]
    [InlineData(@"Features\Calculator.feature.cs")]
    public async Task RefreshClosedFilesAsync_ignores_generated_files(string relativePath)
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var file = Path.Combine(_root1, relativePath.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, StepSource("a generated step"));
        IndexOwnershipWithOwners((owner, [file]));
        var changes = RecordChanges(provider);

        await CreateSut().RefreshClosedFilesAsync([file], CancellationToken.None);

        provider.Current.Should().BeSameAs(ProjectBindingRegistry.Invalid);
        changes.Should().BeEmpty();

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_ignores_a_file_no_project_owns()
    {
        var (project, provider) = MakeProjectWithProvider(_root1);
        var stray = WriteFile(_root1, "Excluded.cs", StepSource("an excluded step"));
        IndexOwnershipWithOwners((project, []));

        await CreateSut().RefreshClosedFilesAsync([stray], CancellationToken.None);

        provider.Current.Should().BeSameAs(ProjectBindingRegistry.Invalid);

        provider.Dispose();
        project.Dispose();
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_announces_nothing_for_files_without_bindings()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var model = WriteFile(_root1, "Model.cs", "namespace S { public class Model { } }");
        IndexOwnershipWithOwners((owner, [model]));
        var changes = RecordChanges(provider);

        await CreateSut().RefreshClosedFilesAsync([model], CancellationToken.None);

        changes.Should().BeEmpty();

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_announces_a_file_that_lost_all_its_bindings()
    {
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var steps = Path.Combine(_root1, "Steps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(owner, steps, StepSource("the old step"), CancellationToken.None);
        WriteFile(_root1, "Steps.cs", "namespace S { public class Steps { } }");
        IndexOwnershipWithOwners((owner, [steps]));
        var changes = RecordChanges(provider);

        await sut.RefreshClosedFilesAsync([steps], CancellationToken.None);

        provider.Current.StepDefinitions.Should().BeEmpty();
        changes.Should().Equal(false);

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_keeps_the_bindings_of_a_file_that_is_not_on_disk()
    {
        // A deletion has its own path; a change event overtaken by one must not touch the registry.
        var (owner, provider) = MakeProjectWithProvider(_root1);
        var steps = Path.Combine(_root1, "Steps.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(owner, steps, StepSource("a step"), CancellationToken.None);
        IndexOwnershipWithOwners((owner, [steps]));
        var changes = RecordChanges(provider);

        await sut.RefreshClosedFilesAsync([steps], CancellationToken.None);

        Expressions(provider).Should().ContainSingle();
        changes.Should().BeEmpty();

        provider.Dispose();
        owner.Dispose();
    }

    [Fact]
    public async Task RefreshClosedFilesAsync_updates_and_announces_a_consumer_of_a_library_once()
    {
        // The second file had no bindings before, so only the library's other file shows who consumes it.
        var (library, libraryProvider) = MakeProjectWithProvider(_root1);
        var (specs, specsProvider) = MakeProjectWithProvider(_root2);
        var steps = Path.Combine(_root1, "Steps.cs");
        var helper = Path.Combine(_root1, "Helper.cs");
        var sut = CreateSut();
        await sut.UpdateFromSourceForProjectAsync(specs, steps, StepSource("the old step"), CancellationToken.None);
        WriteFile(_root1, "Steps.cs", StepSource("the new step"));
        WriteFile(_root1, "Helper.cs", StepSource("a helper step", "HelperSteps"));
        IndexOwnershipWithOwners((library, [steps, helper]), (specs, []));
        var libraryChanges = RecordChanges(libraryProvider);
        var specsChanges = RecordChanges(specsProvider);

        await sut.RefreshClosedFilesAsync([steps, helper], CancellationToken.None);

        Expressions(specsProvider).Should().HaveCount(2)
            .And.Contain(e => e.Contains("the new step"))
            .And.Contain(e => e.Contains("a helper step"));
        libraryChanges.Should().Equal(false);
        specsChanges.Should().Equal(false);

        libraryProvider.Dispose();
        specsProvider.Dispose();
        library.Dispose();
        specs.Dispose();
    }
}
