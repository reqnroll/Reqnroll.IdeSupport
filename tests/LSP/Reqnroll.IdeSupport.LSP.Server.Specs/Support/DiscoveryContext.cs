using Reqnroll.IdeSupport.LSP.Core.Bindings;

namespace Reqnroll.IdeSupport.LSP.Server.Specs.Support;

/// <summary>Per-scenario state for the binding-discovery specs.</summary>
public sealed class DiscoveryContext
{
    public ProjectBindingRegistry? Registry { get; set; }
}
