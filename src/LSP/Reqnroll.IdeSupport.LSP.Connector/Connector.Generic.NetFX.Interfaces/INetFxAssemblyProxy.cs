namespace ReqnrollConnector.AssemblyLoading.netFXAppDomainInterfaces;

public interface INetFxAssemblyProxy
{
    string ImageRuntimeVersion { get; }
    string TargetFrameworkName { get; }
    /// <summary>The target framework the AppDomain the proxy lives in was created with (<c>AppDomainSetup.TargetFrameworkName</c>).</summary>
    string DomainTargetFrameworkName { get; }
    string TestAssemblyFullName { get; }
    string TestAssemblyLocation { get; }

    string AssemblyLocationFromAssemblyName(string assemblyName);
    void Initialize(string assemblyPath);
    object InitializeLifetimeService();
    string InvokeReqnrollBindingDiscoveryMethod(string? configFileContent);
}