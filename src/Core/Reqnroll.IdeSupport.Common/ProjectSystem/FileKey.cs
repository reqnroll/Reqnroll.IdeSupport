using System;

namespace Reqnroll.IdeSupport.Common.ProjectSystem;

/// <summary>
/// The identity of a file, built once when a path or document URI enters the server, so that every
/// map and comparison that asks "is this the same file?" gets the same answer.
/// </summary>
/// <remarks>
/// <para>
/// Paths reach the server in many spellings for one file: an upper- or lower-case drive letter,
/// forward or back slashes, <c>.</c>/<c>..</c> segments, and — for URIs — percent-encoding
/// (<c>file:///c%3A/repo/a.feature</c> from VS Code against <c>file:///C:/repo/a.feature</c> from
/// another client). A key built from any of those spellings of a local file is equal to one built
/// from any other.
/// </para>
/// <para>
/// Paths are canonicalised with <see cref="PathUtils.NormalizeForComparison"/>, so a path that is
/// not fully qualified on this machine — a foreign PDB path such as
/// <c>/workspaces/host-solution/Steps.cs</c> or <c>/_/Steps.cs</c> — is never rebased onto the local
/// drive; it keeps its own spelling and stays unequal to every local file.
/// </para>
/// <para>
/// Comparison is case-insensitive, with the same accepted trade-off as
/// <see cref="PathUtils.IsSamePath"/>: two files that differ only by case on a case-sensitive file
/// system share a key.
/// </para>
/// <para>
/// A URI whose scheme is not <c>file</c> (<c>untitled:</c>, <c>git:</c>, ...) is keyed on its own
/// text and is never equal to a file-system key, even one with the same text.
/// </para>
/// <para>
/// The key only answers identity. It is not the spelling to send back to a client: a client looks a
/// document up by the URI it sent, so keep that URI alongside the key and reply with it.
/// </para>
/// </remarks>
public readonly struct FileKey : IEquatable<FileKey>
{
    private const string FileScheme = "file:";

    private readonly string? _value;
    private readonly bool _isNonFileUri;

    private FileKey(string value, bool isNonFileUri)
    {
        _value = value;
        _isNonFileUri = isNonFileUri;
    }

    /// <summary>The key of no file. Equal only to itself (and to <see langword="default"/>).</summary>
    public static FileKey Empty => default;

    /// <summary>
    /// The canonical text of the key: the normalised local path for a file, the URI text for a
    /// non-<c>file</c> URI, or an empty string for <see cref="Empty"/>. Keeps the casing of the
    /// spelling the key was built from.
    /// </summary>
    public string Value => _value ?? string.Empty;

    /// <summary>Whether this is <see cref="Empty"/>: built from a null, empty or whitespace path or URI.</summary>
    public bool IsEmpty => string.IsNullOrEmpty(_value);

    /// <summary>Whether this key names a file-system path, as opposed to a non-<c>file</c> URI or nothing.</summary>
    public bool IsFilePath => !IsEmpty && !_isNonFileUri;

    /// <summary>Builds the key of a file-system path.</summary>
    public static FileKey FromPath(string? path)
    {
        var normalized = PathUtils.NormalizeForComparison(path);
        return normalized.Length == 0 ? Empty : new FileKey(normalized, isNonFileUri: false);
    }

    /// <summary>
    /// Builds the key of a document URI. A <c>file</c> URI is decoded to its path and keyed like
    /// <see cref="FromPath"/>; any other URI is keyed on its text. Text with no URI scheme is taken
    /// to be a path.
    /// </summary>
    public static FileKey FromUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return Empty;

        if (uri!.StartsWith(FileScheme, StringComparison.OrdinalIgnoreCase))
            return FromPath(FileUriToPath(uri));

        if (HasScheme(uri))
            return new FileKey(uri, isNonFileUri: true);

        return FromPath(uri);
    }

    /// <summary>
    /// Whether this key and <paramref name="other"/> name the same file. Unlike
    /// <see cref="Equals(FileKey)"/>, <see cref="Empty"/> names no file and so matches nothing, not
    /// even another <see cref="Empty"/> — the convention of <see cref="PathUtils.IsSamePath"/>.
    /// </summary>
    public bool IsSameFile(FileKey other) => !IsEmpty && Equals(other);

    /// <inheritdoc/>
    public bool Equals(FileKey other) =>
        _isNonFileUri == other._isNonFileUri &&
        string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is FileKey other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Value);

    /// <summary>Compares two keys with <see cref="Equals(FileKey)"/>.</summary>
    public static bool operator ==(FileKey left, FileKey right) => left.Equals(right);

    /// <summary>Compares two keys with <see cref="Equals(FileKey)"/>.</summary>
    public static bool operator !=(FileKey left, FileKey right) => !left.Equals(right);

    /// <summary>Returns <see cref="Value"/>.</summary>
    public override string ToString() => Value;

    // file:///C:/a/b.cs, file:///c%3A/a/b.cs → C:/a/b.cs, c:/a/b.cs
    // file://server/share/b.cs               → //server/share/b.cs (UNC)
    // file://C:/a/b.cs (malformed)           → C:/a/b.cs
    // file:///home/me/b.cs                   → /home/me/b.cs
    private static string FileUriToPath(string uri)
    {
        var rest = uri.Substring(FileScheme.Length);
        var authority = string.Empty;
        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            rest = rest.Substring(2);
            var slash = rest.IndexOf('/');
            authority = slash < 0 ? rest : rest.Substring(0, slash);
            rest = slash < 0 ? string.Empty : rest.Substring(slash);
        }

        var path = Uri.UnescapeDataString(rest);

        // "/C:/..." — the leading slash belongs to the URI, not to the Windows path.
        if (path.Length >= 3 && path[0] == '/' && IsAsciiLetter(path[1]) && path[2] == ':')
            path = path.Substring(1);

        var decodedAuthority = Uri.UnescapeDataString(authority);
        if (decodedAuthority.Length == 2 && IsAsciiLetter(decodedAuthority[0]) && decodedAuthority[1] == ':')
            path = decodedAuthority + path; // file://C:/a.cs: a drive letter where the host belongs
        else if (decodedAuthority.Length > 0 && !string.Equals(decodedAuthority, "localhost", StringComparison.OrdinalIgnoreCase))
            path = "//" + decodedAuthority + path;

        return path;
    }

    // RFC 3986 scheme: ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ) ":". At least two characters
    // before the colon, so a Windows drive letter ("C:") is never mistaken for one.
    private static bool HasScheme(string text)
    {
        var colon = text.IndexOf(':');
        if (colon < 2 || !IsAsciiLetter(text[0]))
            return false;

        for (var i = 1; i < colon; i++)
        {
            var c = text[i];
            if (!IsAsciiLetter(c) && !(c >= '0' && c <= '9') && c != '+' && c != '-' && c != '.')
                return false;
        }
        return true;
    }

    private static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
}
