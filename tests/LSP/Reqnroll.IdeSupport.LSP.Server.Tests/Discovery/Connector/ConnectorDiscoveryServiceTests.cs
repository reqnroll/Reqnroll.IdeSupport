using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Abstractions;
using Reqnroll.IdeSupport.Common;
using Reqnroll.IdeSupport.Common.Configuration.Model;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Connector.Models;
using Reqnroll.IdeSupport.LSP.Core.Bindings;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector;
using Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;
using Reqnroll.IdeSupport.LSP.Server.Telemetry;
using Reqnroll.IdeSupport.LSP.Server.Tests.Discovery;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Discovery.Connector;

public class ConnectorDiscoveryServiceTests : IDisposable
{
    private readonly IIdeSupportLogger _logger = Substitute.For<IIdeSupportLogger>();
    private readonly IOutProcConnectorFactory _factory = Substitute.For<IOutProcConnectorFactory>();
    private readonly string _projectFolder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly string _assemblyPath;

    public ConnectorDiscoveryServiceTests()
    {
        Directory.CreateDirectory(_projectFolder);
        _assemblyPath = Path.Combine(_projectFolder, "MyApp.Tests.dll");
        File.WriteAllText(_assemblyPath, "not a real assembly");
    }

    public void Dispose()
    {
        if (Directory.Exists(_projectFolder))
            Directory.Delete(_projectFolder, recursive: true);
    }

    // ── Fakes ─────────────────────────────────────────────────────────────────

    private sealed class FakeConnector : OutProcReqnrollConnector
    {
        private readonly DiscoveryResult _result;

        public FakeConnector(DiscoveryResult result)
            : base(
                new IdeSupportConfiguration(),
                Substitute.For<IIdeSupportLogger>(),
                TargetFrameworkMoniker.Create(".NETCoreApp,Version=v8.0"),
                AppContext.BaseDirectory,
                ProcessorArchitectureSetting.UseSystem,
                DiscoveryTestSupport.MinimalProjectSettings(
                    TargetFrameworkMoniker.Create(".NETCoreApp,Version=v8.0")),
                NullLspTelemetryService.Instance)
        {
            _result = result;
        }

        public override DiscoveryResult RunDiscovery(string testAssemblyPath, string configFilePath) => _result;
        protected override string GetConnectorPath(List<string> arguments) => "unused";
    }

    private IProjectScope MakeScope(string assemblyPath)
    {
        var scope = Substitute.For<IProjectScope>();
        scope.OutputAssemblyPath.Returns(assemblyPath);
        scope.ProjectName.Returns("MyApp.Tests");
        scope.ProjectFolder.Returns(_projectFolder);
        scope.TargetFrameworkMoniker.Returns(".NETCoreApp,Version=v8.0");
        scope.Properties.Returns(new ConcurrentDictionary<Type, object>());
        scope.IdeScope.FileSystem.Returns(new FileSystemForIDE());
        // A Reqnroll package reference, so the Reqnroll-project gate in ConnectorDiscoveryService lets
        // discovery through: every test below except the gate's own is about what happens after it.
        scope.PackageReferences.Returns([
            new NuGetPackageReference("Reqnroll.MsTest", new NuGetVersion("2.1.0", "2.1.0"), null)
        ]);
        return scope;
    }

    /// <summary>A project the Reqnroll-project gate must reject: no Reqnroll package reference, and no Reqnroll.dll in its output folder.</summary>
    private IProjectScope MakeNonReqnrollScope(string assemblyPath)
    {
        var scope = Substitute.For<IProjectScope>();
        scope.OutputAssemblyPath.Returns(assemblyPath);
        scope.ProjectName.Returns("MyApp.Utilities");
        scope.ProjectFolder.Returns(_projectFolder);
        scope.TargetFrameworkMoniker.Returns(".NETCoreApp,Version=v8.0");
        scope.Properties.Returns(new ConcurrentDictionary<Type, object>());
        scope.IdeScope.FileSystem.Returns(new FileSystemForIDE());
        scope.PackageReferences.Returns([
            new NuGetPackageReference("Newtonsoft.Json", new NuGetVersion("13.0.3", "13.0.3"), null)
        ]);
        return scope;
    }

