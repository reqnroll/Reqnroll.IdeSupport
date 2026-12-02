@discovery
Feature: Navigation to bindings in external binding assemblies

A project can take bindings from assemblies it does not build, by naming them in reqnroll.json's
bindingAssemblies. Two ways of referencing such an assembly are supported for navigation: a DLL
referenced by path, and a NuGet package. Neither usually brings a PDB, so binding discovery finds no
source location for their bindings. The server then reports each binding's method identity
(assembly identity plus documentation-comment ID), which a client such as Visual Studio uses to open
the method through its own symbol navigation.

The fixture references ReqnrollExternalDllBindings as a DLL and ReqnrollPackagedBindings as a
package, both built without a PDB.

Background:
	Given the LSP server is started
	When the project is announced with the prebuilt external bindings fixture
	And the feature file "External.feature" is opened with
		"""
		Feature: External

		Scenario: S
			Given a step bound in an external assembly
			Given a step bound in a NuGet package
			Given a step bound in the project itself
			Given a step no assembly defines
		"""
	# The unbound step is the signal that connector discovery has landed: before it, no step is
	# reported as undefined, so a "bound" check alone would pass at once.
	Then the feature step "a step no assembly defines" is reported as unbound within 30 seconds
	And the feature step "a step bound in an external assembly" is reported as bound
	And the feature step "a step bound in a NuGet package" is reported as bound

Scenario: A step bound in a DLL referenced by path is identified for navigation
	When step definitions are requested at line 3 column 10 in "External.feature"
	Then the only step definition result has no local source and is identified as "M:ReqnrollExternalDllBindings.ExternalDllSteps.GivenAStepBoundInAnExternalAssembly" in the "ReqnrollExternalDllBindings" assembly

Scenario: A step bound in a NuGet package is identified for navigation
	When step definitions are requested at line 4 column 10 in "External.feature"
	Then the only step definition result has no local source and is identified as "M:ReqnrollPackagedBindings.PackagedSteps.GivenAStepBoundInANuGetPackage" in the "ReqnrollPackagedBindings" assembly

Scenario: Hooks in external binding assemblies are identified for navigation
	When go to hooks, including hooks with no local source, is requested at line 2 column 2 in "External.feature"
	Then the hook results include a hook with no local source identified as "M:ReqnrollExternalDllBindings.ExternalDllSteps.BeforeScenarioInExternalAssembly" in the "ReqnrollExternalDllBindings" assembly
	And the hook results include a hook with no local source identified as "M:ReqnrollPackagedBindings.PackagedSteps.BeforeScenarioInNuGetPackage" in the "ReqnrollPackagedBindings" assembly
