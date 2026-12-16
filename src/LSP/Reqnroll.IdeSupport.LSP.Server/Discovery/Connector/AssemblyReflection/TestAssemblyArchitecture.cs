using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;

/// <summary>
/// Reads the PE headers of a test assembly, and of the binding assemblies its configuration names, to
/// tell whether binding discovery needs a 32-bit connector process.
/// </summary>
internal static class TestAssemblyArchitecture
{
    private enum Bitness
    {
        /// <summary>Loads into either process, or could not be read.</summary>
        Any,
        /// <summary>An x86 image (<c>PlatformTarget=x86</c>): only a 32-bit process can load it.</summary>
        X86Only,
        /// <summary>An x64 or ARM64 image: only a 64-bit process can load it.</summary>
        X64Only
    }

    /// <summary>
    /// Returns <see langword="true"/> when binding discovery has to run in a 32-bit process: the test
    /// assembly is built for x86, or it can run in either process but a binding assembly named in the
    /// configuration file is built for x86.
    /// </summary>
    /// <param name="testAssemblyPath">The project's built test assembly.</param>
    /// <param name="configFilePath">The <c>reqnroll.json</c> handed to the connector, or <see langword="null"/> when there is none.</param>
    /// <remarks>
    /// An AnyCPU assembly is also an I386 image, but is not marked <see cref="CorFlags.Requires32Bit"/>.
    /// AnyCPU with "Prefer 32-bit" sets <see cref="CorFlags.Requires32Bit"/> together with
    /// <see cref="CorFlags.Prefers32Bit"/> (what <c>corflags</c> reports as 32BITPREFERRED, not
    /// 32BITREQUIRED); it still loads into a 64-bit process, so it counts as "either". A test assembly that
    /// is x64 or ARM64 can never run in a 32-bit process, so it never selects one. A file that is missing,
    /// locked or not a managed assembly counts as "either": the caller then keeps the default process.
    /// </remarks>
    public static bool RequiresX86Process(string? testAssemblyPath, string? configFilePath = null)
    {
        switch (Classify(testAssemblyPath))
        {
            case Bitness.X86Only: return true;
            case Bitness.X64Only: return false;
        }

        // Reqnroll loads a binding assembly by name through the test assembly's application base,
        // which is the folder the test assembly was built into.
        var folder = string.IsNullOrEmpty(testAssemblyPath) ? null : Path.GetDirectoryName(testAssemblyPath);
        if (string.IsNullOrEmpty(folder))
            return false;

        return BindingAssemblyFiles(configFilePath, folder).Any(file => Classify(file) == Bitness.X86Only);
    }

    private static Bitness Classify(string? assemblyPath)
    {
        if (string.IsNullOrEmpty(assemblyPath))
            return Bitness.Any;

        try
        {
            using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);
            var headers = peReader.PEHeaders;
            var corFlags = headers.CorHeader?.Flags;
            if (corFlags is null)
                return Bitness.Any;

            if (headers.CoffHeader.Machine is Machine.Amd64 or Machine.Arm64)
                return Bitness.X64Only;

            return headers.CoffHeader.Machine == Machine.I386
                   && (corFlags.Value & CorFlags.Requires32Bit) != 0
                   && (corFlags.Value & CorFlags.Prefers32Bit) == 0
                ? Bitness.X86Only
                : Bitness.Any;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return Bitness.Any;
        }
    }

    /// <summary>
    /// The files in <paramref name="folder"/> that the <c>bindingAssemblies</c> (or the SpecFlow-style
    /// <c>stepAssemblies</c>) entries of the configuration file refer to, for the names that exist there.
    /// </summary>
    private static IEnumerable<string> BindingAssemblyFiles(string? configFilePath, string folder)
    {
        foreach (var name in BindingAssemblyNames(configFilePath))
        {
            foreach (var extension in new[] { ".dll", ".exe" })
            {
                var file = Path.Combine(folder, name + extension);
                if (File.Exists(file))
                {
                    yield return file;
                    break;
                }
            }
        }
    }

    private static IEnumerable<string> BindingAssemblyNames(string? configFilePath)
    {
        if (string.IsNullOrEmpty(configFilePath))
            yield break;

        List<string> names = [];
        try
        {
            var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
            using var document = JsonDocument.Parse(File.ReadAllBytes(configFilePath), options);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                yield break;

            foreach (var section in document.RootElement.EnumerateObject())
            {
                if (!section.Name.Equals("bindingAssemblies", StringComparison.OrdinalIgnoreCase) &&
                    !section.Name.Equals("stepAssemblies", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (section.Value.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var entry in section.Value.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (var property in entry.EnumerateObject())
                        if (property.Name.Equals("assembly", StringComparison.OrdinalIgnoreCase) &&
                            property.Value.ValueKind == JsonValueKind.String &&
                            SimpleName(property.Value.GetString()) is { } name)
                            names.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            yield break;
        }

        foreach (var name in names)
            yield return name;
    }

    /// <summary>
    /// The simple name of an assembly name such as <c>MyBindings, Version=1.0.0.0, Culture=neutral</c>, or
    /// <see langword="null"/> when it is empty or not a bare file name (it is joined onto a folder, so a name
    /// with a directory part must not be followed).
    /// </summary>
    private static string? SimpleName(string? assemblyName)
    {
        var name = assemblyName?.Split(',')[0].Trim();
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;
        return name;
    }
}
