using JetBrains.Application.BuildScript.Application.Zones;
using JetBrains.ReSharper.UnitTestFramework;

namespace Reqnroll.IdeSupport.Rider.Backend.UnitTesting;

/// <summary>
/// Loads the components in this namespace only where Rider's unit-testing zone is active, as Rider's own
/// unit-testing components are. They depend on unit-test services (the element store and repository, the result
/// manager) that only that zone provides. Without this marker they also load in Rider's lightweight backend, which
/// has no unit testing, and fail there because those dependencies are missing.
/// </summary>
[ZoneMarker]
public class ZoneMarker : IRequire<IUnitTestingZone>
{
}
