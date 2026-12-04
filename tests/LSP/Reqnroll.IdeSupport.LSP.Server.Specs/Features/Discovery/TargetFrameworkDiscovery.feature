@discovery
Feature: Discovery across target frameworks

The server picks the connector from the project's target framework: every .NET Framework project
gets the single net462 .NET Framework connector, which runs on the installed 4.x and gives the test
AppDomain the project's own target framework, and every modern .NET project gets the single .NET
connector, which rolls forward to the project's runtime. The bindings fixture is built for
net481, net8.0 and net10.0, and each build defines one step the others do not, so a scenario can
tell which output discovery actually loaded.

Scenario Outline: Discover bindings from a project targeting <framework>
	Given there is a simple Reqnroll project targeting <framework>
	When the binding discovery performed
	Then the discovery succeeds with several step definitions
	And the step definitions contain source file and line
	And there is a step definition matching "a step only the <framework> build defines"
Examples:
	| framework |
	| net481    |
	| net8.0    |
	| net10.0   |

# A multi-targeted project is discovered against the one target framework the IDE announces for
# it, as the legacy Visual Studio extension did. The IDE announces the same project file again when
# that choice changes, and the server then discovers against the newly announced output.
# Each wait is on the other framework's step becoming unbound: until discovery lands no step is
# reported as undefined, so "is reported as bound" alone passes before discovery has run.
Scenario: A multi-targeted project is discovered against the target framework the IDE announces
	Given the LSP server is started
	When the project is announced with the prebuilt bindings fixture's net481 output
	And the feature file "Tfm.feature" is opened with
		"""
		Feature: Tfm

		Scenario: S
			Given a step only the net481 build defines
			Given a step only the net10.0 build defines
		"""
	Then the feature step "a step only the net10.0 build defines" is reported as unbound within 60 seconds
	And the feature step "a step only the net481 build defines" is reported as bound
	When the project is announced with the prebuilt bindings fixture's net10.0 output
	Then the feature step "a step only the net481 build defines" is reported as unbound within 60 seconds
	And the feature step "a step only the net10.0 build defines" is reported as bound
