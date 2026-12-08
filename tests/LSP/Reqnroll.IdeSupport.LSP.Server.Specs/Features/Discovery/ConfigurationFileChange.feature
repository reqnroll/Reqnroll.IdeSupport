@discovery
Feature: Binding discovery after a change to reqnroll.json

reqnroll.json's bindingAssemblies decides which assemblies binding discovery reads, so a change to it
changes a project's bindings although nothing was built. The server reads the file from disk; it
learns of a change from the client, either through workspace/didChangeWatchedFiles or from the
project being announced again.

Background:
	Given the LSP server is started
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

Scenario: A change the client reports takes effect without a build
	When the binding assembly "ReqnrollExternalDllBindings" is removed from the project's reqnroll.json
	And the client reports that the project's reqnroll.json changed
	Then the feature step "a step bound in an external assembly" is reported as unbound within 30 seconds
	And the feature step "a step bound in a NuGet package" is reported as bound
	When the binding assembly "ReqnrollExternalDllBindings" is added to the project's reqnroll.json
	And the client reports that the project's reqnroll.json changed
	Then the feature step "a step bound in an external assembly" is reported as bound within 30 seconds

Scenario: A change takes effect when the project is announced again
	When the binding assembly "ReqnrollExternalDllBindings" is removed from the project's reqnroll.json
	And the external bindings project is announced again
	Then the feature step "a step bound in an external assembly" is reported as unbound within 30 seconds
	And the feature step "a step bound in a NuGet package" is reported as bound