    private void GivenConnectorReturns(DiscoveryResult result)
        => _factory.Create(Arg.Any<IProjectScope>()).Returns(new FakeConnector(result));

    private static DiscoveryResult SuccessfulResult() => new()
    {
        StepDefinitions =
        [
            new StepDefinition
            {
                Type           = "Given",
                Regex          = "^the first number is (.*)$",
                Method         = "MyApp.Steps.SetFirstNumber",
                ParamTypes     = "i",
                SourceLocation = "Steps.cs|10|5"
            }
        ],
        Hooks = []
    };

    private ConnectorDiscoveryService CreateSut() => new(_logger, _factory, new FileSystemForIDE());

    // ── reqnroll.json is a discovery input ────────────────────────

    private string ConfigPath => Path.Combine(_projectFolder, "reqnroll.json");

    private const string ConfigWithLibrary = """{ "bindingAssemblies": [ { "assembly": "BindingLib" } ] }""";

    /// <summary>Runs discovery once, applies <paramref name="change"/>, and returns the status of a second run.</summary>
    private ConnectorDiscoveryStatus StatusAfter(Action change)
    {
        GivenConnectorReturns(SuccessfulResult());
        var sut = CreateSut();
        var scope = MakeScope(_assemblyPath);
        var (registry, hash) = sut.RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        change();

        return sut.RunDiscovery(scope, registry, hash, CancellationToken.None).Status;
    }

    [Fact]
    public void RunDiscovery_runs_again_when_reqnroll_json_has_new_content_and_the_assembly_is_unchanged()
    {
        File.WriteAllText(ConfigPath, ConfigWithLibrary);
        var written = File.GetLastWriteTimeUtc(ConfigPath);

        var status = StatusAfter(() =>
        {
            // The same timestamp, so only the content tells the two apart.
            File.WriteAllText(ConfigPath, "{ }");
            File.SetLastWriteTimeUtc(ConfigPath, written);
        });

        status.Should().Be(ConnectorDiscoveryStatus.Discovered);
    }

    [Fact]
    public void RunDiscovery_runs_again_when_reqnroll_json_is_created()
        => StatusAfter(() => File.WriteAllText(ConfigPath, ConfigWithLibrary))
            .Should().Be(ConnectorDiscoveryStatus.Discovered);

    [Fact]
    public void RunDiscovery_runs_again_when_reqnroll_json_is_deleted()
    {
        File.WriteAllText(ConfigPath, ConfigWithLibrary);

        StatusAfter(() => File.Delete(ConfigPath)).Should().Be(ConnectorDiscoveryStatus.Discovered);
    }

    [Fact]
    public void RunDiscovery_is_unchanged_when_reqnroll_json_is_rewritten_with_the_same_content()
    {
        // A repeated change notice, or a branch switched away from and back to.
        File.WriteAllText(ConfigPath, ConfigWithLibrary);

        var status = StatusAfter(() =>
        {
            File.WriteAllText(ConfigPath, ConfigWithLibrary);
            File.SetLastWriteTimeUtc(ConfigPath, DateTime.UtcNow.AddMinutes(1));
        });

        status.Should().Be(ConnectorDiscoveryStatus.Unchanged);
    }

    // ── Connector telemetry whitelist ─────────────────────────────

