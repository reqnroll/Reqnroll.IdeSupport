#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.VisualStudio.TestWindow.Extensibility;
using Reqnroll.IdeSupport.Common.Logging;
using Reqnroll.IdeSupport.VisualStudio.Logging;

namespace Reqnroll.IdeSupport.VisualStudio.RunTestCodeLens;

/// <summary>
/// Binds Visual Studio's <c>Microsoft.VisualStudio.TestWindow.Internal</c> assembly at runtime, for the
/// Run CodeLens: its Run/Debug/Show commands hand Test Explorer an array of that assembly's
/// <c>TestMethodIdentifier</c>, and <see cref="RunTestOutcomeBridge"/> reaches Test Explorer's outcome
/// service through its internal types.
/// </summary>
/// <remarks>
/// <para>
/// The assembly can't be referenced at compile time. Its version follows the IDE (17.0.0.0 in VS 2022,
/// 18.0.0.0 in VS 2026) and neither IDE redirects other versions to its own copy; it only registers a
/// code base for its own version. An extension compiled against one version therefore fails to load
/// on the other IDE: the CodeLens host can't compose this extension's providers, so every .feature
/// CodeLens stays blank (a VSIX built where VS 2026 is installed, run in VS 2022).
/// </para>
/// <para>
/// The IDE's version is read from <c>Microsoft.VisualStudio.TestWindow.Interfaces</c>, which this
/// extension does reference (at 17.0.0.0) and which both IDEs redirect to the copy they install; the two
/// assemblies ship with the same version. An assembly already loaded into the process is preferred.
/// </para>
/// <para>
/// Binding happens once per process. If it fails, the failure is logged and every caller degrades: the
/// lens shows no Run/Debug commands and no Test Explorer outcome fallback, rather than failing to load.
/// </para>
/// </remarks>
internal static class TestWindowInternal
{
    internal const string AssemblySimpleName = "Microsoft.VisualStudio.TestWindow.Internal";
    internal const string TestMethodIdentifierTypeName = "Microsoft.VisualStudio.TestWindow.TestMethodIdentifier";
    private const string MicrosoftPublicKeyToken = "b03f5f7f11d50a3a";

    private static readonly Lazy<Binding?> LazyBinding = new(Bind, LazyThreadSafetyMode.ExecutionAndPublication);

    // Only ever used out of process, in the CodeLens ServiceHub host.
    private static IIdeSupportLogger Logger => CodeLensHostLogger.Instance;

    /// <summary>The bound assembly, or <see langword="null"/> when it could not be loaded in this process.</summary>
    public static Assembly? Assembly => LazyBinding.Value?.Assembly;

    /// <summary>Creates Test Explorer's <c>TestMethodIdentifier</c> for <paramref name="method"/>.</summary>
    /// <exception cref="TypeLoadException">The assembly or type could not be bound in this process.</exception>
    public static object CreateTestMethodIdentifier(RunTestMethodId method)
    {
        var binding = RequireBinding();
        return CreateIdentifier(binding.IdentifierConstructor, method);
    }

    /// <summary>
    /// Creates a <c>TestMethodIdentifier[]</c> (typed, not <c>object[]</c>: Test Explorer's commands
    /// receive it as that type) holding one identifier per element of <paramref name="methods"/>.
    /// </summary>
    /// <exception cref="TypeLoadException">The assembly or type could not be bound in this process.</exception>
    public static Array CreateTestMethodIdentifierArray(IReadOnlyList<RunTestMethodId> methods)
    {
        var binding = RequireBinding();
        return CreateIdentifierArray(binding.IdentifierType, binding.IdentifierConstructor, methods);
    }

    /// <summary>The identity the IDE registers for this assembly, given the version of its TestWindow assemblies.</summary>
    internal static AssemblyName ExpectedAssemblyName(Version testWindowVersion)
        => new($"{AssemblySimpleName}, Version={testWindowVersion}, Culture=neutral, PublicKeyToken={MicrosoftPublicKeyToken}");

    /// <summary>The <c>(outputFilePath, normalizedFullyQualifiedName, managedType, managedMethod)</c> constructor, the same in VS 2022 and VS 2026.</summary>
    internal static ConstructorInfo FindIdentifierConstructor(Type identifierType)
        => identifierType.GetConstructor(new[] { typeof(string), typeof(string), typeof(string), typeof(string) })
           ?? throw new MissingMethodException($"{identifierType.FullName}(string, string, string, string) constructor not found.");

    internal static object CreateIdentifier(ConstructorInfo identifierConstructor, RunTestMethodId method)
        => identifierConstructor.Invoke(new object[] { method.OutputFilePath, method.FullyQualifiedName, method.ManagedType, method.ManagedMethod });

    internal static Array CreateIdentifierArray(Type identifierType, ConstructorInfo identifierConstructor, IReadOnlyList<RunTestMethodId> methods)
    {
        var array = Array.CreateInstance(identifierType, methods.Count);
        for (var i = 0; i < methods.Count; i++)
            array.SetValue(CreateIdentifier(identifierConstructor, methods[i]), i);
        return array;
    }

    private static Binding RequireBinding()
        => LazyBinding.Value
           ?? throw new TypeLoadException($"{AssemblySimpleName} is not available in this process; see the earlier log entry for why.");

    private static Binding? Bind()
    {
        try
        {
            var assembly = FindLoadedAssembly() ?? Assembly.Load(ExpectedAssemblyName(GetIdeTestWindowVersion()));
            var identifierType = assembly.GetType(TestMethodIdentifierTypeName, throwOnError: true)!;
            var constructor = FindIdentifierConstructor(identifierType);
            Logger.LogVerbose($"TestWindowInternal: bound {assembly.FullName}");
            return new Binding(assembly, identifierType, constructor);
        }
        catch (Exception ex)
        {
            Logger.LogException(ex,
                $"TestWindowInternal: could not bind {AssemblySimpleName}; the Run CodeLens will show no Run/Debug commands and no Test Explorer outcome in this session");
            return null;
        }
    }

    private static Assembly? FindLoadedAssembly()
        => AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
        {
            var name = a.GetName();
            return string.Equals(name.Name, AssemblySimpleName, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(FormatToken(name.GetPublicKeyToken()), MicrosoftPublicKeyToken, StringComparison.OrdinalIgnoreCase);
        });

    /// <summary>
    /// The version of the IDE's own TestWindow assemblies. <see cref="ITestContainer"/>'s assembly is
    /// referenced at 17.0.0.0 and the IDE's binding redirect loads its installed copy, so the loaded
    /// version is the IDE's.
    /// </summary>
    private static Version GetIdeTestWindowVersion()
        => typeof(ITestContainer).Assembly.GetName().Version
           ?? throw new InvalidOperationException("Microsoft.VisualStudio.TestWindow.Interfaces has no version.");

    private static string FormatToken(byte[]? token)
        => token is null ? string.Empty : string.Concat(token.Select(b => b.ToString("x2")));

    private sealed record Binding(Assembly Assembly, Type IdentifierType, ConstructorInfo IdentifierConstructor);
}
