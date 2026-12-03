using System.Diagnostics;
using ReqnrollConnector.AssemblyLoading;
using ReqnrollConnector.CommandLineOptions;
using ReqnrollConnector.Discovery;
using ReqnrollConnector.Logging;
using ReqnrollConnector.Utils;

namespace ReqnrollConnector;

public class Runner
{
    private readonly ILogger _log;
    readonly TelemetryContainer _telemetry;

    public enum ExecutionResult
    {
        Succeed = 0,
        ArgumentError = 3,
        GenericError = 4
    };

    public Runner(ILogger log)
    {
        _log = log;
        _telemetry = new TelemetryContainer();
        _telemetry.AddTelemetryProperty("Connector", GetType().Assembly.ToString());
        _telemetry.AddTelemetryProperty("ConnectorType", Path.GetFileName(Path.GetDirectoryName(GetType().Assembly.Location)!));
    }

    public ExecutionResult Run(string[] args, ITestAssemblyContextFactory testAssemblyContextFactory)
    {
        try
        {
            var connectorOptions = ConnectorOptions.Parse(args);
            DebugBreak(connectorOptions);
            DumpOptions(connectorOptions);

            if (connectorOptions is not DiscoveryOptions discoveryOptions)
                throw new ArgumentException($"Not supported options: {connectorOptions}");

            string resultJsonText = ExecuteDiscovery(testAssemblyContextFactory, discoveryOptions);
            var marked = JsonSerialization.MarkResult(resultJsonText);
            PrintResult(marked);
            
            return ExecutionResult.Succeed;
        }
        catch (Exception ex)
        {
            return HandleException(ex);
        }
    }

    private string ExecuteDiscovery(ITestAssemblyContextFactory testAssemblyContextFactory, DiscoveryOptions discoveryOptions)
    {
        var result = DiscoveryExecutor.Execute(discoveryOptions, testAssemblyContextFactory, _log, _telemetry);
        var serialized = JsonSerialization.SerializeObjectCamelCase(result, _log);
        return serialized;
    }

    public void DebugBreak(ConnectorOptions options)
    {
        if (options.DebugMode)
            Debugger.Launch();
    }

    /// <summary>Prefix of the log line that reports the target framework the .NET Framework test AppDomain runs with.</summary>
    public const string TestDomainTargetFrameworkLogPrefix = "Test AppDomain target framework: ";

    /// <summary>Prefix of the log line that reports the runtime version the connector runs on.</summary>
    public const string RuntimeVersionLogPrefix = "Connector runtime version: ";

    public void DumpOptions(ConnectorOptions options)
    {
        _log.Info(options.ToString());
        // The .NET connector is built for net6.0 and rolls forward to the newest installed
        // runtime, so the version it actually runs on is only known here.
        _log.Info($"{RuntimeVersionLogPrefix}{Environment.Version}");
    }

    private void PrintResult(string result)
    {
        _log.Info(result);
    }
 
    private ExecutionResult HandleException(Exception ex)
    {
        _log.Error("Unhandled connector error", ex);
        return ex is ArgumentException 
            ? ExecutionResult.ArgumentError 
            : ExecutionResult.GenericError;
    }
}