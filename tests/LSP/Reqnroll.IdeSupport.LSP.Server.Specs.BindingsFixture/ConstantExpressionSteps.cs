using Reqnroll;

namespace ReqnrollBindingsFixture;

/// <summary>
/// Texts the bindings below refer to by constant. Source-level discovery cannot evaluate a
/// constant, so only the compiled assembly (the connector) knows these values.
/// </summary>
public static class StepTexts
{
    public const string Multiply = "I multiply the entered numbers";
}

/// <summary>
/// A binding whose expression is a constant rather than a string literal. The method name is
/// chosen so that deriving the matching text from it ("I press multiply") gives a different step
/// than the constant's value does.
/// </summary>
[Binding]
public class ConstantExpressionSteps
{
    [When(StepTexts.Multiply)]
    public void WhenIPressMultiply() { }
}