    [Fact]
    public void RunDiscovery_exposes_only_whitelisted_connector_telemetry()
    {
        var result = SuccessfulResult();
        result.TelemetryProperties = new Dictionary<string, object>
        {
            ["ReqnrollVersion"] = "2.1.3-beta.4",
            ["ProjectReqnrollVersion"] = "2.1.3",
            ["ConnectorType"] = "Generic",
            ["ConnectorExitCode"] = 0,
            ["ConnectorArguments"] = "C:\\Users\\someone\\proj\\MyApp.Tests.dll",
            ["Error"] = "Could not load C:\\Users\\someone\\secret.dll",
            ["ProjectTargetFramework"] = ".NETCoreApp,Version=v8.0",
        };
        GivenConnectorReturns(result);
        var sut = CreateSut();

        sut.RunDiscovery(MakeScope(_assemblyPath), ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        sut.LastRunTelemetry.Should().Be(new ConnectorRunTelemetry("2.1", "Generic", 0));
        var sent = new Dictionary<string, object?>();
        sut.LastRunTelemetry!.AddTo(sent);
        sent.Keys.Should().BeEquivalentTo("ReqnrollVersion", "ConnectorType", "ConnectorExitCode");
        sent.Values.OfType<string>().Should().NotContain(v => v.Contains("Users") || v.Contains("secret"));
    }

    [Fact]
    public void RunDiscovery_clears_LastRunTelemetry_when_a_later_run_does_not_reach_the_connector()
    {
        var result = SuccessfulResult();
        result.TelemetryProperties = new Dictionary<string, object> { ["ConnectorType"] = "Generic" };
        GivenConnectorReturns(result);
        var sut = CreateSut();
        var scope = MakeScope(_assemblyPath);
        var (_, hash) = sut.RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);
        sut.LastRunTelemetry.Should().NotBeNull();

        sut.RunDiscovery(scope, ProjectBindingRegistry.Invalid, hash, CancellationToken.None); // hash match

        sut.LastRunTelemetry.Should().BeNull("a hash-noop run did not invoke the connector, so stale telemetry must not be re-sent");
    }

    // ── Happy path ─────────────────────────────────────────────────────────────

    [Fact]
    public void RunDiscovery_builds_registry_from_connector_result()
    {
        GivenConnectorReturns(SuccessfulResult());
        var scope = MakeScope(_assemblyPath);

        var (registry, hash) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.Should().NotBeSameAs(ProjectBindingRegistry.Invalid);
        registry.StepDefinitions.Should().HaveCount(1);
        hash.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void RunDiscovery_imports_the_runtimes_one_entry_per_scope_as_one_binding_per_attribute()
    {
        // Reqnroll registers one binding per scope, so one attribute with two [Scope]s (or a hook with
        // two tags) arrives as several otherwise identical DTOs. The registry
        // holds one binding whose scope is the alternatives, the same shape Roslyn discovery produces.
        StepDefinition Step(StepScope scope) => new()
        {
            Type = "Given", Regex = "^pay$", Method = "MyApp.Steps.Pay", SourceLocation = "Steps.cs|10|5", Scope = scope
        };
        Hook HookFor(string tag) => new()
        {
            Type = "BeforeScenario", Method = "MyApp.Steps.Setup", SourceLocation = "Steps.cs|20|5", Scope = new StepScope { Tag = tag }
        };
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions = [Step(new StepScope { Tag = "@web" }), Step(new StepScope { FeatureTitle = "Checkout" })],
            Hooks = [HookFor("@web"), HookFor("@smoke")]
        });

        var (registry, _) = CreateSut().RunDiscovery(
            MakeScope(_assemblyPath), ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        var step = registry.StepDefinitions.Should().ContainSingle().Subject;
        step.Scope!.Alternatives.Should().HaveCount(2);
        step.Scope.ToString().Should().Be("(@web) or (Feature='Checkout')");
        var hook = registry.Hooks.Should().ContainSingle().Subject;
        hook.Scope!.Alternatives.Should().BeNull("tag-only scopes fold into one expression");
        hook.Scope.Tag!.Evaluate(new[] { "@smoke" }).Should().BeTrue();
        hook.Scope.Tag.Evaluate(new[] { "@web" }).Should().BeTrue();
        hook.Scope.Tag.Evaluate(new[] { "@other" }).Should().BeFalse();
    }

    [Fact]
    public void RunDiscovery_invokes_the_factory_to_create_a_connector()
    {
        GivenConnectorReturns(SuccessfulResult());
        var scope = MakeScope(_assemblyPath);

        CreateSut().RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        _factory.Received(1).Create(scope);
    }

    // ── Connector PID correlation ─────────────────────────────────

    [Fact]
    public void RunDiscovery_includes_the_connector_pid_in_the_completion_log_line_when_known()
    {
        var result = SuccessfulResult();
        result.ConnectorProcessId = 12345;
        GivenConnectorReturns(result);
        var scope = MakeScope(_assemblyPath);

        CreateSut().RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        _logger.Received(1).Log(Arg.Is<LogMessage>(m =>
            m.Message.Contains("Discovery complete") && m.Message.Contains("connector pid=12345")));
    }

