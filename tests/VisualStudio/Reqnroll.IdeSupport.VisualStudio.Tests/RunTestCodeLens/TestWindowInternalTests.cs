using System.Reflection;
using Reqnroll.IdeSupport.VisualStudio.RunTestCodeLens;

namespace Reqnroll.IdeSupport.VisualStudio.Tests.RunTestCodeLens;

/// <summary>
/// Tests for the late binding of Visual Studio's TestWindow.Internal assembly. The binding itself needs
/// a real VS process, so <see cref="TestWindowInternal"/>'s pure parts are exercised with a stand-in
/// type that has <c>TestMethodIdentifier</c>'s constructor shape. The assembly-reference tests guard the
/// property that makes one VSIX load on both VS 2022 and VS 2026.
/// </summary>
public class TestWindowInternalTests
{
    private static readonly Assembly VsSdkIntegration = typeof(TestWindowInternal).Assembly;

    /// <summary>Same public constructor shape as <c>Microsoft.VisualStudio.TestWindow.TestMethodIdentifier</c>.</summary>
    public sealed class FakeTestMethodIdentifier
    {
        public FakeTestMethodIdentifier(string outputFilePath, string normalizedFullyQualifiedName, string managedType, string managedMethod)
        {
            OutputFilePath = outputFilePath;
            NormalizedFullyQualifiedName = normalizedFullyQualifiedName;
            ManagedType = managedType;
            ManagedMethod = managedMethod;
        }

        public string OutputFilePath { get; }
        public string NormalizedFullyQualifiedName { get; }
        public string ManagedType { get; }
        public string ManagedMethod { get; }
    }

    public sealed class WrongShape
    {
        public WrongShape(string outputFilePath) => _ = outputFilePath;
    }

    [Fact]
    public void VSSDKIntegration_does_not_reference_TestWindow_Internal()
    {
        // Neither VS 2022 nor VS 2026 redirects this assembly, so a compile-time reference to any
        // version fails to load on the other IDE.
        VsSdkIntegration.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Should().NotContain(TestWindowInternal.AssemblySimpleName);
    }

    [Fact]
    public void VSSDKIntegration_references_TestWindow_assemblies_no_newer_than_VS_2022()
    {
        // A newer reference (e.g. 18.0.0.0, from building against an installed VS 2026) can't be
        // loaded by VS 2022, which installs 17.0.0.0.
        var testWindowReferences = VsSdkIntegration.GetReferencedAssemblies()
            .Where(a => a.Name!.StartsWith("Microsoft.VisualStudio.TestWindow", StringComparison.Ordinal))
            .ToList();

        testWindowReferences.Should().NotBeEmpty();
        testWindowReferences.Should().OnlyContain(a => a.Version! <= new Version(17, 0, 0, 0));
    }

    [Fact]
    public void ExpectedAssemblyName_uses_the_IDE_TestWindow_version_and_Microsoft_identity()
    {
        var name = TestWindowInternal.ExpectedAssemblyName(new Version(18, 0, 0, 0));

        name.FullName.Should().Be("Microsoft.VisualStudio.TestWindow.Internal, Version=18.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
    }

    [Fact]
    public void CreateIdentifierArray_builds_a_typed_array_with_the_method_values_in_constructor_order()
    {
        var type = typeof(FakeTestMethodIdentifier);
        var methods = new[]
        {
            RunTestMethodId.Create(@"C:\out\Specs.dll", "Specs.CalculatorFeature", "AddTwoNumbers"),
            RunTestMethodId.Create(@"C:\out\Specs.dll", "Specs.CalculatorFeature", "SubtractTwoNumbers"),
        };

        var array = TestWindowInternal.CreateIdentifierArray(type, TestWindowInternal.FindIdentifierConstructor(type), methods);

        array.Should().BeOfType<FakeTestMethodIdentifier[]>();
        var identifiers = (FakeTestMethodIdentifier[])array;
        identifiers.Should().HaveCount(2);
        identifiers[0].OutputFilePath.Should().Be(@"C:\out\Specs.dll");
        identifiers[0].NormalizedFullyQualifiedName.Should().Be("Specs.CalculatorFeature.AddTwoNumbers");
        identifiers[0].ManagedType.Should().Be("Specs.CalculatorFeature");
        identifiers[0].ManagedMethod.Should().Be("AddTwoNumbers");
        identifiers[1].ManagedMethod.Should().Be("SubtractTwoNumbers");
    }

    [Fact]
    public void FindIdentifierConstructor_reports_a_changed_shape_as_a_missing_member()
    {
        // RunTestOutcomeBridge.HandleFailure treats MissingMemberException as a permanent shape change.
        var act = () => TestWindowInternal.FindIdentifierConstructor(typeof(WrongShape));

        act.Should().Throw<MissingMethodException>();
    }

    [Fact]
    public void RunTestMethodId_equality_matches_TestMethodIdentifier()
    {
        var a = RunTestMethodId.Create(@"C:\Out\Specs.dll", "Specs.CalculatorFeature", "AddTwoNumbers");
        var samePathDifferentCase = RunTestMethodId.Create(@"c:\out\specs.dll", "Specs.CalculatorFeature", "AddTwoNumbers");
        var differentMethodCase = RunTestMethodId.Create(@"C:\Out\Specs.dll", "Specs.CalculatorFeature", "addTwoNumbers");

        a.Should().Be(samePathDifferentCase);
        a.GetHashCode().Should().Be(samePathDifferentCase.GetHashCode());
        a.Should().NotBe(differentMethodCase);
        new[] { a, samePathDifferentCase, differentMethodCase }.Distinct().Should().HaveCount(2);
    }
}
