Feature: Define Steps (F6)

The server offers a code action to generate a C# step-definition stub when the
editor is positioned on an undefined step. The action returns a WorkspaceEdit that
creates the new .cs file and inserts the skeleton, then supplies a reqnroll.defineStepsTriggered
command that clients run after applying the edit (the server reports the trigger and, for VS Code,
opens the new file).

Background:
    Given the LSP server is started

# ── Code action availability ──────────────────────────────────────────────────

Scenario: A code action is offered when the cursor is on an undefined step
    When the project is announced with output assembly "Sample.dll" for "Undefined.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Undefined.feature" is opened with
        """
        Feature: Undefined
        Scenario: S
            When this step has no binding
        """
    And code actions are requested for "Undefined.feature" at line 2
    Then a code action titled "Define missing step → new file UndefinedStepDefinitions.cs" is available

# ── Workspace edit shape ──────────────────────────────────────────────────────

Scenario: The code action workspace edit creates and populates a step definition file
    When the project is announced with output assembly "Sample.dll" for "Scaffold.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Scaffold.feature" is opened with
        """
        Feature: Scaffold
        Scenario: S
            When this step needs scaffolding
        """
    And code actions are requested for "Scaffold.feature" at line 2
    Then a code action titled "Define missing step → new file ScaffoldStepDefinitions.cs" is available
    And the code action edit creates a new C# file
    And the code action edit inserts step definition C# code

# ── Open command ──────────────────────────────────────────────────────────────

Scenario: The code action includes a defineStepsTriggered command for the new file the new file
    When the project is announced with output assembly "Sample.dll" for "Open.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Open.feature" is opened with
        """
        Feature: Open
        Scenario: S
            When this step should open the editor
        """
    And code actions are requested for "Open.feature" at line 2
    Then a code action titled "Define missing step → new file OpenStepDefinitions.cs" is available
    And the code action has a "reqnroll.defineStepsTriggered" command to open the new file

# ── Copy to clipboard ─────────────────────────────────────────────────────────

Scenario: The copy action sends the step definition to the client clipboard without editing a file
    When the project is announced with output assembly "Sample.dll" for "Copy.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Copy.feature" is opened with
        """
        Feature: Copy
        Scenario: S
            When this step is copied
        """
    And code actions are requested for "Copy.feature" at line 2
    Then a code action titled "Copy missing step definition to clipboard" is available
    When the command of the code action titled "Copy missing step definition to clipboard" is executed
    Then the client is asked to copy step definition C# code containing "public void WhenThisStepIsCopied()"
    And no applyEdit request is sent

# ── Step arguments ──────────────────────────────────────────────────────────────

Scenario: The generated step definition takes a DataTable parameter for a step with a data table
    When the project is announced with output assembly "Sample.dll" for "Table.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Table.feature" is opened with
        """
        Feature: Table
        Scenario: S
            Given the client added 2 products
                | product         | quantity |
                | Electric guitar | 1        |
        """
    And code actions are requested for "Table.feature" at line 2
    Then a code action titled "Copy missing step definition to clipboard" is available
    When the command of the code action titled "Copy missing step definition to clipboard" is executed
    Then the client is asked to copy step definition C# code containing "public void GivenTheClientAddedProducts(int p0, DataTable dataTable)"

Scenario: The generated step definition takes a multilineText parameter for a step with a doc string
    When the project is announced with output assembly "Sample.dll" for "DocString.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "DocString.feature" is opened with
        """
        Feature: DocString
        Scenario: S
            When the request body is
                ```
                {"id": 1}
                ```
        """
    And code actions are requested for "DocString.feature" at line 2
    Then a code action titled "Copy missing step definition to clipboard" is available
    When the command of the code action titled "Copy missing step definition to clipboard" is executed
    Then the client is asked to copy step definition C# code containing "public void WhenTheRequestBodyIs(string multilineText)"

# ── Multiple undefined steps ─────────────────────────────────────────────────

Scenario: A bulk action is offered when there are multiple undefined steps
    When the project is announced with output assembly "Sample.dll" for "Multi.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Multi.feature" is opened with
        """
        Feature: Multi
        Scenario: S
            When first step has no binding
            And second step has no binding
        """
    And code actions are requested for "Multi.feature" at line 2
    Then a code action titled "Define all missing steps in file → new file MultiStepDefinitions.cs" is available

# ── Append to an existing binding file ──────────────────────────────────────────

Scenario: The code action offers to append to an existing binding file that already covers this feature
    When the project is announced with output assembly "Sample.dll" for "AppendCandidate.feature"
    And the C# step definition file "CalculatorSteps.cs" is opened and saved to disk with
        """
        using Reqnroll;
        namespace Sample {
            [Binding]
            public class CalculatorSteps
            {
                [When("the first step is bound")]
                public void WhenTheFirstStepIsBound() { }
            }
        }
        """
    And the feature file "AppendCandidate.feature" is opened with
        """
        Feature: AppendCandidate
        Scenario: S
            When the first step is bound
            And this step needs scaffolding
        """
    And code actions are requested for "AppendCandidate.feature" at line 3
    Then a code action titled "Define missing step → CalculatorSteps.cs" is available
    And a code action titled "Define missing step → new file AppendCandidateStepDefinitions.cs" is available
    And the code action titled "Define missing step → CalculatorSteps.cs" appends to the existing C# file

# ── No-op when nothing to define ────────────────────────────────────────────────

Scenario: No code action is offered when all steps are already bound
    When the project is announced with output assembly "Sample.dll" for "AllBound.feature"
    And the C# step definition file "BoundSteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class BoundSteps {
            [When("this step is bound")]
            public void WhenThisStepIsBound() { }
        } }
        """
    And the feature file "AllBound.feature" is opened with
        """
        Feature: AllBound
        Scenario: S
            When this step is bound
        """
    And code actions are requested for "AllBound.feature" at line 2
    Then no code action with a title starting with "Define missing step" is available
    And no code action with a title starting with "Define all missing steps in file" is available

# ── Blank step text (issue #622) ────────────────────────────────────────────────

Scenario: No code action is offered for a step consisting of only a keyword
    When the project is announced with output assembly "Sample.dll" for "Blank.feature"
    And the C# step definition file "EmptySteps.cs" is opened with
        """
        using Reqnroll;
        namespace Sample { [Binding] public class EmptySteps { } }
        """
    And the feature file "Blank.feature" is opened with
        """
        Feature: Blank
        Scenario: S
            When
        """
    And code actions are requested for "Blank.feature" at line 2
    Then no code action with a title starting with "Define missing step" is available
