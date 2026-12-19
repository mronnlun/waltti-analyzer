namespace WalttiAnalyzer.Core.Models;

/// <summary>Options for the dashboard filter dropdowns.</summary>
public sealed record FacetResult(
    IReadOnlyList<FacetStop> Stops, IReadOnlyList<string> Routes, IReadOnlyList<string> Headsigns);

/// <summary>A stop option: <see cref="Value"/> is the GTFS id, <see cref="Name"/> the display name.</summary>
public sealed record FacetStop(string Value, string Name);
