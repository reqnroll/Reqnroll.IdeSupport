using OmniSharp.Extensions.LanguageServer.Protocol;
using Reqnroll.IdeSupport.Common.ProjectSystem;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;

namespace Reqnroll.IdeSupport.LSP.Server.Documents;

/// <summary>
/// The in-memory snapshot of an open document's URI, version, text, and any cached Gherkin tags.
/// Immutable; equality is reference identity, so swapping one snapshot for another checks that the
/// entry is still the same instance rather than comparing document text.
/// </summary>
public sealed class DocumentBuffer
{
    /// <summary>Creates a buffer snapshot.</summary>
    /// <param name="uri">The document's URI.</param>
    /// <param name="version">The client-assigned document version, if any.</param>
    /// <param name="text">The full document text.</param>
    /// <param name="tags">The cached Gherkin tags, or <see langword="null"/> when not yet computed.</param>
    /// <param name="generation">See <see cref="Generation"/>.</param>
    /// <param name="tagsStamp">See <see cref="TagsStamp"/>.</param>
    public DocumentBuffer(
        DocumentUri uri,
        int? version,
        string text,
        IReadOnlyCollection<IdeSupportTag>? tags = null,
        long generation = 0,
        DerivationStamp tagsStamp = default)
    {
        Uri = uri;
        Version = version;
        Text = text;
        Tags = tags;
        Generation = generation;
        TagsStamp = tagsStamp;
    }

    /// <summary>The document's URI.</summary>
    public DocumentUri Uri { get; }

    /// <summary>The client-assigned document version, if any.</summary>
    public int? Version { get; }

    /// <summary>The full document text.</summary>
    public string Text { get; }

    /// <summary>The cached Gherkin tags, or <see langword="null"/> when not yet computed for this text.</summary>
    public IReadOnlyCollection<IdeSupportTag>? Tags { get; }

    /// <summary>
    /// The document's content generation (see <c>IDocumentGenerations</c>) when this text became the
    /// buffer. Unlike <see cref="Version"/>, which the client assigns and restarts on reopen, it
    /// orders this text against every other text the server has seen for the document, open or closed.
    /// </summary>
    public long Generation { get; }

    /// <summary>
    /// The versions of the inputs <see cref="Tags"/> were derived from (text, project configuration,
    /// binding registry). Meaningful only while <see cref="Tags"/> is not null; two tag sets with the
    /// same stamp were derived from the same inputs.
    /// </summary>
    public DerivationStamp TagsStamp { get; }

    /// <summary>Returns a new buffer with the same URI, version, text and generation, carrying the given tags and stamp.</summary>
    public DocumentBuffer WithTags(IReadOnlyCollection<IdeSupportTag>? tags, DerivationStamp tagsStamp)
        => new(Uri, Version, Text, tags, Generation, tagsStamp);

    /// <inheritdoc/>
    public override string ToString()
        => $"DocumentBuffer {{ Uri = {Uri}, Version = {Version}, Generation = {Generation}, TextLength = {Text.Length}, Tags = {Tags?.Count.ToString() ?? "null"} }}";
}

/// <summary>Tracks the live text and tag state of documents opened in the editor.</summary>
public interface IDocumentBufferService
{
    /// <summary>Replaces the buffer for the given document with new text and version, discarding any cached tags.</summary>
    /// <param name="generation">
    /// The document's content generation for this text, as returned by bumping it. Defaults to 0 for
    /// callers that don't track generations; the server's own sync handler always passes it.
    /// An update carrying a lower generation than the buffer holds is ignored.
    /// </param>
    void Update(DocumentUri uri, int? version, string text, long generation = 0);
    /// <summary>
    /// Updates the cached Gherkin tags of an existing buffer. Never creates a buffer: returns
    /// <see langword="false"/> when the document is not (or no longer) open, or when the buffer
    /// has moved past the stamp's content generation (the tags were computed from superseded text).
    /// </summary>
    /// <param name="stamp">
    /// The inputs the tags were derived from; its <see cref="DerivationStamp.ContentGeneration"/> is the
    /// generation of the buffer the tags were computed from. Kept on the buffer alongside the tags.
    /// </param>
    bool UpdateTags(DocumentUri uri, DerivationStamp stamp, IReadOnlyCollection<IdeSupportTag> tags);
    /// <summary>Removes the buffer for the given document, typically when it is closed.</summary>
    void Remove(DocumentUri uri);
    /// <summary>Attempts to retrieve the current buffer for the given document.</summary>
    bool TryGet(DocumentUri uri, out DocumentBuffer? buffer);
    /// <summary>All buffers currently tracked by the service.</summary>
    IEnumerable<DocumentBuffer> All { get; }
}

/// <summary>Default in-memory implementation of <see cref="IDocumentBufferService"/> backed by a concurrent dictionary keyed on the document's <see cref="FileKey"/>.</summary>
/// <remarks>
/// Keying on <see cref="FileKey"/> rather than the URI text gives the buffer map the same idea of
/// "same file" as every other file-keyed map in the server. <see cref="DocumentUri"/> already renders
/// <c>file:///c%3A/repo/a.feature</c> and <c>file:///C:/repo/a.feature</c> alike; the key also folds
/// drive-letter case and <c>.</c>/<c>..</c> segments. Each buffer keeps the URI of the update that
/// created it, so the spelling handed back to a client is the one a client last sent.
/// </remarks>
public class DocumentBufferService : IDocumentBufferService
{
    private readonly ConcurrentDictionary<FileKey, DocumentBuffer> _buffers = new();

    private static FileKey KeyOf(DocumentUri uri) => FileKey.FromUri(uri.ToString());

    /// <inheritdoc/>
    public void Update(DocumentUri uri, int? version, string text, long generation = 0)
    {
        // An update that carries an older generation than the buffer holds is dropped: two changes
        // to one document can reach here out of order, and the older text must not replace the newer.
        var buffer = new DocumentBuffer(uri, version, text, generation: generation);
        _buffers.AddOrUpdate(
            KeyOf(uri),
            buffer,
            (_, existing) => existing.Generation > generation ? existing : buffer);
    }

    /// <inheritdoc/>
    public bool UpdateTags(DocumentUri uri, DerivationStamp stamp, IReadOnlyCollection<IdeSupportTag> tags)
    {
        // Update-only: a parse can finish after didClose has removed the buffer, and
        // re-creating it here would leave a ghost "open" document. TryUpdate only swaps in the
        // tagged copy if the entry is still the one just read (DocumentBuffer compares by
        // reference, so this is an identity check); retry if a concurrent
        // Update/UpdateTags replaced it, and give up once Remove has taken it away.
        // Likewise, tags computed from an older generation must not be attached to a newer
        // buffer: Update replaced the text (and cleared the tags) while the parse ran.
        var key = KeyOf(uri);
        while (_buffers.TryGetValue(key, out var existing))
        {
            if (existing.Generation != stamp.ContentGeneration)
                return false;
            if (_buffers.TryUpdate(key, existing.WithTags(tags, stamp), existing))
                return true;
        }
        return false;
    }

    /// <inheritdoc/>
    public bool TryGet(DocumentUri uri, out DocumentBuffer? buffer)
        => _buffers.TryGetValue(KeyOf(uri), out buffer);

    /// <inheritdoc/>
    public void Remove(DocumentUri uri)
        => _buffers.TryRemove(KeyOf(uri), out _);

    /// <inheritdoc/>
    public IEnumerable<DocumentBuffer> All => _buffers.Values;
}
