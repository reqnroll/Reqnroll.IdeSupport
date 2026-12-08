Feature: Project files delta (membership index removal)

The reqnroll/projectFiles notification (Q17 membership index) has a "delta" variant used by
IDE glue to report incremental file adds/removes without resending the whole project's file
list. Visual Studio drives file deletion exclusively through this delta path (via
IVsTrackProjectDocumentsEvents2) -- unlike VS Code, which additionally sends
workspace/didChangeWatchedFiles.

Regression coverage for issue #94: deleting a .cs step-definition file in Visual Studio left
its bindings live in the registry (step still shown as bound) because the delta path only
updated the membership index, never the registry itself.

Scenario: An unbound step becomes bound when its binding file is added via a project files delta
	Given the file "ClearSteps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class ClearSteps
			{
				[Given("I have cleared the calculator")]
				public void GivenIHaveClearedTheCalculator() { }
			}
		}
		"""
	When the project is announced with output assembly "Sample.dll" for "Calculator.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path               | role    |
		| ClearSteps.cs      | Binding |
		| Calculator.feature | Feature |
	And the feature file "Calculator.feature" is opened with
		"""
		Feature: Calculator

		Scenario: Add
			Given I have cleared the calculator
			When I press add
		"""
	# The project is not built, so its bindings come from the source files in its membership. Waiting
	# for the undefined step means that discovery has run, so it cannot be what finds Steps.cs below.
	Then the feature step "I press add" is reported as unbound
	When the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the project files delta adds files for "Sample.csproj" with
		| path     | role    |
		| Steps.cs | Binding |
	Then the feature step "I press add" is reported as bound

Scenario: A bound step becomes unbound when its binding file is removed via a project files delta
	Given the LSP server is started
	When the project is announced with output assembly "Sample.dll" for "Calculator.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path              | role    |
		| Steps.cs          | Binding |
		| Calculator.feature | Feature |
	And the C# step definition file "Steps.cs" is opened with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the feature file "Calculator.feature" is opened with
		"""
		Feature: Calculator

		Scenario: Add
			When I press add
		"""
	Then the feature step "I press add" is reported as bound
	When the project files delta removes files for "Sample.csproj" with
		| path     | role    |
		| Steps.cs | Binding |
	Then the feature step "I press add" is reported as unbound

Scenario: Removing a feature file via a project files delta does not disturb other bindings
	Given the LSP server is started
	When the project is announced with output assembly "Sample.dll" for "Calculator.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path              | role    |
		| Steps.cs          | Binding |
		| Calculator.feature | Feature |
		| Extra.feature      | Feature |
	And the C# step definition file "Steps.cs" is opened with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the feature file "Calculator.feature" is opened with
		"""
		Feature: Calculator

		Scenario: Add
			When I press add
		"""
	Then the feature step "I press add" is reported as bound
	When the project files delta removes files for "Sample.csproj" with
		| path         | role    |
		| Extra.feature | Feature |
	Then the feature step "I press add" is reported as bound

# ── Feature files that leave the project ────────────────────────────────────────
#
# A deleted feature file must stop counting as a user of the step definitions it matched, however
# the client reports the deletion, and count again when it comes back. Neither feature file is
# opened: the usages come from the scan of the project's closed files.

Scenario: A feature file removed via a project files delta stops counting as a step usage
	Given the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press add
		"""
	When the project is announced with output assembly "Sample.dll" for "Loyalty.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path            | role    |
		| Steps.cs        | Binding |
		| Loyalty.feature | Feature |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 1 usage
	When the file "Loyalty.feature" is deleted from disk
	And the project files delta removes files for "Sample.csproj" with
		| path            | role    |
		| Loyalty.feature | Feature |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 0 usages
	When the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press add
		"""
	And the project files delta adds files for "Sample.csproj" with
		| path            | role    |
		| Loyalty.feature | Feature |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 1 usage

Scenario: A feature file missing from a new project files baseline stops counting as a step usage
	Given the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press add
		"""
	When the project is announced with output assembly "Sample.dll" for "Loyalty.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path            | role    |
		| Steps.cs        | Binding |
		| Loyalty.feature | Feature |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 1 usage
	When the file "Loyalty.feature" is deleted from disk
	And the project files baseline is announced for "Sample.csproj" with
		| path     | role    |
		| Steps.cs | Binding |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 0 usages

Scenario: A feature file reported as deleted by the client's file watcher stops counting as a step usage
	Given the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press add
		"""
	When the project is announced with output assembly "Sample.dll" for "Loyalty.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path            | role    |
		| Steps.cs        | Binding |
		| Loyalty.feature | Feature |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 1 usage
	When the file "Loyalty.feature" is deleted from disk
	And the client reports the file "Loyalty.feature" as deleted
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 0 usages
	When the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press add
		"""
	And the client reports the file "Loyalty.feature" as created
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 1 usage

# A closed feature file changed on disk (a branch switch, another editor) must be matched again.
Scenario: A closed feature file reported as changed by the client's file watcher is matched again
	Given the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	And the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press add
		"""
	When the project is announced with output assembly "Sample.dll" for "Loyalty.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path            | role    |
		| Steps.cs        | Binding |
		| Loyalty.feature | Feature |
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 1 usage
	When the file "Loyalty.feature" exists on disk with
		"""
		Feature: Loyalty

		Scenario: Add
			When I press subtract
		"""
	And the client reports the file "Loyalty.feature" as changed
	Then the step binding at line 6 column 0 in "Steps.cs" comes to have 0 usages

Scenario: A binding file removed and later restored with other content is discovered again
	Given the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press add")]
				public void WhenIPressAdd() { }
			}
		}
		"""
	When the project is announced with output assembly "Sample.dll" for "Calculator.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path               | role    |
		| Steps.cs           | Binding |
		| Calculator.feature | Feature |
	And the feature file "Calculator.feature" is opened with
		"""
		Feature: Calculator

		Scenario: Add
			When I press add
			When I press multiply
		"""
	Then the feature step "I press multiply" is reported as unbound
	And the feature step "I press add" is reported as bound
	When the project files delta removes files for "Sample.csproj" with
		| path     | role    |
		| Steps.cs | Binding |
	Then the feature step "I press add" is reported as unbound
	When the file "Steps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class Steps
			{
				[When("I press multiply")]
				public void WhenIPressMultiply() { }
			}
		}
		"""
	And the project files delta adds files for "Sample.csproj" with
		| path     | role    |
		| Steps.cs | Binding |
	Then the feature step "I press multiply" is reported as bound