    [Fact]
    public void RunDiscovery_omits_the_pid_suffix_when_connector_process_id_is_unknown()
    {
        var result = SuccessfulResult();
        result.ConnectorProcessId = null;
        GivenConnectorReturns(result);
        var scope = MakeScope(_assemblyPath);

        CreateSut().RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        _logger.Received(1).Log(Arg.Is<LogMessage>(m =>
            m.Message.Contains("Discovery complete") && !m.Message.Contains("connector pid=")));
    }

    [Fact]
    public void RunDiscovery_includes_the_connector_pid_in_the_failure_log_line_when_known()
    {
        var result = new DiscoveryResult { ErrorMessage = "boom", ConnectorProcessId = 999 };
        GivenConnectorReturns(result);
        var scope = MakeScope(_assemblyPath);

        CreateSut().RunDiscovery(scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        _logger.Received(1).Log(Arg.Is<LogMessage>(m =>
            m.Message.Contains("Discovery failed") && m.Message.Contains("connector pid=999")));
    }

    // ── Hash guard ──────────────────────────────────────────────────────────────

    [Fact]
    public void RunDiscovery_skips_connector_when_hash_unchanged()
    {
        GivenConnectorReturns(SuccessfulResult());
        var scope = MakeScope(_assemblyPath);
        var sut = CreateSut();

        // First run computes the current hash.
        var (firstRegistry, hash) = sut.RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        _factory.ClearReceivedCalls();

        // Second run with the same hash must short-circuit and return the prior registry.
        var (secondRegistry, secondHash) = sut.RunDiscovery(
            scope, firstRegistry, hash, CancellationToken.None);

        secondRegistry.Should().BeSameAs(firstRegistry);
        secondHash.Should().Be(hash);
        _factory.DidNotReceive().Create(Arg.Any<IProjectScope>());
    }

    // ── Reqnroll-project gate ───────────────────────────────────────

    [Fact]
    public void RunDiscovery_does_not_run_the_connector_for_a_non_reqnroll_test_project()
    {
        GivenConnectorReturns(SuccessfulResult());
        var scope = MakeNonReqnrollScope(_assemblyPath);
        var lastGood = SuccessfulRegistry();

        var (registry, hash) = CreateSut().RunDiscovery(
            scope, lastGood, lastHash: "prev", CancellationToken.None);

        registry.Should().BeSameAs(lastGood);
        hash.Should().Be("prev");
        _factory.DidNotReceive().Create(Arg.Any<IProjectScope>());
    }

    [Fact]
    public void RunDiscovery_runs_for_a_project_whose_output_folder_contains_the_reqnroll_runtime()
    {
        // The Rider case: its projectLoaded payload carries no package references at all, so the
        // gate has to fall back to the runtime assembly sitting next to the output assembly.
        File.WriteAllText(Path.Combine(_projectFolder, "Reqnroll.dll"), "not a real assembly");
        GivenConnectorReturns(SuccessfulResult());
        var scope = MakeNonReqnrollScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().HaveCount(1);
        _factory.Received(1).Create(scope);
    }

    [Fact]
    public void RunDiscovery_logs_the_non_reqnroll_skip_only_once_per_project()
    {
        var scope = MakeNonReqnrollScope(_assemblyPath);
        var sut = CreateSut();

        sut.RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);
        sut.RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        _logger.Received(1).Log(Arg.Is<LogMessage>(m =>
            m.Level == TraceLevel.Info && m.Message.Contains("Not a Reqnroll test project")));
    }

    // ── Resilience ───────────────────────────────────────────────────────────────

    [Fact]
    public void RunDiscovery_returns_last_good_when_output_assembly_path_is_empty()
    {
        var scope = MakeScope(string.Empty);
        var lastGood = SuccessfulRegistry();

        var (registry, hash) = CreateSut().RunDiscovery(
            scope, lastGood, lastHash: "prev", CancellationToken.None);

        registry.Should().BeSameAs(lastGood);
        hash.Should().Be("prev");
        _factory.DidNotReceive().Create(Arg.Any<IProjectScope>());
    }

