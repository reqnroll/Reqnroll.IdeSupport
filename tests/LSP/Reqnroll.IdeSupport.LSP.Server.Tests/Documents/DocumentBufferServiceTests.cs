using System.Collections.Concurrent;
using Reqnroll.IdeSupport.LSP.Core.Matching;
using Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin;
using Reqnroll.IdeSupport.LSP.Server.Documents;

namespace Reqnroll.IdeSupport.LSP.Server.Tests.Documents;

public class DocumentBufferServiceTests
{
    private static DocumentUri MakeUri(string path = "/workspace/test.feature")
        => DocumentUri.FromFileSystemPath(path);

    private static DocumentBufferService CreateSut() => new();

    // ── Update / TryGet ───────────────────────────────────────────────────────

    [Fact]
    public void TryGet_returns_false_when_uri_not_registered()
    {
        var sut = CreateSut();
        sut.TryGet(MakeUri(), out var buffer).Should().BeFalse();
        buffer.Should().BeNull();
    }

    [Fact]
    public void Update_then_TryGet_returns_buffer()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, 1, "Feature: X\n");

        sut.TryGet(uri, out var buffer).Should().BeTrue();
        buffer.Should().NotBeNull();
        buffer!.Text.Should().Be("Feature: X\n");
        buffer.Version.Should().Be(1);
    }

    [Fact]
    public void Update_overwrites_existing_buffer()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, 1, "Feature: Old\n");
        sut.Update(uri, 2, "Feature: New\n");

        sut.TryGet(uri, out var buffer).Should().BeTrue();
        buffer!.Text.Should().Be("Feature: New\n");
        buffer.Version.Should().Be(2);
    }

    [Fact]
    public void Update_with_null_version_is_stored()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, null, "text");

        sut.TryGet(uri, out var buffer).Should().BeTrue();
        buffer!.Version.Should().BeNull();
    }

    // ── UpdateTags ────────────────────────────────────────────────────────────

    [Fact]
    public void UpdateTags_on_existing_buffer_sets_Tags()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, 3, "Feature: X\n");
        var tags = Array.Empty<Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin.IdeSupportTag>();
        sut.UpdateTags(uri, new DerivationStamp(0, 0, 0), tags);

        sut.TryGet(uri, out var buffer).Should().BeTrue();
        buffer!.Tags.Should().BeSameAs(tags);
        buffer.Version.Should().Be(3);
        buffer.Text.Should().Be("Feature: X\n");
    }

    [Fact]
    public void UpdateTags_on_existing_buffer_returns_true()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, 3, "Feature: X\n");

        sut.UpdateTags(uri, new DerivationStamp(0, 0, 0), Array.Empty<Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin.IdeSupportTag>())
           .Should().BeTrue();
    }

    [Fact]
    public void UpdateTags_without_prior_Update_does_not_create_buffer()
    {
        // Only didOpen/didChange (Update) may create a buffer; a tag update for a
        // document that is not open must not leave a ghost "open" entry behind.
        var sut = CreateSut();
        var uri = MakeUri();
        var tags = Array.Empty<Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin.IdeSupportTag>();

        sut.UpdateTags(uri, new DerivationStamp(0, 0, 0), tags).Should().BeFalse();

        sut.TryGet(uri, out _).Should().BeFalse();
        sut.All.Should().BeEmpty();
    }

    [Fact]
    public void UpdateTags_after_Remove_does_not_recreate_buffer()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, 3, "Feature: X\n");
        sut.Remove(uri);

        sut.UpdateTags(uri, new DerivationStamp(0, 0, 0), Array.Empty<Reqnroll.IdeSupport.LSP.Core.Parsing.Gherkin.IdeSupportTag>())
           .Should().BeFalse();

        sut.TryGet(uri, out _).Should().BeFalse();
    }

    // ── Remove ────────────────────────────────────────────────────────────────

    [Fact]
    public void Remove_deletes_registered_buffer()
    {
        var sut = CreateSut();
        var uri = MakeUri();
        sut.Update(uri, 1, "text");
        sut.Remove(uri);

        sut.TryGet(uri, out _).Should().BeFalse();
    }

    [Fact]
    public void Remove_on_unknown_uri_does_not_throw()
    {
        var sut = CreateSut();
        var act = () => sut.Remove(MakeUri("/workspace/ghost.feature"));
        act.Should().NotThrow();
    }

    // ── All ───────────────────────────────────────────────────────────────────

    [Fact]
    public void All_returns_all_registered_buffers()
    {
        var sut = CreateSut();
        sut.Update(MakeUri("/workspace/a.feature"), 1, "a");
        sut.Update(MakeUri("/workspace/b.feature"), 2, "b");

        sut.All.Should().HaveCount(2);
    }

    [Fact]
    public void All_is_empty_when_no_buffers_registered()
    {
        var sut = CreateSut();
        sut.All.Should().BeEmpty();
    }

    // ── Case-insensitive drive letter ──────────────────────────────────────────

    [Fact]
    public void Update_with_upper_case_drive_is_retrievable_with_lower_case_drive()
    {
        var sut = CreateSut();
        var upper = DocumentUri.FromFileSystemPath("C:\\workspace\\test.feature");
        var lower = DocumentUri.FromFileSystemPath("c:\\workspace\\test.feature");

        sut.Update(upper, 1, "Feature: X\n");
        sut.TryGet(lower, out var buffer).Should().BeTrue();
        buffer!.Text.Should().Be("Feature: X\n");

        // Also works in reverse
        sut.Update(lower, 2, "Feature: Y\n");
        sut.TryGet(upper, out var buffer2).Should().BeTrue();
        buffer2!.Text.Should().Be("Feature: Y\n");
    }

    [Fact]
    public void Remove_with_different_case_still_removes()
    {
        var sut = CreateSut();
        var upper = DocumentUri.FromFileSystemPath("C:\\workspace\\test.feature");
        var lower = DocumentUri.FromFileSystemPath("c:\\workspace\\test.feature");

        sut.Update(upper, 1, "text");
        sut.Remove(lower);
        sut.TryGet(upper, out _).Should().BeFalse();
    }

    // ── DocumentBuffer identity ───────────────────────────────────────────────

    [Fact]
    public void TryUpdate_with_a_value_equal_but_different_buffer_as_comparand_does_not_swap()
    {
        // UpdateTags swaps the tagged copy in only when the entry is still the instance it read.
        // A different instance with identical members must not pass that check.
        var uri = MakeUri();
        var stored = new DocumentBuffer(uri, 1, "Feature: X\n", generation: 3);
        var lookalike = new DocumentBuffer(uri, 1, "Feature: X\n", generation: 3);
        var buffers = new ConcurrentDictionary<string, DocumentBuffer> { ["key"] = stored };

        var swapped = buffers.TryUpdate("key", stored.WithTags(Array.Empty<IdeSupportTag>(), default), lookalike);

        swapped.Should().BeFalse();
        buffers["key"].Should().BeSameAs(stored);
    }

    [Fact]
    public void TryUpdate_with_the_stored_buffer_as_comparand_swaps()
    {
        var stored = new DocumentBuffer(MakeUri(), 1, "Feature: X\n");
        var tagged = stored.WithTags(Array.Empty<IdeSupportTag>(), default);
        var buffers = new ConcurrentDictionary<string, DocumentBuffer> { ["key"] = stored };

        buffers.TryUpdate("key", tagged, stored).Should().BeTrue();
        buffers["key"].Should().BeSameAs(tagged);
    }

    [Fact]
    public void WithTags_keeps_text_state_and_replaces_tags_and_stamp()
    {
        var uri = MakeUri();
        var original = new DocumentBuffer(uri, 4, "Feature: X\n", generation: 7);
        var tags = Array.Empty<IdeSupportTag>();
        var stamp = new DerivationStamp(7, 2, 5);

        var copy = original.WithTags(tags, stamp);

        copy.Should().NotBeSameAs(original);
        copy.Uri.Should().Be(uri);
        copy.Version.Should().Be(4);
        copy.Text.Should().BeSameAs(original.Text);
        copy.Generation.Should().Be(7);
        copy.Tags.Should().BeSameAs(tags);
        copy.TagsStamp.Should().Be(stamp);
        original.Tags.Should().BeNull();
    }
}
