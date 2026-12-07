using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;

namespace SpawnDev.Hive
{
    /// <summary>What a peer's host reports for its advert.</summary>
    /// <param name="Backend">Its backend string.</param>
    /// <param name="BudgetBytes">Its model budget.</param>
    /// <param name="Resident">Its resident models (loading ones included).</param>
    /// <param name="Cached">Keys of models on its disk or OPFS.</param>
    /// <param name="QueueDepth">Requests queued plus active on the whole peer.</param>
    /// <param name="MeasuredSecondsPerRequest">Measured seconds per request, by skill key.</param>
    /// <param name="SpeedFactor">Speed relative to a reference device (1.0) for skills without a measured time: such a skill is estimated
    /// at the demand's expected seconds (reference-device seconds) / SpeedFactor.</param>
    /// <param name="PluggedIn">Mains power.</param>
    /// <param name="FailedSkills">Skills whose last load failed.</param>
    /// <param name="DeviceId">The physical device this host's models live on (stable per machine and accelerator, e.g. a hash of the
    /// machine id and the GPU's PCI id). Hosts on one device share it (finding F). Null: this host is its own device.</param>
    /// <param name="DeviceTotalBytes">The device's whole model memory (0 = unknown).</param>
    /// <param name="DeviceFreeBytes">Device-wide free memory, every process counted, where the backend reports it (CUDA); -1 = unknown.</param>
    /// <param name="SupportsSetBudget">True when <see cref="IHiveSkillHost.SetBudgetAsync"/> applies the budget to the host's residency.
    /// Until a host has a share it should advertise a configured share of a shared device, never the whole card.</param>
    public sealed record HiveHostState(string Backend, long BudgetBytes, IReadOnlyList<HiveResidentModel> Resident, IReadOnlyList<string> Cached, int QueueDepth,
        IReadOnlyDictionary<string, double> MeasuredSecondsPerRequest, double SpeedFactor, bool PluggedIn, IReadOnlyList<string> FailedSkills,
        string? DeviceId = null, long DeviceTotalBytes = 0, long DeviceFreeBytes = -1, bool SupportsSetBudget = false);

    /// <summary>The outcome of a directive on the host.</summary>
    /// <param name="Status">Ready, Failed or Refused.</param>
    /// <param name="Reason">Why it failed or was refused.</param>
    /// <param name="Needs">For a refusal: the models the host would have had to drop.</param>
    public sealed record HiveHostResult(HiveAckStatus Status, string Reason = "", IReadOnlyList<string>? Needs = null);

    /// <summary>
    /// A peer's side of the hive (PLAN-Hive, M2 design): what consumers implement. SpawnDev.AI implements it over its /ai/hive routes;
    /// tests use a timed host with the same rules (one gate per peer, leases block eviction, a request for an unloaded skill is refused).
    /// </summary>
    public interface IHiveSkillHost
    {
        /// <summary>The host's current state, for the advert.</summary>
        Task<HiveHostState> GetStateAsync();

        /// <summary>
        /// Loads the skill's <paramref name="models"/>. With <paramref name="mayEvict"/> null (omitted) the host loads normally and
        /// may drop idle models itself (reporting them); with a list it may drop only those, and refuses with the models it would
        /// need otherwise (Data's finding A and interim contract).
        /// </summary>
        Task<HiveHostResult> LoadAsync(HiveSkill skill, IReadOnlyList<string> models, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken cancellationToken);

        /// <summary>Unloads the listed models of the skill (never a model with requests in flight).</summary>
        Task<HiveHostResult> UnloadAsync(string skillKey, IReadOnlyList<string> models);

        /// <summary>
        /// Sets the host's model budget: its share of a device it shares with other hosts (finding F). The host enforces it on its own
        /// residency (SpawnDev.AI: ModelResidency.BudgetBytes). The default refuses; a host that implements it also sets
        /// <see cref="HiveHostState.SupportsSetBudget"/>.
        /// </summary>
        Task<HiveHostResult> SetBudgetAsync(long budgetBytes) => Task.FromResult(new HiveHostResult(HiveAckStatus.Refused, "this host does not apply budgets"));

        /// <summary>
        /// Whether this host could serve <paramref name="skill"/> for its OWN requests right now even though the planner did not place it
        /// here (Lore, 2026-11-30): then the router counts this device as a candidate, at zero transfer, so a large request stays local
        /// when that is cheaper. Default false: a Sum host (SpawnDev.AI) does not hold an unplaced model and would refuse. A Turns host
        /// that loads at run time (SpawnGen) returns true when the models are cached and each fits its budget.
        /// </summary>
        bool CanServeLocally(HiveSkill skill) => false;

        /// <summary>Raised when the state changed (a load finished, an eviction, telemetry moved), so the peer re-advertises.</summary>
        event Action? Changed;
    }
}