    [Fact]
    public void RunDiscovery_returns_last_good_when_output_assembly_missing_on_disk()
    {
        var scope = MakeScope(Path.Combine(_projectFolder, "does-not-exist.dll"));
        var lastGood = SuccessfulRegistry();

        var (registry, hash) = CreateSut().RunDiscovery(
            scope, lastGood, lastHash: "prev", CancellationToken.None);

        registry.Should().BeSameAs(lastGood);
        hash.Should().Be("prev");
        _factory.DidNotReceive().Create(Arg.Any<IProjectScope>());
    }

    [Fact]
    public void RunDiscovery_returns_last_good_when_connector_reports_failure()
    {
        GivenConnectorReturns(new DiscoveryResult { ErrorMessage = "boom" });
        var scope = MakeScope(_assemblyPath);
        var lastGood = SuccessfulRegistry();

        var (registry, hash) = CreateSut().RunDiscovery(
            scope, lastGood, lastHash: "prev", CancellationToken.None);

        registry.Should().BeSameAs(lastGood);
        hash.Should().Be("prev");
    }

    [Fact]
    public void RunDiscovery_returns_last_good_when_connector_throws()
    {
        _factory.Create(Arg.Any<IProjectScope>()).Returns(new ThrowingConnector());
        var scope = MakeScope(_assemblyPath);
        var lastGood = SuccessfulRegistry();

        var (registry, hash) = CreateSut().RunDiscovery(
            scope, lastGood, lastHash: "prev", CancellationToken.None);

        registry.Should().BeSameAs(lastGood);
        hash.Should().Be("prev");
    }

    // ── Outcome status ───────────────────────────────────────────────
    // Every path but a real discovery returns the caller's lastGood/lastHash, so the status is the
    // only thing that tells an unchanged assembly apart from a failed or skipped run.

    [Fact]
    public void RunDiscovery_reports_Discovered_for_a_successful_run()
    {
        GivenConnectorReturns(SuccessfulResult());

        CreateSut().RunDiscovery(MakeScope(_assemblyPath), ProjectBindingRegistry.Invalid, "prev", CancellationToken.None)
            .Status.Should().Be(ConnectorDiscoveryStatus.Discovered);
    }

    [Fact]
    public void RunDiscovery_reports_Unchanged_for_a_hash_match()
    {
        GivenConnectorReturns(SuccessfulResult());
        var scope = MakeScope(_assemblyPath);
        var sut = CreateSut();
        var first = sut.RunDiscovery(scope, ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);

        sut.RunDiscovery(scope, first.Registry, first.Hash, CancellationToken.None)
            .Should().Be(ConnectorDiscoveryOutcome.Unchanged(first.Registry, first.Hash));
    }

    [Fact]
    public void RunDiscovery_reports_Failed_when_the_connector_reports_failure()
    {
        GivenConnectorReturns(new DiscoveryResult { ErrorMessage = "boom" });
        var lastGood = SuccessfulRegistry();

        CreateSut().RunDiscovery(MakeScope(_assemblyPath), lastGood, "prev", CancellationToken.None)
            .Should().Be(ConnectorDiscoveryOutcome.Failed(lastGood, "prev", "boom"));
    }

    [Fact]
    public void RunDiscovery_reports_Failed_when_the_connector_throws()
    {
        _factory.Create(Arg.Any<IProjectScope>()).Returns(new ThrowingConnector());
        var lastGood = SuccessfulRegistry();

        CreateSut().RunDiscovery(MakeScope(_assemblyPath), lastGood, "prev", CancellationToken.None)
            .Should().Be(ConnectorDiscoveryOutcome.Failed(lastGood, "prev", "connector blew up"));
    }

    [Fact]
    public void RunDiscovery_reports_Skipped_when_output_assembly_path_is_empty()
    {
        var lastGood = SuccessfulRegistry();

        CreateSut().RunDiscovery(MakeScope(string.Empty), lastGood, "prev", CancellationToken.None)
            .Should().Be(ConnectorDiscoveryOutcome.Skipped(lastGood, "prev"));
    }

    [Fact]
    public void RunDiscovery_reports_Skipped_when_output_assembly_missing_on_disk()
    {
        var lastGood = SuccessfulRegistry();

        CreateSut().RunDiscovery(
                MakeScope(Path.Combine(_projectFolder, "does-not-exist.dll")), lastGood, "prev", CancellationToken.None)
            .Should().Be(ConnectorDiscoveryOutcome.Skipped(lastGood, "prev"));
    }

