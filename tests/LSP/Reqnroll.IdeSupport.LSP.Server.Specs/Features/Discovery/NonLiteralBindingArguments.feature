@discovery
Feature: Binding attributes with non-literal arguments

Source-level discovery reads a .cs file without compiling it, so it cannot evaluate an attribute
argument that is not a string literal (a constant, nameof, a concatenation, an interpolated
string). Such a binding links no step until its value is known, instead of matching steps that
resemble its method name. The "undefined step" diagnostic is not suppressed for it: a step
that is really undefined stays visible, at the cost of a step bound through a constant showing
as undefined until the project is built.

After a build the connector reports the compiled value. Editing the .cs file re-parses it, and
the binding keeps the compiled value while its location comes from the fresh parse.

Scenario: A constant step expression does not match by method name before a build
	Given the LSP server is started
	When the project is announced with output assembly "Sample.dll" for "Multiply.feature"
	And the C# step definition file "ConstantExpressionSteps.cs" is opened with
		"""
		using Reqnroll;
		namespace Sample
		{
			public static class StepTexts
			{
				public const string Multiply = "I multiply the entered numbers";
			}

			[Binding]
			public class ConstantExpressionSteps
			{
				[When(StepTexts.Multiply)]
				public void WhenIPressMultiply() { }

				[When("I press divide")]
				public void WhenIPressDivide() { }
			}
		}
		"""
	And the feature file "Multiply.feature" is opened with
		"""
		Feature: Multiply

		Scenario: S
			When I press divide
			When I press multiply
			When I multiply the entered numbers
		"""
	Then the feature step "I press divide" is reported as bound
	And the feature step "I press multiply" is reported as unbound
	And the feature step "I multiply the entered numbers" is reported as unbound

Scenario: A constant step expression keeps its compiled value when the file is edited
	Given the LSP server is started
	When the project is announced with the prebuilt bindings fixture
	And the feature file "Multiply.feature" is opened with
		"""
		Feature: Multiply

		Scenario: S
			When I multiply the entered numbers
			When I press divide
		"""
	Then the feature step "I press divide" is reported as unbound within 30 seconds
	And the feature step "I multiply the entered numbers" is reported as bound
	When the C# step definition file "ConstantExpressionSteps.cs" is opened with
		"""
		using Reqnroll;
		namespace ReqnrollBindingsFixture
		{
			public static class StepTexts
			{
				public const string Multiply = "I multiply the entered numbers";
			}

			[Binding]
			public class ConstantExpressionSteps
			{
				[When(StepTexts.Multiply)]
				public void WhenIPressMultiply() { }
			}
		}
		"""
	And the C# step definition file "ConstantExpressionSteps.cs" is changed to
		"""
		using Reqnroll;
		namespace ReqnrollBindingsFixture
		{
			public static class StepTexts
			{
				public const string Multiply = "I multiply the entered numbers";
			}

			[Binding]
			public class ConstantExpressionSteps
			{
				[When(StepTexts.Multiply)]
				public void WhenIPressMultiply() { }

				[When("I press divide")]
				public void WhenIPressDivide() { }
			}
		}
		"""
	# "I press divide" exists only in the edited text, so once it is bound the edit has been applied.
	Then the feature step "I press divide" is reported as bound
	And the feature step "I multiply the entered numbers" is reported as bound
	And no "reqnroll.binding" diagnostic is published for "Multiply.feature"
