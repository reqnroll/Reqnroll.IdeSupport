using Reqnroll;

namespace ReqnrollPackagedBindings;

/// <summary>Bindings that reach the external-bindings fixture through a NuGet package.</summary>
[Binding]
public class PackagedSteps
{
    [Given("a step bound in a NuGet package")]
    public void GivenAStepBoundInANuGetPackage() { }

    [BeforeScenario]
    public void BeforeScenarioInNuGetPackage() { }
}
