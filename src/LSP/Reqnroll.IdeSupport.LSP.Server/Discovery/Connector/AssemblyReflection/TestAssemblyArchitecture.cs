using System.Reflection.PortableExecutable;

namespace Reqnroll.IdeSupport.LSP.Server.Discovery.Connector.AssemblyReflection;

/// <summary>
/// Reads the PE headers of a managed assembly to tell whether it can only be loaded into a
/// 32-bit process.
/// </summary>
internal static class TestAssemblyArchitecture
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="assemblyPath"/> is a managed assembly
    /// built for x86 (<c>PlatformTarget=x86</c>), i.e. one a 64-bit process cannot load.
    /// </summary>
    /// <remarks>
    /// An AnyCPU assembly is also an I386 image, but is not marked <see cref="CorFlags.Requires32Bit"/>.
    /// AnyCPU with "Prefer 32-bit" sets <see cref="CorFlags.Requires32Bit"/> together with
    /// <see cref="CorFlags.Prefers32Bit"/> (what <c>corflags</c> reports as 32BITPREFERRED, not
    /// 32BITREQUIRED); it still loads into a 64-bit process, so it is reported as not x86-only.
    /// Returns <see langword="false"/> when the file is missing, locked, or not a managed assembly:
    /// the caller then keeps the default process.
    /// </remarks>
    public static bool RequiresX86Process(string? assemblyPath)
    {
        if (string.IsNullOrEmpty(assemblyPath))
            return false;

        try
        {
            using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);
            var headers = peReader.PEHeaders;
            return headers.CoffHeader.Machine == Machine.I386
                   && headers.CorHeader is { } corHeader
                   && (corHeader.Flags & CorFlags.Requires32Bit) != 0
                   && (corHeader.Flags & CorFlags.Prefers32Bit) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }
}
