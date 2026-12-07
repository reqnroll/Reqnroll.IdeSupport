@discovery
Feature: Binding discovery after C# files change on disk

A branch switch or a pull rewrites step definition files that are not open in the editor. The server does not
watch files itself: the client reports them through workspace/didChangeWatchedFiles, and the server re-reads them
from source, without a build. A file that is open stays as its editor buffer has it.

Background:
	Given the file "PriceSteps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class PriceSteps
			{
				[Given("the price is shown")]
				public void GivenThePriceIsShown() { }
			}
		}
		"""
	And the file "StockSteps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class StockSteps
			{
				[Given("the stock is counted")]
				public void GivenTheStockIsCounted() { }
			}
		}
		"""
	When the project is announced with output assembly "Sample.dll" for "Shop.feature"
	And the project files baseline is announced for "Sample.csproj" with
		| path          | role    |
		| PriceSteps.cs | Binding |
		| StockSteps.cs | Binding |
		| Shop.feature  | Feature |
	And the feature file "Shop.feature" is opened with
		"""
		Feature: Shop

		Scenario: S
			Given the price is shown
			Given the discount is shown
			Given the stock is counted
			Given the shelves are counted
		"""
	Then the feature step "the discount is shown" is reported as unbound
	And the feature step "the price is shown" is reported as bound

Scenario: Changing a closed step definition file changes which steps are defined
	When the file "PriceSteps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class PriceSteps
			{
				[Given("the discount is shown")]
				public void GivenTheDiscountIsShown() { }
			}
		}
		"""
	And the client reports that these files changed
		| path          |
		| PriceSteps.cs |
	Then the feature step "the discount is shown" is reported as bound
	And the feature step "the price is shown" is reported as unbound

Scenario: An open step definition file keeps the bindings of its editor buffer
	When the C# step definition file "PriceSteps.cs" is opened with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class PriceSteps
			{
				[Given("the price is shown")]
				public void GivenThePriceIsShown() { }
			}
		}
		"""
	When the file "PriceSteps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class PriceSteps
			{
				[Given("the discount is shown")]
				public void GivenTheDiscountIsShown() { }
			}
		}
		"""
	And the file "StockSteps.cs" exists on disk with
		"""
		using Reqnroll;
		namespace Sample
		{
			[Binding]
			public class StockSteps
			{
				[Given("the shelves are counted")]
				public void GivenTheShelvesAreCounted() { }
			}
		}
		"""
	And the client reports that these files changed
		| path          |
		| PriceSteps.cs |
		| StockSteps.cs |
	# The closed file's change shows that the notification was handled.
	Then the feature step "the shelves are counted" is reported as bound
	And the feature step "the price is shown" is reported as bound
	And the feature step "the discount is shown" is reported as unbound
