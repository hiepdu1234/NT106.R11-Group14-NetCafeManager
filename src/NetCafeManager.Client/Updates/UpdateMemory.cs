namespace NetCafeManager.Client.Updates;

internal sealed record InstalledVersion(string Version, string Sha256);

/// <summary>A new program that has been started but not yet proved itself.</summary>
/// <param name="From">What to keep for going back, or null for the program installed by hand.</param>
internal sealed record UpdateTrial(
    long RolloutId,
    InstalledVersion To,
    InstalledVersion? From,
    string MinimumVersion);

/// <summary>How a rollout ended on this machine, kept until the server has taken note.</summary>
internal sealed record UpdateOutcome(long RolloutId, string State, string? ErrorCode);

/// <summary>What the machine remembers about updates between two starts.</summary>
/// <param name="BaseVersion">
/// Version of the program installed by hand. When another one is found there, a person has
/// replaced it, and everything installed before no longer counts.
/// </param>
/// <param name="Current">Started instead of the program installed by hand; null for none.</param>
/// <param name="Prepared">Checked and unpacked, waiting for a quiet moment.</param>
/// <param name="MinimumVersion">Nothing older is ever installed again.</param>
internal sealed record UpdateMemory(
    string? BaseVersion = null,
    InstalledVersion? Current = null,
    InstalledVersion? Previous = null,
    InstalledVersion? Prepared = null,
    string? MinimumVersion = null,
    UpdateTrial? Trial = null,
    UpdateOutcome? Outcome = null);
