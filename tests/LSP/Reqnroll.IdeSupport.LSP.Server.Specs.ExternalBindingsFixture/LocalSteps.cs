using Reqnroll;

namespace ReqnrollExternalBindingsFixture;

/// <summary>The project's own binding, next to the ones it takes from other assemblies.</summary>
[Binding]
public class LocalSteps
{
    [Given("a step bound in the project itself")]
    public void GivenAStepBoundInTheProjectItself() { }
}
