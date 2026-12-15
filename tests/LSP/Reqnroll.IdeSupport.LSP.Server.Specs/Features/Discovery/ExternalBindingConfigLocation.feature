@discovery
Feature: Where binding discovery finds the project's reqnroll.json

A project names binding assemblies it does not build in reqnroll.json's bindingAssemblies, and
binding discovery only loads them when it is given that file. The file is taken from the project
folder when it is there. A project that links a shared reqnroll.json from outside its folder and
copies it to the output directory has no such file in the project folder, so the copy beside the
built test assembly is used instead.

The fixture references ReqnrollExternalDllBindings as a DLL and ReqnrollPackagedBindings as a
package, and its built output holds a reqnroll.json naming both.

Background:
	Given the LSP server is started

Scenario: A reqnroll.json in the project folder supplies the external binding assemblies
	When the project is announced with the prebuilt external bindings fixture
	And the feature file "External.feature" is opened with
		"""
		Feature: External

		Scenario: S
			Given a step bound in an external assembly
			Given a step bound in a NuGet package
			Given a step no assembly defines
		"""
	Then the feature step "a step no assembly defines" is reported as unbound within 30 seconds
	And the feature step "a step bound in an external assembly" is reported as bound
	And the feature step "a step bound in a NuGet package" is reported as bound

Scenario: A reqnroll.json only beside the built assembly supplies the external binding assemblies
	When the project is announced with the prebuilt external bindings fixture, its reqnroll.json only beside the built assembly
	And the feature file "External.feature" is opened with
		"""
		Feature: External

		Scenario: S
			Given a step bound in an external assembly
			Given a step bound in a NuGet package
			Given a step no assembly defines
		"""
	Then the feature step "a step no assembly defines" is reported as unbound within 30 seconds
	And the feature step "a step bound in an external assembly" is reported as bound
	And the feature step "a step bound in a NuGet package" is reported as bound

Scenario: The reqnroll.json in the project folder is preferred over the one beside the built assembly
	When the project is announced with the prebuilt external bindings fixture, with a project reqnroll.json that names no binding assemblies
	And the feature file "External.feature" is opened with
		"""
		Feature: External

		Scenario: S
			Given a step bound in an external assembly
			Given a step bound in a NuGet package
			Given a step bound in the project itself
		"""
	# Before connector discovery lands no step is reported as unbound, so an external step turning
	# unbound is the signal that it has: the project's own binding is found, the external ones are not.
	Then the feature step "a step bound in an external assembly" is reported as unbound within 30 seconds
	And the feature step "a step bound in a NuGet package" is reported as unbound
	And the feature step "a step bound in the project itself" is reported as bound
