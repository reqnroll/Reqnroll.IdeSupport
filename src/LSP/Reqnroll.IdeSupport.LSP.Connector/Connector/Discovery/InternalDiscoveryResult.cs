namespace ReqnrollConnector.Discovery;

/// <summary>
/// The bindings one discovery run found, before they are copied into the wire-format result.
/// A class, not a record: it holds arrays and dictionaries, which a record would compare by reference.
/// </summary>
public sealed class InternalDiscoveryResult
{
    public InternalDiscoveryResult(
        Reqnroll.IdeSupport.LSP.Connector.Models.StepDefinition[] stepDefinitions,
        Reqnroll.IdeSupport.LSP.Connector.Models.Hook[] hooks,
        IDictionary<string, string> sourceFiles,
        IDictionary<string, string> typeNames,
        string[] genericBindingErrors,
        string[] typeLoadErrors)
    {
        StepDefinitions = stepDefinitions;
        Hooks = hooks;
        SourceFiles = sourceFiles;
        TypeNames = typeNames;
        GenericBindingErrors = genericBindingErrors;
        TypeLoadErrors = typeLoadErrors;
    }

    public Reqnroll.IdeSupport.LSP.Connector.Models.StepDefinition[] StepDefinitions { get; }

    public Reqnroll.IdeSupport.LSP.Connector.Models.Hook[] Hooks { get; }

    public IDictionary<string, string> SourceFiles { get; }

    public IDictionary<string, string> TypeNames { get; }

    public string[] GenericBindingErrors { get; }

    public string[] TypeLoadErrors { get; }
}
