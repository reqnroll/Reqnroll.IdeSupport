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
/// <para>If neither strategy applies, returns the new expression unchanged.</para>
/// </summary>
public static class FeatureStepTextBuilder
{
    /// <summary>Rebuilds the feature-file step text for a renamed binding expression, preferring regex group substitution and falling back to static-segment substitution or the unchanged new expression.</summary>
    public static string Build(
        string  newExpression,
        string? oldExpression,
        Regex?  regex,
        string? stepText)
    {
        if (string.IsNullOrEmpty(stepText))
            return newExpression;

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
               ?? TryBuildViaRegex(newExpression, regex, stepText!)
               ?? TryBuildViaOutlinePlaceholders(newExpression, stepText!)
               ?? newExpression;
    }

    /// <summary>
    /// Extracts captured parameter values by matching <paramref name="regex"/> against
    /// <paramref name="stepText"/> and injects them into the parameter slots of
    /// <paramref name="newExpression"/>, via <see cref="StepExpressionParameters.ReplaceSlotsWithValues"/>
    /// — the same slot model <see cref="TryBuildViaOutlinePlaceholders"/> uses, rather than a
    /// second, independent scan for slot boundaries. An optional group that did not take part in
    /// the match fills its slot with an empty value. Returns <c>null</c> when the regex is
    /// absent, does not match, or has no parameter slots, so the caller can try another
    /// strategy.
    /// </summary>
    private static string? TryBuildViaRegex(string newExpression, Regex? regex, string stepText)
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
        var capturedValues = new List<string>(slotGroupNumbers.Count);
        foreach (var groupNumber in slotGroupNumbers)
        {
            var group = match.Groups[groupNumber];
            capturedValues.Add(group.Success ? group.Value : string.Empty);
        }

        var result = StepExpressionParameters.ReplaceSlotsWithValues(newExpression, capturedValues);
        return result.Length > 0 ? result : null;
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

        var oldSegments = StepExpressionParameters.StaticSegments(oldExpression!);
        var newSegments = StepExpressionParameters.StaticSegments(newExpression);

        // Same parameter count (⇒ same number of static segments) is required to map positions.
        if (oldSegments.Count != newSegments.Count)
            return null;

        // No parameters: the step text is fully static; the renamed text is the new expression.
        if (oldSegments.Count == 1)
            return newExpression;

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
        return StepExpressionParameters.ReplaceSlotsWithValues(newExpression, stepPlaceholders);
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
    /// placed by the unedited text around it instead (see <see cref="LocateEmptyValue"/>).
    /// </summary>
    public static string? DeriveExpressionFromEditedText(string oldExpression, string oldStepText, string newStepText)
    {
        var oldSegments = StepExpressionParameters.StaticSegments(oldExpression);

        // No parameters: the whole step text is static, so it becomes the new expression as-is.
        if (oldSegments.Count == 1)
            return newStepText;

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

        var result = new StringBuilder();
        for (int i = 0; i < newSegments.Count; i++)
        {
            result.Append(newSegments[i]);
            if (i < slots.Count)
                result.Append(slots[i]);
        }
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
