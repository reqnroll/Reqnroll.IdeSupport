#nullable enable

using System;

namespace Reqnroll.IdeSupport.VisualStudio.RunTestCodeLens;

/// <summary>
/// Identifies one generated test method a Run CodeLens acts on. It carries the same four values as
/// Test Explorer's own <c>Microsoft.VisualStudio.TestWindow.TestMethodIdentifier</c>, which this
/// extension can't reference at compile time (see <see cref="TestWindowInternal"/>);
/// <see cref="TestWindowInternal.CreateTestMethodIdentifier"/> converts it when VS needs the real one.
/// </summary>
/// <remarks>
/// Equality matches <c>TestMethodIdentifier</c>'s for identifiers that have a type and method, as these
/// always do: the output path is compared case-insensitively, the type and method names ordinally. The
/// fully qualified name is derived from the type and method, so it takes no part.
/// </remarks>
internal sealed record RunTestMethodId(string OutputFilePath, string FullyQualifiedName, string ManagedType, string ManagedMethod)
{
    public static RunTestMethodId Create(string outputFilePath, string declaringTypeFullName, string methodName)
        => new(outputFilePath, $"{declaringTypeFullName}.{methodName}", declaringTypeFullName, methodName);

    public bool Equals(RunTestMethodId? other)
        => other is not null
           && string.Equals(OutputFilePath, other.OutputFilePath, StringComparison.OrdinalIgnoreCase)
           && string.Equals(ManagedType, other.ManagedType, StringComparison.Ordinal)
           && string.Equals(ManagedMethod, other.ManagedMethod, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(OutputFilePath);
}
