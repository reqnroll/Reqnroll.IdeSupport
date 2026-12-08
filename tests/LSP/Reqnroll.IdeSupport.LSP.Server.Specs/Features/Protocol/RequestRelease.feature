Feature: Answered requests are released

The server must not keep requests it has answered. OmniSharp registers its clean-up after it has
started a request, so a handler that finishes synchronously is otherwise never removed
(OmniSharp/csharp-language-server-protocol#1262). The server sweeps such entries periodically.

Scenario Outline: Answered requests are released
	Given the LSP server is started
	When 200 "<method>" requests are sent one after another
	Then the server releases every answered request

Examples:
	| method                    |
	| textDocument/references   |
	| textDocument/definition   |
	| textDocument/completion   |
	| textDocument/codeLens     |
	| textDocument/foldingRange |

Scenario: Answered requests are released after a burst
	Given the LSP server is started
	When 500 "textDocument/references" requests are sent without waiting for answers
	Then the server releases every answered request
