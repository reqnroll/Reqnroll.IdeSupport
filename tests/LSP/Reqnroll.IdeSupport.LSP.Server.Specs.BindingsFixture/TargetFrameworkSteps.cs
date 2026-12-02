using Reqnroll;

namespace ReqnrollBindingsFixture;

/// <summary>
/// A step definition that each target framework's build defines differently, so a spec can tell
/// which of the fixture's outputs discovery actually loaded.
/// </summary>
[Binding]
public class TargetFrameworkSteps
{
#if NETFRAMEWORK
    [Given("a step only the net481 build defines")]
#elif NET10_0
    [Given("a step only the net10.0 build defines")]
#elif NET8_0
    [Given("a step only the net8.0 build defines")]
#endif
    public void GivenAStepOnlyThisBuildDefines() { }
}
