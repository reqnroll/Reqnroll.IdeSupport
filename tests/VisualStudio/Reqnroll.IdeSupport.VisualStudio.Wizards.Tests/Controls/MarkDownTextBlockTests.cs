using System.Runtime.ExceptionServices;
using System.Windows.Documents;
using AwesomeAssertions;
using Reqnroll.IdeSupport.VisualStudio.Wizards.UI.Controls;
using Xunit;

namespace Reqnroll.IdeSupport.VisualStudio.Wizards.Tests.Controls;

public class MarkDownTextBlockTests
{
    [Fact]
    public void Dash_list_items_are_rendered_as_separate_list_items()
    {
        RunOnStaThread(() =>
        {
            var document = Render("### Added\n\n- First change.\n- Second change.\n- Third change.");

            var list = document.Blocks.OfType<List>().Should().ContainSingle().Subject;
            list.ListItems.Select(TextOf).Should().Equal("First change.", "Second change.", "Third change.");
        });
    }

    [Fact]
    public void Star_list_items_are_rendered_as_separate_list_items()
    {
        RunOnStaThread(() =>
        {
            var document = Render("* First change.\n* Second change.");

            var list = document.Blocks.OfType<List>().Should().ContainSingle().Subject;
            list.ListItems.Select(TextOf).Should().Equal("First change.", "Second change.");
        });
    }

    [Fact]
    public void A_list_item_continues_over_a_wrapped_line()
    {
        RunOnStaThread(() =>
        {
            var document = Render("- First change,\n  wrapped onto a second line.\n- Second change.");

            var list = document.Blocks.OfType<List>().Should().ContainSingle().Subject;
            list.ListItems.Select(TextOf).Should().Equal("First change, wrapped onto a second line.", "Second change.");
        });
    }

    [Fact]
    public void An_issue_link_is_rendered_as_one_hyperlink()
    {
        RunOnStaThread(() =>
        {
            var document = Render("- A fix. ([#1202](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/1202))");

            var item = document.Blocks.OfType<List>().Single().ListItems.Single();
            TextOf(item).Should().Be("A fix. (#1202)");
            var link = Hyperlinks(item).Should().ContainSingle().Subject;
            link.NavigateUri.Should().Be(new Uri("https://github.com/reqnroll/Reqnroll.IdeSupport/issues/1202"));
        });
    }

    [Fact]
    public void A_bare_issue_reference_is_rendered_as_a_hyperlink_to_the_issue()
    {
        RunOnStaThread(() =>
        {
            var document = Render("- A fix. (#3)");

            var item = document.Blocks.OfType<List>().Single().ListItems.Single();
            TextOf(item).Should().Be("A fix. (#3)");
            var link = Hyperlinks(item).Should().ContainSingle().Subject;
            link.NavigateUri.Should().Be(new Uri(MarkDownTextBlock.IssueUrlTemplate + "3"));
        });
    }

    private static FlowDocument Render(string markDown) =>
        new MarkDownTextBlock { MarkDownText = markDown }.Document;

    // The text of the item's paragraphs, without the bullet that the list draws before them.
    private static string TextOf(ListItem item) =>
        string.Join(" ", item.Blocks.OfType<Paragraph>().Select(p => TextOf(p.Inlines)));

    private static string TextOf(InlineCollection inlines) =>
        string.Concat(inlines.Select(inline => inline switch
        {
            Run run => run.Text,
            Span span => TextOf(span.Inlines),
            _ => string.Empty
        }));

    private static IEnumerable<Hyperlink> Hyperlinks(ListItem item) =>
        item.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Hyperlink>());

    private static void RunOnStaThread(Action body)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
