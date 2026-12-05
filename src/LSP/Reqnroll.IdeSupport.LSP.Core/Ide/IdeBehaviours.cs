namespace Reqnroll.IdeSupport.LSP.Core.Ide;

/// <summary>
/// Behaviours and limitations that we have found, through our own development and debugging, to
/// differ between IDE clients. These are deliberately separate from the LSP-spec client
/// capabilities (<c>InitializeParams.Capabilities</c>): a behaviour records something the spec cannot
/// tell us (a client quirk or workaround), named for the <em>behaviour</em> rather than the IDE.
/// </summary>
/// <remarks>
/// Populated in one place, <see cref="IdeBehavioursResolver"/>, from the client identity (and
/// version), and exposed as <see cref="ClientIdeContext.Behaviours"/>. Handlers branch on a behaviour, never
/// on an IDE name, so a change in a client's behaviour is a one-line edit to the resolver.
/// The default (<see cref="None"/>) is the standard-LSP baseline: an unrecognized client opts in to
/// no workaround.
/// </remarks>
public sealed record IdeBehaviours
{
    /// <summary>The standard-LSP baseline: no client-specific workaround applies.</summary>
    public static IdeBehaviours None { get; } = new();

    /// <summary>
    /// The client cannot pull semantic tokens usefully (its built-in colorizer cannot map our custom
    /// token types), so the server pushes them via <c>reqnroll/semanticTokens</c> and withholds
    /// <c>full</c>/<c>range</c> from the advertised <c>semanticTokensProvider</c>. The legend is
    /// still advertised: the push path decodes against it.
    /// </summary>
    public bool RequiresPushedSemanticTokens { get; init; }

    /// <summary>
    /// The client is refreshed with the custom <c>reqnroll/refreshCodeLens</c> notification instead
    /// of the standard <c>workspace/codeLens/refresh</c> request.
    /// </summary>
    public bool UsesCustomCodeLensRefresh { get; init; }

    /// <summary>
    /// An empty <c>CompletionList</c> for a trigger-character request is treated by the client as
    /// "reject and revert the typed character" (VS 2022 would delete the <c>|</c>), so a suppressed
    /// table-row completion must return a no-op item instead.
    /// </summary>
    public bool RejectsEmptyTriggerCompletion { get; init; }

    /// <summary>
    /// The client requests completion after a deletion (Backspace/Delete, including joining lines),
    /// reporting the <em>deleted</em> text in <c>triggerCharacter</c> with <c>triggerKind</c>
    /// <c>Invoked</c> (a genuine trigger character arrives as <c>TriggerCharacter</c>). Nothing was
    /// typed, so the server answers such requests with an empty list.
    /// </summary>
    public bool RequestsCompletionAfterDeletion { get; init; }

    /// <summary>
    /// The client's native rename applies whatever <c>WorkspaceEdit</c> the rename response carries,
    /// so the server pushes the real edit with <c>workspace/applyEdit</c> after the response and
    /// returns an empty edit in the response itself (returning the real one would apply it twice).
    /// </summary>
    public bool AppliesRenameResponseEditNatively { get; init; }

    /// <summary>
    /// The client reliably opens a document in response to a <c>window/showDocument</c> request, so
    /// the server uses it to reveal the generated file after the Define Steps command (when the
    /// client also advertises that capability). Opt-in: so far this has been confirmed only in VS Code;
    /// Visual Studio and Rider have not been verified.
    /// </summary>
    public bool HonorsShowDocumentRequests { get; init; }

    /// <summary>
    /// The client actually issues <c>codeLens/resolve</c> for a lens returned without a
    /// <c>Command</c>, so the expensive per-lens count can be deferred to it. Opt-in: see the
    /// evidence note in <see cref="IdeBehavioursResolver"/>.
    /// </summary>
    public bool SupportsCodeLensResolve { get; init; }

    /// <summary>
    /// The client navigates to a step definition through <c>reqnroll/findStepDefinitions</c> (Ctrl+click and
    /// F12 are both intercepted), so a <c>textDocument/definition</c> request on a <c>.feature</c> file is
    /// almost always the editor's own provider falling through on hover, which is not worth
    /// counting. The response is still needed: Peek Definition (not intercepted), the hover underline and
    /// F12 before the client has initialized all use it, so this flag must only gate telemetry.
    /// </summary>
    public bool NavigatesStepsViaFindStepDefinitions { get; init; }

    /// <summary>
    /// The client handles the server's <c>publishDiagnostics</c> and token pushes on its UI thread, so
    /// producing both after every keystroke in a very large document makes typing stutter. While edits keep
    /// arriving, the server runs each of those outputs at most once per interval (the first one after a
    /// pause immediately, the last change always delivered). Opt-in: only measured in Visual Studio.
    /// </summary>
    public bool ThrottlesOutputWhileEditing { get; init; }

    /// <summary>
    /// The client ignores the order of the code actions in a <c>textDocument/codeAction</c> response
    /// and sorts them by its own <c>_vs_priority</c> field first, then alphabetically by title
    /// (ignoring case). The server sets that field so the action it prefers comes first and the
    /// "Copy … to clipboard" actions come last, instead of leaving the order to the titles.
    /// </summary>
    public bool SortsCodeActionsByPriorityThenTitle { get; init; }

    /// <summary>
    /// The client treats every <c>$0</c> in the new text of a <c>TextEdit</c> it applies as a
    /// snippet's final caret position, even in a plain <c>TextEdit</c>: it deletes each one that is
    /// not preceded by <c>\</c> and only then turns every <c>\$</c> back into <c>$</c>. Text that
    /// really contains <c>$0</c>, such as the step <c>the price should be $0.0</c>, would lose it,
    /// so the server encodes such text with <see cref="EditTextEncoder"/> in the edits the client
    /// applies through its own LSP client: <c>workspace/applyEdit</c>, rename and code action
    /// edits, and on-type formatting. Visual Studio's Format Document and Format Selection are
    /// sent and applied by the extension itself, so their edits stay plain.
    /// </summary>
    public bool TreatsDollarZeroInEditTextAsCaretMarker { get; init; }
}