    [Fact]
    public void RunDiscovery_reports_NotReqnrollProject_for_a_non_reqnroll_test_project()
    {
        var lastGood = SuccessfulRegistry();

        CreateSut().RunDiscovery(MakeNonReqnrollScope(_assemblyPath), lastGood, "prev", CancellationToken.None)
            .Should().Be(ConnectorDiscoveryOutcome.NotReqnrollProject(lastGood, "prev"));
    }

    private sealed class ThrowingConnector : OutProcReqnrollConnector
    {
        public ThrowingConnector()
            : base(
                new IdeSupportConfiguration(),
                Substitute.For<IIdeSupportLogger>(),
                TargetFrameworkMoniker.Create(".NETCoreApp,Version=v8.0"),
                AppContext.BaseDirectory,
                ProcessorArchitectureSetting.UseSystem,
                DiscoveryTestSupport.MinimalProjectSettings(
                    TargetFrameworkMoniker.Create(".NETCoreApp,Version=v8.0")),
                NullLspTelemetryService.Instance)
        {
        }

        public override DiscoveryResult RunDiscovery(string testAssemblyPath, string configFilePath)
            => throw new InvalidOperationException("connector blew up");

        protected override string GetConnectorPath(List<string> arguments) => "unused";
    }

    private ProjectBindingRegistry SuccessfulRegistry()
        => CreateSutWith(SuccessfulResult());

    private ProjectBindingRegistry CreateSutWith(DiscoveryResult result)
    {
        var localFactory = Substitute.For<IOutProcConnectorFactory>();
        localFactory.Create(Arg.Any<IProjectScope>()).Returns(new FakeConnector(result));
        var service = new ConnectorDiscoveryService(_logger, localFactory, new FileSystemForIDE());
        var (registry, _) = service.RunDiscovery(
            MakeScope(_assemblyPath), ProjectBindingRegistry.Invalid, string.Empty, CancellationToken.None);
        return registry;
    }

    // ── AttributeSourceLine backfill ─────────────────────────────

