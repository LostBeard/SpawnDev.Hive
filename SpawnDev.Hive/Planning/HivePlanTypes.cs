namespace SpawnDev.Hive.Planning
{
    /// <summary>How a skill's models must fit on a peer (PLAN-Hive, M2 design, Lore's input).</summary>
    public enum HiveFitMode
    {
        /// <summary>The models stay resident together (SpawnDev.AI): the bytes still missing must fit the free budget, after any named evictions.</summary>
        Sum,
        /// <summary>The host loads the models in turns and evicts for itself (SpawnGen on a small card): each model must fit the budget alone.</summary>
        Turns,
    }

    /// <summary>One model a skill needs.</summary>
    /// <param name="Key">The model's identity: its content id where known (SpawnGen's sha256), otherwise the host's resolved id (SpawnDev.AI's assignment id).</param>
    /// <param name="Bytes">Expected bytes when resident.</param>
    public sealed record HiveModel(string Key, long Bytes);

    /// <summary>A placement unit: a set of models that must be on ONE peer, with how they fit and an optional backend requirement.</summary>
    /// <param name="Key">The skill's id exactly as hosts report it.</param>
    /// <param name="Models">The models, all placed on the same peer.</param>
    /// <param name="FitMode">How the models must fit.</param>
    /// <param name="RequiredBackend">When set, only a peer whose backend string equals it can serve the skill (byte-identical results).</param>
    public sealed record HiveSkill(string Key, IReadOnlyList<HiveModel> Models, HiveFitMode FitMode = HiveFitMode.Sum, string? RequiredBackend = null);

    /// <summary>A resident model's state on a peer.</summary>
    public enum HiveModelState
    {
        /// <summary>Loaded and serving.</summary>
        Ready,
        /// <summary>Being loaded: counted as resident and never evicted (Data's finding C).</summary>
        Loading,
    }

    /// <summary>A model resident on a peer, as its advert reports it.</summary>
    /// <param name="Key">The model's key.</param>
    /// <param name="Bytes">Its bytes.</param>
    /// <param name="State">Ready or loading.</param>
    /// <param name="Pinned">Pinned models are never evicted by the planner.</param>
    /// <param name="Leases">Requests in flight; a model with leases is never evicted.</param>
    /// <param name="LastUsedMs">When it was last used (the peer's monotonic milliseconds); lower is older, evicted first.</param>
    public sealed record HiveResidentModel(string Key, long Bytes, HiveModelState State = HiveModelState.Ready, bool Pinned = false, int Leases = 0, long LastUsedMs = 0);

    /// <summary>One online peer, from its advert and telemetry.</summary>
    /// <param name="PeerId">The peer's id (its device key in hex); also the final tie-break.</param>
    /// <param name="Backend">Its backend string (SpawnGen's <c>AcceleratorType/Name</c>).</param>
    /// <param name="BudgetBytes">Its model budget.</param>
    /// <param name="Resident">Its resident models.</param>
    /// <param name="Cached">Keys of models on its disk or OPFS (no download needed).</param>
    /// <param name="QueueDepth">Requests queued plus active on the WHOLE peer, all skills (one decode gate per peer: Data's finding B).</param>
    /// <param name="MeasuredSecondsPerRequest">Telemetry: measured seconds per request, by skill key.</param>
    /// <param name="SpeedFactor">Relative speed used until telemetry exists (1 = the demand's expected seconds).</param>
    /// <param name="PluggedIn">Mains power (preferred over battery on a tie).</param>
    /// <param name="DeviceId">The physical device this host's models live on (Data's finding F). Hosts sharing a DeviceId (two apps on one
    /// GPU) share <paramref name="DeviceTotalBytes"/>: the planner splits it between them. Null: this host is its own device.</param>
    /// <param name="DeviceTotalBytes">The device's whole model memory (0 = unknown: the host's budget is used alone).</param>
    /// <param name="SupportsSetBudget">The host applies a SetBudget directive to its own residency (advertised feature "set-budget").
    /// Otherwise the planner plans within min(advertised budget, share) and sends no SetBudget.</param>
    public sealed record HivePeerState(string PeerId, string Backend, long BudgetBytes, IReadOnlyList<HiveResidentModel> Resident, IReadOnlyCollection<string> Cached,
        int QueueDepth = 0, IReadOnlyDictionary<string, double>? MeasuredSecondsPerRequest = null, double SpeedFactor = 1.0, bool PluggedIn = true,
        string? DeviceId = null, long DeviceTotalBytes = 0, bool SupportsSetBudget = false);

    /// <summary>Demand for a skill, from the routers' reports.</summary>
    /// <param name="Skill">The skill.</param>
    /// <param name="RequestsPerSecond">Recent request rate; zero or a missing entry means no demand.</param>
    /// <param name="ExpectedSecondsPerRequest">Expected seconds per request on a speed-1 peer, used until a peer has telemetry.</param>
    public sealed record HiveSkillDemand(HiveSkill Skill, double RequestsPerSecond, double ExpectedSecondsPerRequest);

    /// <summary>Everything the planner sees.</summary>
    /// <param name="Peers">The ONLINE peers. A peer that left is simply absent, so its placements are dropped.</param>
    /// <param name="Demand">Demand per skill.</param>
    /// <param name="CurrentPlacement">The last plan's placement: skill key to peer ids.</param>
    /// <param name="Retiring">The last plan's retiring entries (unplaced, not yet unloaded because busy): skill key to peer ids.</param>
    /// <param name="Unusable">(peer, skill) pairs that refused or failed a load recently; never chosen.</param>
    /// <param name="PartialView">
    /// The coordinator has not yet seen every member it may have to share a device with (HiveNode: a registry member that has not
    /// advertised since the coordinator's term began, within <see cref="HiveNodeOptions.PartialViewGrace"/>). Then no host's share
    /// grows above what it already advertises (or holds), and no placement grows a share: a member not yet seen may be on the same
    /// device with its own budget in force, so a grown share could over-commit it (Data's 3-machine M2, 2026-12-01: a member that
    /// planned before meeting anyone gave itself the whole device while another host held half of it).
    /// </param>
    /// <param name="UnseenMembers">The members the coordinator had not seen when it planned (for logs and gates; empty when whole).</param>
    public sealed record HiveSnapshot(IReadOnlyList<HivePeerState> Peers, IReadOnlyList<HiveSkillDemand> Demand,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? CurrentPlacement = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? Retiring = null,
        IReadOnlyCollection<(string PeerId, string SkillKey)>? Unusable = null, bool PartialView = false, IReadOnlyList<string>? UnseenMembers = null)
    {
        /// <summary>
        /// Skills that were given another's place on a peer (<see cref="HivePlan.MadeRoom"/>) not long ago. Their models stay there after the last
        /// request, and no skill's further copy takes the place back. A skill that has no peer at all still may.
        /// </summary>
        public IReadOnlyCollection<(string PeerId, HiveSkill Skill)>? Held { get; init; }

        /// <summary>
        /// (peer, skill key) pairs of <see cref="CurrentPlacement"/> that this plan leaves as they are, because the coordinator is new and has
        /// not heard yet what the peer holds (it need not be in <see cref="Peers"/>) or whether the skill is still asked for.
        /// </summary>
        public IReadOnlyCollection<(string PeerId, string SkillKey)>? Presumed { get; init; }
    }

    /// <summary>What a directive asks a peer to do.</summary>
    public enum HiveDirectiveKind
    {
        /// <summary>Load the skill's models (it may drop only the models named in <see cref="HiveDirective.MayEvict"/>).</summary>
        Load,
        /// <summary>Unload the listed models of the skill.</summary>
        Unload,
        /// <summary>Set the host's model budget to <see cref="HiveDirective.BudgetBytes"/> (its share of a shared device; finding F).</summary>
        SetBudget,
    }

    /// <summary>A directive for one peer.</summary>
    /// <param name="PeerId">The peer.</param>
    /// <param name="Kind">Load or unload.</param>
    /// <param name="SkillKey">The skill.</param>
    /// <param name="Models">The model keys to load (those missing) or unload (those no other placed skill there needs).</param>
    /// <param name="MayEvict">For a Load that needs room: the only models the host may drop (Data's finding A). NULL (omitted on the wire) when the
    /// planner names no victims: the host loads normally and reports any eviction its own residency makes (Data's interim contract,
    /// 2026-11-30: SpawnDev.AI refuses any mayEvict with 501 until ML can constrain victims). An empty list will mean "drop nothing" once
    /// hosts support it; the planner does not send it yet.</param>
    /// <param name="BudgetBytes">For SetBudget: the host's new budget.</param>
    public sealed record HiveDirective(string PeerId, HiveDirectiveKind Kind, string SkillKey, IReadOnlyList<string> Models, IReadOnlyList<string>? MayEvict, long BudgetBytes = 0);

    /// <summary>The planner's output.</summary>
    /// <param name="Placement">Skill key to peer ids, best first: where routers send new requests.</param>
    /// <param name="Retiring">Skill key to peer ids no longer placed but still busy: unloaded by a later plan once idle.</param>
    /// <param name="Directives">SetBudget first, then unloads, then loads, in a deterministic order.</param>
    /// <param name="PartialView">The snapshot's <see cref="HiveSnapshot.PartialView"/>: shares were capped, nothing grew.</param>
    /// <param name="UnseenMembers">The snapshot's unseen members. Non-empty with PartialView false means the grace ran out with them
    /// still unseen, and shares may have grown without them.</param>
    public sealed record HivePlan(IReadOnlyDictionary<string, IReadOnlyList<string>> Placement, IReadOnlyDictionary<string, IReadOnlyList<string>> Retiring,
        IReadOnlyList<HiveDirective> Directives, bool PartialView = false, IReadOnlyList<string>? UnseenMembers = null)
    {
        /// <summary>
        /// Skill key to (peer id to seconds per request) for every placed pair: the service time the planner used for that peer
        /// (its measured time for the skill, else a same-device host's, else the demand's expected time over its SpeedFactor).
        /// Routers weigh their picks with it and report it (<see cref="HiveRoute.Candidates"/>).
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? SecondsPerRequest { get; init; }

        /// <summary>
        /// Skill key to (peer id to seconds until ready): for every placed pair, the time to get the skill's models into memory on that
        /// peer as its advert stood when planned (0 resident; <see cref="HivePlannerOptions.LoadSecondsPerGB"/> on disk or loading;
        /// <see cref="HivePlannerOptions.DownloadSecondsPerGB"/> not on disk). Routers add it to their estimate
        /// (<see cref="HiveRouteEstimate.ReadySeconds"/>), so a peer that must first download the weights is not picked as if it held them.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? ReadySeconds { get; init; }

        /// <summary>
        /// Peers where another skill's further copy gave way in this plan, and the skill it was for. That skill is placed there now, or by a later
        /// plan when the peer has finished what it is answering.
        /// </summary>
        public IReadOnlyList<(string PeerId, HiveSkill Skill)> MadeRoom { get; init; } = Array.Empty<(string, HiveSkill)>();
    }

    /// <summary>Planner tuning.</summary>
    public sealed class HivePlannerOptions
    {
        /// <summary>At most this many peers per skill.</summary>
        public int MaxReplicas { get; init; } = 3;
        /// <summary>A skill at or above this request rate gets at least two peers (redundancy).</summary>
        public double HotRequestsPerSecond { get; init; } = 0.5;
        /// <summary>The share of a peer's time the replica count aims to keep busy.</summary>
        public double TargetUtilisation { get; init; } = 0.7;
        /// <summary>A placed peer keeps a skill unless it is more than this many times slower than the best alternative (no flapping).</summary>
        public double MoveFactor { get; init; } = 2.0;
        /// <summary>Seconds per GB to load a cached model into memory (the completion-time penalty for "cached, not resident").</summary>
        public double LoadSecondsPerGB { get; init; } = 2.0;
        /// <summary>Seconds per GB to download a model the peer does not have.</summary>
        public double DownloadSecondsPerGB { get; init; } = 30.0;
        /// <summary>A SetBudget is sent only when a host's share differs from its advertised budget by more than this share of the device.</summary>
        public double BudgetChangeThreshold { get; init; } = 0.05;
    }
}
