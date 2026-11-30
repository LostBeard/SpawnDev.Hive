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
    /// <param name="SpeedFactor">Relative speed until telemetry exists.</param>
    /// <param name="PluggedIn">Mains power.</param>
    /// <param name="FailedSkills">Skills whose last load failed.</param>
    public sealed record HiveHostState(string Backend, long BudgetBytes, IReadOnlyList<HiveResidentModel> Resident, IReadOnlyList<string> Cached, int QueueDepth,
        IReadOnlyDictionary<string, double> MeasuredSecondsPerRequest, double SpeedFactor, bool PluggedIn, IReadOnlyList<string> FailedSkills);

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

        /// <summary>Raised when the state changed (a load finished, an eviction, telemetry moved), so the peer re-advertises.</summary>
        event Action? Changed;
    }
}
