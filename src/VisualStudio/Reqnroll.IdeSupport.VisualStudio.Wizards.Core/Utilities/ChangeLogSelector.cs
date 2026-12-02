namespace Reqnroll.IdeSupport.VisualStudio.Wizards.Utilities;

/// <summary>
/// Picks the part of the bundled release notes that an upgrade dialog shows: the versions released after
/// the one that was installed, up to and including the one now installed.
/// </summary>
/// <remarks>
/// The release notes are made from the repository's Keep a Changelog file, so each version starts with a
/// <c>## [2026.3] - 2026-11-30</c> heading (or <c>## [Unreleased]</c> before a release) and the file ends with
/// <c>[2026.3]: https://…</c> link definitions. Version headings carry only the major and minor part of the
/// extension version, so the build number of an installed version is ignored when the two are compared.
/// </remarks>
public static class ChangeLogSelector
{
    private const string Unreleased = "Unreleased";

    private static readonly Regex VersionHeadingRe = new(@"^## \[(?<version>[^\]]+)\](?<rest>[^\r\n]*)", RegexOptions.Multiline);
    private static readonly Regex LinkDefinitionRe = new(@"^\[[^\]]+\]:[^\r\n]*(\r?\n|$)", RegexOptions.Multiline);

    /// <summary>
    /// Returns the release notes of the versions after <paramref name="oldVersion"/> up to <paramref name="newVersion"/>,
    /// with the version headings as plain text (<c>## 2026.3 - 2026-11-30</c>) and without the link definitions.
    /// </summary>
    /// <param name="changeLog">The bundled release notes.</param>
    /// <param name="newVersion">The installed extension version, such as <c>2026.3.1700</c>.</param>
    /// <param name="oldVersion">The previously installed version, or <see langword="null"/> when unknown.</param>
    /// <returns>
    /// The selected versions, newest first. <c>[Unreleased]</c> stands for <paramref name="newVersion"/> when the notes
    /// have no heading for it, as in a local build. When no version is in the range, as after an update that only
    /// changed the build number, the notes of <paramref name="newVersion"/> itself. An empty string when the notes
    /// have neither, and every version when <paramref name="newVersion"/> cannot be read.
    /// </returns>
    public static string Select(string changeLog, string newVersion, string? oldVersion)
    {
        if (string.IsNullOrEmpty(changeLog)) return string.Empty;

        var sections = Split(changeLog);
        if (sections.Count == 0) return string.Empty;

        var newMajorMinor = ToMajorMinor(newVersion);
        if (newMajorMinor is null) return Join(sections);
        var oldMajorMinor = ToMajorMinor(oldVersion);

        var hasNewVersionHeading = sections.Any(s => s.Version == newMajorMinor);
        Version? EffectiveVersion(Section s) =>
            s.Version ?? (s.IsUnreleased && !hasNewVersionHeading ? newMajorMinor : null);

        var selected = sections
            .Where(s => EffectiveVersion(s) is { } v && v <= newMajorMinor && (oldMajorMinor is null || v > oldMajorMinor))
            .ToList();
        if (selected.Count == 0)
            selected = sections.Where(s => EffectiveVersion(s) == newMajorMinor).ToList();

        return Join(selected);
    }

    private static List<Section> Split(string changeLog)
    {
        var text = LinkDefinitionRe.Replace(changeLog, string.Empty);
        var headings = VersionHeadingRe.Matches(text).Cast<Match>().ToList();
        var sections = new List<Section>(headings.Count);
        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];
            var end = i + 1 < headings.Count ? headings[i + 1].Index : text.Length;
            var name = heading.Groups["version"].Value;
            var body = text.Substring(heading.Index + heading.Length, end - heading.Index - heading.Length);
            sections.Add(new Section(
                $"## {name}{heading.Groups["rest"].Value}{body.TrimEnd()}",
                name == Unreleased,
                Version.TryParse(name, out var version) ? ToMajorMinor(version) : null));
        }
        return sections;
    }

    private static string Join(IEnumerable<Section> sections) =>
        string.Join(Environment.NewLine + Environment.NewLine, sections.Select(s => s.Text));

    private static Version? ToMajorMinor(string? version) =>
        Version.TryParse(version, out var parsed) ? ToMajorMinor(parsed) : null;

    private static Version ToMajorMinor(Version version) => new(version.Major, version.Minor);

    private sealed class Section
    {
        public Section(string text, bool isUnreleased, Version? version)
        {
            Text = text;
            IsUnreleased = isUnreleased;
            Version = version;
        }

        public string Text { get; }
        public bool IsUnreleased { get; }
        public Version? Version { get; }
    }
}
