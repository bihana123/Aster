using System.Collections.Generic;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SemanticVersioning;
using SemVersion = SemanticVersioning.Version;
using SemRange = SemanticVersioning.Range;

namespace AsterTrader;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.hibanaaaaaa.aster";
    public string Name { get; init; } = "Aster Trader";
    public string Author { get; init; } = "Aster";
    public List<string>? Contributors { get; init; }
    public SemVersion Version { get; init; } = new SemVersion("1.0.1", false);
    public SemRange SptVersion { get; init; } = new SemRange("~5.0.0", false);
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemRange>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
}

