using Reqnroll.IdeSupport.Common.Configuration.Model;

namespace Reqnroll.IdeSupport.Common.ProjectSystem.Configuration;

/// <summary>A loaded configuration and the sources it was loaded from.</summary>
/// <remarks>
/// A class, not a record: it holds an array, which a record would compare by reference. Callers
/// compare the members instead (<see cref="ConfigSources"/> by sequence, <see cref="Configuration"/>
/// by its own equality).
/// </remarks>
internal sealed class ConfigCache
{
    public ConfigCache(IdeSupportConfiguration configuration, ConfigSource[] configSources)
    {
        Configuration = configuration;
        ConfigSources = configSources;
    }

    public IdeSupportConfiguration Configuration { get; }

    public ConfigSource[] ConfigSources { get; }
}
