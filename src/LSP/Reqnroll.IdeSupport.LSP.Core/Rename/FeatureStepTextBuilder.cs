#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Reqnroll.IdeSupport.LSP.Core.Rename;

/// <summary>
/// Builds feature-step replacement text that preserves the original parameter content
/// when a binding expression is renamed.
/// <para>
/// Two strategies are applied, in order:
/// </para>
/// <list type="number">
///   <item><description>
///     <b>Regex injection.</b> Match the old binding regex against the original step text to
///     extract captured parameter values, then inject them into the parameter slots of the new
///     expression. This handles concrete values (e.g. <c>50</c>).
///   </description></item>
///   <item><description>
///     <b>Static-segment substitution.</b> When the regex does not match — e.g. the step uses a
///     Scenario Outline placeholder such as <c>&lt;secondNumber&gt;</c> that is not a numeric value —
///     replace the old expression's literal segments with the new expression's literal segments,
///     leaving whatever sits in the parameter position untouched. This keeps placeholders and other
///     non-matching parameter content intact instead of leaking the binding's <c>{int}</c> token
///     into the feature file.
///   </description></item>
/// </list>
/// <para>
/// The static text of a regex expression is regex source, never step text: its <c>^</c> and
/// <c>$</c> anchors are dropped and its escapes are turned back into the characters they match
/// (see <see cref="StepExpressionParameters.ToStepText"/>). Static text with no single literal
/// form is only kept when the rename left it as it was, by reusing the step's own text for it.
/// </para>
/// <para>If no strategy applies, returns the new expression unchanged for a Cucumber expression
/// and <c>null</c> for a regex, whose source would not be step text.</para>
/// </summary>
public static class FeatureStepTextBuilder
{
    /// <summary>
    /// Rebuilds the feature-file step text for a renamed binding expression, preferring
    /// static-segment substitution and falling back to regex group substitution, Scenario Outline
    /// placeholders, and finally the new expression itself. Returns <c>null</c> when the step
    /// text cannot be rebuilt for a regex expression, whose source would not be step text; the
    /// caller then refuses the rename.
    /// </summary>
    public static string? Build(
        string  newExpression,
        string? oldExpression,
        Regex?  regex,
        string? stepText)
    {
        if (string.IsNullOrEmpty(stepText))
            return Unbuildable(newExpression);

        // Static-segment substitution is tried first: it preserves whatever sits in the
        // parameter position (a concrete value, a quoted {string}, or a Scenario Outline
        // placeholder like <secondNumber>) by only rewriting the literal segments. The regex
        // strategy is the fallback for expressions whose static text is itself regex syntax
        // (e.g. non-capturing groups) that does not appear verbatim in the step.
        //
        // Scenario-outline placeholder substitution is the last resort: when both strategies
        // above fail because the step text's literal content was edited independently of the
        // binding expression, but the step still contains Scenario Outline <...> placeholders.
        return TryBuildViaStaticSegments(newExpression, oldExpression, stepText!)
               ?? TryBuildViaRegex(newExpression, oldExpression, regex, stepText!)
               ?? TryBuildViaOutlinePlaceholders(newExpression, stepText!)
               ?? Unbuildable(newExpression);
    }

    /// <summary>
    /// The result when no strategy can rebuild the step text: a Cucumber expression is returned
    /// as it is, leaving its parameter placeholders visible in the step for the user to fill in; a
    /// regex expression gives <c>null</c>, as its source (anchors, escapes, groups) is not step
    /// text.
    /// </summary>
    private static string? Unbuildable(string newExpression)
        => StepExpressionParameters.IsCucumberExpression(newExpression) ? newExpression : null;

    /// <summary>
    /// Returns the step text of each static segment of <paramref name="expression"/>, in order:
    /// for a Cucumber expression its static segments as they are; for a regex the
    /// <see cref="StepExpressionParameters.ToStepText">literal text</see> of each segment, with
    /// the anchors trimmed, or a <c>null</c> entry for a segment with no single literal form.
    /// </summary>
    private static List<string?> StepTextSegments(string expression)
    {
        if (StepExpressionParameters.IsCucumberExpression(expression))
            return new List<string?>(StepExpressionParameters.StaticSegments(expression));

        var segments = RegexSourceSegments(expression);
        var result = new List<string?>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
            result.Add(StepExpressionParameters.ToStepText(segments[i], followsSlot: i > 0));
        return result;
    }

