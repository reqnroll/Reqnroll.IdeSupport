using Reqnroll.IdeSupport.LSP.Core.Bindings;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.Support;

/// <summary>Per-scenario state for the binding-discovery specs.</summary>
public sealed class DiscoveryContext
{
    /// <summary>Which of the bindings fixture's builds discovery runs against.</summary>
    public string TargetFramework { get; set; } = FixtureDiscovery.DefaultTargetFramework;

    public ProjectBindingRegistry? Registry { get; set; }
}
