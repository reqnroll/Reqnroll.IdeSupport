@discovery
Feature: Source Location Discovery

Scenario: Discover binding source location
	Given there is a small Reqnroll project
	And the project is built
	When the binding discovery performed
	Then the discovery succeeds with several step definitions
	And the step definitions contain source file and line

Scenario: Discover binding source location from Reqnroll project with async bindings
	Given there is a small Reqnroll project with async bindings
	And the project is built
	When the binding discovery performed
	Then the discovery succeeds with several step definitions
	And the step definitions contain source file and line