    /// <summary>
    /// <see cref="StepTextSegments"/> when every segment has a literal form; otherwise
    /// <c>null</c>.
    /// </summary>
    private static List<string>? AllStepTextSegments(string expression)
    {
        var result = new List<string>();
        foreach (var segment in StepTextSegments(expression))
        {
            if (segment == null)
                return null;
            result.Add(segment);
        }
        return result;
    }

    /// <summary>The static segments of regex <paramref name="expression"/>, as regex source, with its anchors trimmed.</summary>
    private static List<string> RegexSourceSegments(string expression)
        => StepExpressionParameters.StaticSegments(StepExpressionParameters.TrimAnchors(expression), isCucumber: false);

    /// <summary>
    /// Builds step text from <paramref name="newExpression"/> by putting <paramref name="values"/>
    /// in its parameter slots, in order. A Cucumber expression keeps its static text as it is
    /// (<see cref="StepExpressionParameters.ReplaceSlotsWithValues"/>); a regex has its static
    /// text turned into step text, and a segment with no literal form is taken from
    /// <paramref name="sourceSegmentStepText"/>, when given. Slots beyond
    /// <paramref name="values"/> are left empty. Returns <c>null</c> when a segment has no step
    /// text.
    /// </summary>
    private static string? ComposeStepText(
        string newExpression, IReadOnlyList<string> values, Func<int, string?>? sourceSegmentStepText = null)
    {
        if (StepExpressionParameters.IsCucumberExpression(newExpression))
            return StepExpressionParameters.ReplaceSlotsWithValues(newExpression, values);

        var segments = StepTextSegments(newExpression);
        var sb = new StringBuilder();
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i] ?? sourceSegmentStepText?.Invoke(i);
            if (segment == null)
                return null;
            sb.Append(segment);
            if (i < segments.Count - 1 && i < values.Count)
                sb.Append(values[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Extracts captured parameter values by matching <paramref name="regex"/> against
    /// <paramref name="stepText"/> and injects them into the parameter slots of
    /// <paramref name="newExpression"/>, via <see cref="StepExpressionParameters.ReplaceSlotsWithValues"/>
    /// — the same slot model <see cref="TryBuildViaOutlinePlaceholders"/> uses, rather than a
    /// second, independent scan for slot boundaries. An optional group that did not take part in
    /// the match fills its slot with an empty value. For a regex, static text with no literal
    /// form that the rename left as it was in <paramref name="oldExpression"/> takes the step's own
    /// text for it. Returns <c>null</c> when the regex is absent, does not match, or has no
    /// parameter slots, or when the new static text has no step text, so the caller can try another
    /// strategy.
    /// </summary>
    private static string? TryBuildViaRegex(string newExpression, string? oldExpression, Regex? regex, string stepText)
    {
        if (regex == null)
            return null;

        var match = regex.Match(stepText);
        if (!match.Success || match.Groups.Count <= 1)
            return null;

        var slotGroupNumbers = SlotGroupNumbers(regex);
        if (slotGroupNumbers == null || slotGroupNumbers.Count == 0)
            return null;

        // Every slot gets a value, even when its group did not take part in the match; skipping
        // it would move every later value one slot to the left.
        var slotGroups = slotGroupNumbers.ConvertAll(n => match.Groups[n]);
        var capturedValues = slotGroups.ConvertAll(g => g.Success ? g.Value : string.Empty);

        var result = ComposeStepText(
            newExpression,
            capturedValues,
            i => UnchangedSegmentStepText(i, newExpression, oldExpression, slotGroups, stepText));
        return string.IsNullOrEmpty(result) ? null : result;
    }

    /// <summary>
    /// Returns the step's own text for static segment <paramref name="index"/> of regex
    /// <paramref name="newExpression"/> when the rename left that segment exactly as it was in
    /// <paramref name="oldExpression"/>: the text between the groups that matched the slots on
    /// either side of it. Returns <c>null</c> when the segment changed, either expression is not a
    /// regex, or not every slot has a group that took part in the match.
    /// </summary>
    private static string? UnchangedSegmentStepText(
        int index, string newExpression, string? oldExpression, IReadOnlyList<Group> slotGroups, string stepText)
    {
        if (oldExpression == null ||
            StepExpressionParameters.IsCucumberExpression(oldExpression) ||
            StepExpressionParameters.IsCucumberExpression(newExpression))
            return null;

        var oldSegments = RegexSourceSegments(oldExpression);
        var newSegments = RegexSourceSegments(newExpression);
        if (oldSegments.Count != newSegments.Count ||
            slotGroups.Count != newSegments.Count - 1 ||
            !string.Equals(oldSegments[index], newSegments[index], StringComparison.Ordinal))
            return null;

        // A group that did not take part in the match has no position to measure from.
        if ((index > 0 && !slotGroups[index - 1].Success) ||
            (index < slotGroups.Count && !slotGroups[index].Success))
            return null;

        var start = index == 0 ? 0 : slotGroups[index - 1].Index + slotGroups[index - 1].Length;
        var end = index == slotGroups.Count ? stepText.Length : slotGroups[index].Index;
        return end >= start ? stepText.Substring(start, end - start) : null;
    }

    /// <summary>
    /// Returns the number of the capturing group behind each parameter slot of
    /// <paramref name="regex"/>, in slot order. Slots are found with the same scan as
    /// <see cref="StepExpressionParameters.ExtractSlots"/>, so only outermost groups are slots; the
    /// groups nested inside a slot are numbered but are not slots of their own. A group that did
    /// not take part in a match has no position, so nesting has to come from the pattern rather
    /// than from the match. Returns <c>null</c> when the slots cannot be mapped to groups
    /// reliably: a slot is not an unnamed capturing group, or the scan does not account for every
    /// numbered group of the regex (e.g. a parenthesis inside a character class).
    /// </summary>
    private static List<int>? SlotGroupNumbers(Regex regex)
    {
        var pattern = regex.ToString();
        var slotGroupNumbers = new List<int>();
        var nextGroupNumber = 1;
        var i = 0;
        while (i < pattern.Length)
        {
            var slotLength = StepExpressionParameters.SlotLengthAt(pattern, i);
            if (slotLength > 0)
            {
                // A slot that is not an unnamed capturing group ("{2}", "(?>...)") has no group
                // number of its own.
                if (pattern[i] != '(' || pattern[i + 1] == '?')
                    return null;
                slotGroupNumbers.Add(nextGroupNumber);
                nextGroupNumber += CountNumberedGroups(pattern, i, slotLength);
                i += slotLength;
            }
            else
            {
                i++;
            }
        }

        // Named groups are numbered after all unnamed ones, so the unnamed groups the scan counted
        // must be exactly the regex's numbered groups 1..N.
        var unnamedGroupCount = 0;
        foreach (var name in regex.GetGroupNames())
        {
            if (int.TryParse(name, out var number) && number > 0)
                unnamedGroupCount++;
        }

        return nextGroupNumber - 1 == unnamedGroupCount ? slotGroupNumbers : null;
    }

    /// <summary>
    /// Counts the unnamed capturing groups — unescaped <c>(</c> not followed by <c>?</c> — in
    /// <paramref name="length"/> characters of <paramref name="pattern"/> from <paramref name="start"/>.
    /// </summary>
    private static int CountNumberedGroups(string pattern, int start, int length)
    {
        var count = 0;
        for (int j = start; j < start + length; j++)
        {
            if (pattern[j] == '(' && !StepExpressionParameters.IsEscaped(pattern, j) &&
                (j + 1 >= pattern.Length || pattern[j + 1] != '?'))
                count++;
        }
        return count;
    }

    /// <summary>
    /// Renames the static text of <paramref name="stepText"/> by replacing the literal segments of
    /// <paramref name="oldExpression"/> with those of <paramref name="newExpression"/>, preserving
    /// the parameter regions (the text the step actually carries) verbatim. Returns <c>null</c> when
    /// the expressions cannot be aligned with the step text.
    /// </summary>
    private static string? TryBuildViaStaticSegments(string newExpression, string? oldExpression, string stepText)
    {
        if (string.IsNullOrEmpty(oldExpression))
            return null;

        var oldSegments = AllStepTextSegments(oldExpression!);
        var newSegments = AllStepTextSegments(newExpression);

        // Same parameter count (⇒ same number of static segments) is required to map positions.
        if (oldSegments == null || newSegments == null || oldSegments.Count != newSegments.Count)
            return null;

        // No parameters: the step text is fully static; the renamed text is the new expression's.
        if (oldSegments.Count == 1)
            return newSegments[0];

        var prefix = oldSegments[0];
        var suffix = oldSegments[oldSegments.Count - 1];

        if (!stepText.StartsWith(prefix, StringComparison.Ordinal) ||
            !stepText.EndsWith(suffix, StringComparison.Ordinal))
            return null;

        var regionStart = prefix.Length;
        var regionEnd   = stepText.Length - suffix.Length;
        if (regionEnd < regionStart)
            return null;

        // Extract each parameter value by locating the interior static segments in order.
        var values = new List<string>();
        var cursor = regionStart;
        for (int i = 1; i < oldSegments.Count - 1; i++)
        {
            var seg = oldSegments[i];
            int idx = seg.Length == 0
                ? cursor
                : stepText.IndexOf(seg, cursor, regionEnd - cursor, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            values.Add(stepText.Substring(cursor, idx - cursor));
            cursor = idx + seg.Length;
        }
        values.Add(stepText.Substring(cursor, regionEnd - cursor));

        var sb = new StringBuilder();
        sb.Append(newSegments[0]);
        for (int i = 0; i < values.Count; i++)
        {
            sb.Append(values[i]);
            sb.Append(newSegments[i + 1]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Detects Scenario Outline placeholders (⟨...⟩ tokens) in <paramref name="stepText"/>
    /// and maps them positionally onto the parameter slots of <paramref name="newExpression"/>.
    /// This handles cases where both regex matching and static-segment alignment fail because
    /// the step text's literal content has been edited independently of the binding expression.
    /// </summary>
    private static string? TryBuildViaOutlinePlaceholders(string newExpression, string stepText)
    {
        var stepPlaceholders = ExtractOutlinePlaceholders(stepText);
        if (stepPlaceholders.Count == 0)
            return null;

        var exprSlots = StepExpressionParameters.ExtractSlots(newExpression);
        if (exprSlots.Count != stepPlaceholders.Count)
            return null;

        // Replace each parameter slot in the new expression with the corresponding
        // Scenario Outline placeholder, preserving the non-parameter text.
        return ComposeStepText(newExpression, stepPlaceholders);
    }

    /// <summary>
    /// Derives a new abstract expression from an in-place feature-file edit. <paramref
    /// name="oldStepText"/> and <paramref name="newStepText"/> are the step's concrete text
    /// (no keyword) before and after the user's edit in the rename dialog; <paramref
    /// name="oldExpression"/> is the binding's current abstract expression. The parameter
    /// values are located in <paramref name="oldStepText"/> using <paramref
    /// name="oldExpression"/>'s static segments, then re-located verbatim in <paramref
    /// name="newStepText"/> so the original parameter slots (<c>{int}</c>, a regex group, …)
    /// can be preserved around whatever static wording the user typed. Returns <see
    /// langword="null"/> when a parameter value can no longer be found verbatim in the edited
    /// text — i.e. the user changed a parameter value rather than the step's wording, which
    /// this flow does not support. An empty parameter value has no text to search for and is
    /// placed by the unedited text around it instead (see <see cref="LocateEmptyValue"/>). For a
    /// regex expression the static text is compared as the step text it matches, and the result
    /// keeps the regex's anchors and the source of every segment the user left unchanged; edited
    /// text is escaped. Also returns <see langword="null"/> when the regex's static text has no
    /// single literal form to compare.
    /// </summary>
    public static string? DeriveExpressionFromEditedText(string oldExpression, string oldStepText, string newStepText)
    {
        var oldSegments = AllStepTextSegments(oldExpression);
        if (oldSegments == null)
            return null;

        // No parameters: the whole step text is static, so it becomes the new expression as-is.
        if (oldSegments.Count == 1)
            return ToExpressionText(oldExpression, oldSegments, new[] { newStepText }, slots: new List<string>());

        var prefix = oldSegments[0];
        var suffix = oldSegments[oldSegments.Count - 1];
        if (!oldStepText.StartsWith(prefix, StringComparison.Ordinal) ||
            !oldStepText.EndsWith(suffix, StringComparison.Ordinal))
            return null;

        var regionStart = prefix.Length;
        var regionEnd = oldStepText.Length - suffix.Length;
        if (regionEnd < regionStart)
            return null;

        // Extract each parameter value, and where it starts, from the original concrete text, in order.
        var values = new List<string>();
        var valueStarts = new List<int>();
        var cursor = regionStart;
        for (int i = 1; i < oldSegments.Count - 1; i++)
        {
            var seg = oldSegments[i];
            int idx = seg.Length == 0
                ? cursor
                : oldStepText.IndexOf(seg, cursor, regionEnd - cursor, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            values.Add(oldStepText.Substring(cursor, idx - cursor));
            valueStarts.Add(cursor);
            cursor = idx + seg.Length;
        }
        values.Add(oldStepText.Substring(cursor, regionEnd - cursor));
        valueStarts.Add(cursor);

        var slots = StepExpressionParameters.ExtractSlots(oldExpression);
        if (slots.Count != values.Count)
            return null;

        // Re-locate the same values, in order, within the edited text to recover the new
        // static segments around them.
        var searchFrom = 0;
        var newSegments = new List<string>();
        for (int i = 0; i < values.Count; i++)
        {
            var value = values[i];
            int idx = value.Length == 0
                ? LocateEmptyValue(oldStepText, newStepText, valueStarts[i], searchFrom)
                : newStepText.IndexOf(value, searchFrom, StringComparison.Ordinal);
            if (idx < 0)
                return null;
            newSegments.Add(newStepText.Substring(searchFrom, idx - searchFrom));
            searchFrom = idx + value.Length;
        }
        newSegments.Add(newStepText.Substring(searchFrom));

        return ToExpressionText(oldExpression, oldSegments, newSegments, slots);
    }

    /// <summary>
    /// Puts the edited static text <paramref name="newSegments"/> around the parameter
    /// <paramref name="slots"/> of <paramref name="oldExpression"/>. For a Cucumber expression the
    /// text goes in as it is. For a regex, a segment equal to its step text in
    /// <paramref name="oldStepTextSegments"/> keeps the regex source it had; an edited segment
    /// is escaped, after the optional marker of the slot before it; and the anchors are kept.
    /// </summary>
    private static string ToExpressionText(
        string oldExpression, IReadOnlyList<string> oldStepTextSegments, IReadOnlyList<string> newSegments, IReadOnlyList<string> slots)
    {
        var isCucumber = StepExpressionParameters.IsCucumberExpression(oldExpression);
        var sourceSegments = isCucumber ? null : RegexSourceSegments(oldExpression);
        var leadingAnchor = !isCucumber && oldExpression.StartsWith("^", StringComparison.Ordinal);
        var trailingAnchor = !isCucumber &&
            StepExpressionParameters.TrimAnchors(oldExpression).Length + (leadingAnchor ? 1 : 0) < oldExpression.Length;

        var result = new StringBuilder();
        if (leadingAnchor)
            result.Append('^');
        for (int i = 0; i < newSegments.Count; i++)
        {
            if (sourceSegments == null)
            {
                result.Append(newSegments[i]);
            }
            else if (string.Equals(newSegments[i], oldStepTextSegments[i], StringComparison.Ordinal))
            {
                result.Append(sourceSegments[i]);
            }
            else
            {
                if (i > 0)
                    result.Append(sourceSegments[i], 0, StepExpressionParameters.OptionalSlotMarkerLength(sourceSegments[i]));
                result.Append(StepExpressionParameters.EscapeRegexText(newSegments[i]));
            }

            if (i < slots.Count)
                result.Append(slots[i]);
        }
        if (trailingAnchor)
            result.Append('$');
        return result.ToString();
    }

    /// <summary>
    /// Locates, in <paramref name="newStepText"/>, an empty parameter value that started at
    /// <paramref name="oldIndex"/> in <paramref name="oldStepText"/>. An empty value has no text
    /// to search for, so it is placed by the unedited text around it: at the same offset from the
    /// start when the edit left everything before it unchanged, otherwise at the same offset from
    /// the end when the edit left everything after it unchanged. Returns -1 when neither holds or
    /// the position falls before <paramref name="searchFrom"/>, the end of the previous value.
    /// </summary>
    private static int LocateEmptyValue(string oldStepText, string newStepText, int oldIndex, int searchFrom)
    {
        var maxCommon = Math.Min(oldStepText.Length, newStepText.Length);

        var commonPrefix = 0;
        while (commonPrefix < maxCommon && oldStepText[commonPrefix] == newStepText[commonPrefix])
            commonPrefix++;

        var commonSuffix = 0;
        while (commonSuffix < maxCommon &&
               oldStepText[oldStepText.Length - 1 - commonSuffix] == newStepText[newStepText.Length - 1 - commonSuffix])
            commonSuffix++;

        int idx;
        if (oldIndex <= commonPrefix)
            idx = oldIndex;
        else if (oldStepText.Length - oldIndex <= commonSuffix)
            idx = newStepText.Length - (oldStepText.Length - oldIndex);
        else
            return -1;

        return idx >= searchFrom ? idx : -1;
    }

    private static readonly System.Text.RegularExpressions.Regex PlaceholderPattern
        = new(@"\<([^>]+)\>", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Extracts Scenario Outline placeholder values (e.g. {"&lt;result&gt;", "&lt;secondNumber&gt;"}) from <paramref name="stepText"/> in order.</summary>
    private static List<string> ExtractOutlinePlaceholders(string stepText)
    {
        var result = new List<string>();
        var matches = PlaceholderPattern.Matches(stepText);
        foreach (System.Text.RegularExpressions.Match m in matches)
            result.Add(m.Value);
        return result;
    }
}
