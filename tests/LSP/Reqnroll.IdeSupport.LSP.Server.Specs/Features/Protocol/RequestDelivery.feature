Feature: Request delivery

Every request gets a response, also when a document changes while the request is still waiting
for its turn behind other work.

Background:
    Given the LSP server is started

Scenario: A request waiting behind a pending command is answered after a later edit
    Given the client withholds its replies to "workspace/applyEdit" requests
    When the feature file "Delivery.feature" is opened with
        """
        Feature: Calculator
        """
    And the toggle comment command is left waiting for "Delivery.feature"
    And a completion request is sent for "Delivery.feature" without awaiting it
    And "Delivery.feature" is edited behind the pending completion request
    And the client sends its withheld replies
    Then the pending completion request is answered
