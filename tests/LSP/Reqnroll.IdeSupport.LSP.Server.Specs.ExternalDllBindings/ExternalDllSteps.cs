using Reqnroll;

namespace ReqnrollExternalDllBindings;

/// <summary>Bindings that reach the external-bindings fixture as a referenced DLL.</summary>
[Binding]
public class ExternalDllSteps
{
    [Given("a step bound in an external assembly")]
    public void GivenAStepBoundInAnExternalAssembly() { }

    [BeforeScenario]
    public void BeforeScenarioInExternalAssembly() { }
}
