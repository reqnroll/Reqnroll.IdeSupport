// Compile-only declarations matching Visual Studio's Microsoft.VisualStudio.TestWindow.Interfaces.dll
// (taken from VS 17.14's copy, assembly version 17.0.0.0). See the project file for why this exists
// and the rules for editing it. Nothing here is ever executed: at runtime the IDE's own assembly is
// bound in its place.

using System.Collections.Generic;
using System.Xml.XPath;

namespace Microsoft.VisualStudio.TestWindow.Extensibility;

/// <summary>Lets an extension add to the runsettings of each Test Explorer request. Declared in full: VSSDKIntegration implements it.</summary>
public interface IRunSettingsService
{
    string Name { get; }

    IXPathNavigable AddRunSettings(IXPathNavigable inputRunSettingDocument, IRunSettingsConfigurationInfo configurationInfo, ILogger log);
}

/// <summary>Describes the Test Explorer request a runsettings document is being built for.</summary>
public interface IRunSettingsConfigurationInfo
{
    string ResultsDirectory { get; }

    string SolutionDirectory { get; }

    IEnumerable<ITestContainer> TestContainers { get; }

    RunSettingConfigurationInfoState RequestState { get; }
}

/// <summary>
/// A test container (typically a test assembly). Declares only <see cref="Source"/>: the real
/// interface has more members, whose types live in other VS assemblies, and VSSDKIntegration only
/// reads this one and never implements the interface.
/// </summary>
public interface ITestContainer
{
    string Source { get; }
}

/// <summary>Writes to the Tests output pane.</summary>
public interface ILogger
{
    void Log(MessageLevel messageLevel, string message);

    void Clear();
}

public enum MessageLevel
{
    None = 0,
    Error = 1,
    Warning = 2,
    Informational = 3,
    Diagnostic = 4,
    Trace = 5,
}

public enum RunSettingConfigurationInfoState
{
    None = 0,
    Discovery = 1,
    Execution = 2,
}
