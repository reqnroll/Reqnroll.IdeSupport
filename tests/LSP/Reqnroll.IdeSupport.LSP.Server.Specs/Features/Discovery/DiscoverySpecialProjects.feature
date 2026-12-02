@discovery
Feature: Discovery - Handling special projects

Scenario: Discover Unicode bindings from Reqnroll project
	Given there is a simple Reqnroll project with unicode bindings for the latest version
	And the project is built
	When the binding discovery performed
	Then there is a step definition with Unicode regex
	And the step definitions contain source file and line