    private string WriteStepsFile(string content)
    {
        var path = Path.Combine(_projectFolder, "Steps.cs");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void RunDiscovery_backfills_attribute_source_line_from_source_file()
    {
        var stepsFile = WriteStepsFile("""
            public class Steps
            {
                [Given("the first number is (.*)")]
                public void SetFirstNumber(int number) { }
            }
            """);
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the first number is (.*)$",
                    Method         = "SetFirstNumber",
                    ParamTypes     = "i",
                    SourceLocation = $"{stepsFile}|3|5"
                }
            ],
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().ContainSingle()
            .Which.AttributeSourceLine.Should().Be(3);
    }

    [Fact]
    public void RunDiscovery_resolves_source_file_via_index_reference()
    {
        var stepsFile = WriteStepsFile("""
            public class Steps
            {
                [Given("the first number is (.*)")]
                public void SetFirstNumber(int number) { }
            }
            """);
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the first number is (.*)$",
                    Method         = "SetFirstNumber",
                    ParamTypes     = "i",
                    SourceLocation = "#1|3|5"
                }
            ],
            SourceFiles = new Dictionary<string, string> { ["1"] = stepsFile },
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().ContainSingle()
            .Which.AttributeSourceLine.Should().Be(3);
    }

    [Fact]
    public void RunDiscovery_parses_a_source_file_once_however_its_path_is_spelled()
    {
        var stepsFile = WriteStepsFile("""
            public class Steps
            {
                [Given("first")]
                public void First() { }

                [Given("second")]
                public void Second() { }
            }
            """);
        // The same file under a second spelling: a "." segment, and on Windows a different case.
        var sameFileOtherSpelling = Path.Combine(
            _projectFolder, ".", OperatingSystem.IsWindows() ? "STEPS.CS" : "Steps.cs");
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition { Type = "Given", Regex = "^first$", Method = "First", SourceLocation = $"{stepsFile}|4|5" },
                new StepDefinition { Type = "Given", Regex = "^second$", Method = "Second", SourceLocation = $"{sameFileOtherSpelling}|7|5" }
            ],
            Hooks = []
        });
        var realFileSystem = new FileSystemForIDE();
        var file = Substitute.ForPartsOf<FileWrapper>(new FileSystem());
        var fileSystem = Substitute.For<IFileSystemForIDE>();
        fileSystem.File.Returns(file);
        fileSystem.Directory.Returns(realFileSystem.Directory);
        fileSystem.Path.Returns(realFileSystem.Path);
        fileSystem.FileInfo.Returns(realFileSystem.FileInfo);
        fileSystem.DirectoryInfo.Returns(realFileSystem.DirectoryInfo);

        var (registry, _) = new ConnectorDiscoveryService(_logger, _factory, fileSystem).RunDiscovery(
            MakeScope(_assemblyPath), ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Select(sd => sd.AttributeSourceLine).Should().BeEquivalentTo(new int?[] { 3, 6 });
        file.Received(1).ReadAllText(Arg.Is<string>(p => p.EndsWith("Steps.cs", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void RunDiscovery_leaves_attribute_source_line_null_when_source_file_is_missing()
    {
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the first number is (.*)$",
                    Method         = "SetFirstNumber",
                    ParamTypes     = "i",
                    // Outside the project folder: a missing file *inside* it is a stale compiled binding and is
                    // dropped instead (see ConnectorDiscoveryStaleBindingTests).
                    SourceLocation = Path.Combine(Path.GetTempPath(), "no-such-folder", "does-not-exist.cs") + "|3|5"
                }
            ],
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().ContainSingle()
            .Which.AttributeSourceLine.Should().BeNull();
    }

    [Fact]
    public void RunDiscovery_resolves_the_correct_line_for_each_attribute_on_a_shared_method()
    {
        var stepsFile = WriteStepsFile("""
            public class Steps
            {
                [Given("given text")]
                [When("when text")]
                public void MyStep() { }
            }
            """);
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition { Type = "Given", Regex = "given text", Method = "MyStep", SourceLocation = $"{stepsFile}|3" },
                new StepDefinition { Type = "When", Regex = "when text", Method = "MyStep", SourceLocation = $"{stepsFile}|4" }
            ],
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().HaveCount(2);
        registry.StepDefinitions.Single(sd => sd.StepDefinitionType == ScenarioBlock.Given)
            .AttributeSourceLine.Should().Be(3);
        registry.StepDefinitions.Single(sd => sd.StepDefinitionType == ScenarioBlock.When)
            .AttributeSourceLine.Should().Be(4);
    }

    [Fact]
    public void RunDiscovery_replaces_the_PDB_derived_line_with_the_method_identifiers_own_line()
    {
        // Regression guard: the connector's own wire-format SourceLocation
        // is a PDB sequence point, which can land a line or more into the method body rather than
        // on the declaration itself -- simulated here by pointing the wire location at line 5
        // (inside the body) even though the method identifier is actually on line 4. CodeLens (and
        // anything else anchored on SourceLocation.SourceFileLine) needs the AST-precise line, not
        // the raw wire one, once ConnectorDiscoveryService's backfill has a parsed AST available.
        var stepsFile = WriteStepsFile("""
            public class Steps
            {
                [Given("the first number is (.*)")]
                public void SetFirstNumber(int number)
                {
                    var x = 1;
                }
            }
            """);
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the first number is (.*)$",
                    Method         = "SetFirstNumber",
                    ParamTypes     = "i",
                    SourceLocation = $"{stepsFile}|5|9" // PDB sequence point: inside the body.
                }
            ],
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        // "    public void SetFirstNumber(int number)" is line 4 (1-based); the method identifier
        // starts at column 17.
        var binding = registry.StepDefinitions.Should().ContainSingle().Which;
        binding.Implementation.SourceLocation!.SourceFileLine.Should().Be(4);
        binding.Implementation.SourceLocation.SourceFileColumn.Should().Be(17);
    }

    [Fact]
    public void RunDiscovery_backfill_matches_the_real_declaringType_dot_signature_wire_shape()
    {
        // DiscoveryResultTransformer.GetMethodReference (connector side) actually emits
        // "{DeclaringTypeName}.{MethodName}({ParamTypeNames})" -- e.g. "Steps.SetFirstNumber(Int32)"
        // -- not a bare method name, unlike every other fixture in this file. Regression guard
        //: passing that straight through to
        // TryGetMethodIdentifierLocation/TryGetAttributeSourceLine (which compare against the bare
        // Roslyn identifier only) made both backfills silently miss on every real
        // connector-discovered binding -- they only ever matched in tests, because every other
        // fixture here uses an already-bare Method value that never occurs in production.
        // BuildRegistry must strip the wire shape down to the bare name (BindingImporter.
        // ExtractBareMethodName) before comparing.
        var stepsFile = WriteStepsFile("""
            public class Steps
            {
                [Given("the first number is (.*)")]
                public void SetFirstNumber(int number)
                {
                    var x = 1;
                }
            }
            """);
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the first number is (.*)$",
                    Method         = "Steps.SetFirstNumber(Int32)",
                    ParamTypes     = "i",
                    SourceLocation = $"{stepsFile}|5|9" // PDB sequence point: inside the body.
                }
            ],
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        // "    public void SetFirstNumber(int number)" is line 4 (1-based); the method identifier
        // starts at column 17 -- same precise position as the bare-name fixture above, now also
        // reached from the realistic wire-format shape.
        var binding = registry.StepDefinitions.Should().ContainSingle().Which;
        binding.Implementation.SourceLocation!.SourceFileLine.Should().Be(4);
        binding.Implementation.SourceLocation.SourceFileColumn.Should().Be(17);
        binding.AttributeSourceLine.Should().Be(3);

        _logger.DidNotReceive().Log(Arg.Is<LogMessage>(m => m.Level == TraceLevel.Warning));
    }

    [Fact]
    public void ExtractBareMethodName_strips_the_declaring_type_and_parameter_list()
    {
        BindingImporter.ExtractBareMethodName("Steps.SetFirstNumber(Int32)").Should().Be("SetFirstNumber");
        BindingImporter.ExtractBareMethodName("Steps.MyStep()").Should().Be("MyStep");
        BindingImporter.ExtractBareMethodName("Outer+Inner.MyStep(Int32, String)").Should().Be("MyStep");
    }

    [Fact]
    public void ExtractBareMethodName_leaves_an_already_bare_name_unchanged()
    {
        BindingImporter.ExtractBareMethodName("SetFirstNumber").Should().Be("SetFirstNumber");
        BindingImporter.ExtractBareMethodName("").Should().Be("");
        BindingImporter.ExtractBareMethodName(null!).Should().BeNull();
    }

    [Fact]
    public void RunDiscovery_leaves_attribute_source_line_null_for_external_plugin_binding_with_no_local_source()
    {
        // Simulates a step definition contributed by a dynamically loaded / external Reqnroll
        // plugin assembly: the connector still resolves a PDB source location (via the #index
        // table), but that path is from the machine that built the plugin and does not exist on
        // this machine. Discovery as a whole must still succeed, just without the exact line.
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the plugin step$",
                    Method         = "PluginStep",
                    SourceLocation = "#1|10|5"
                }
            ],
            SourceFiles = new Dictionary<string, string> { ["1"] = @"C:\build-agent\plugin-repo\Steps.cs" },
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().ContainSingle()
            .Which.AttributeSourceLine.Should().BeNull();
    }

    [Fact]
    public void RunDiscovery_leaves_attribute_source_line_null_when_source_location_is_missing()
    {
        GivenConnectorReturns(new DiscoveryResult
        {
            StepDefinitions =
            [
                new StepDefinition
                {
                    Type           = "Given",
                    Regex          = "^the first number is (.*)$",
                    Method         = "SetFirstNumber",
                    ParamTypes     = "i",
                    SourceLocation = null
                }
            ],
            Hooks = []
        });
        var scope = MakeScope(_assemblyPath);

        var (registry, _) = CreateSut().RunDiscovery(
            scope, ProjectBindingRegistry.Invalid, lastHash: string.Empty, CancellationToken.None);

        registry.StepDefinitions.Should().ContainSingle()
            .Which.AttributeSourceLine.Should().BeNull();
    }
}
