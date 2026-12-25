using SpawnDev.Hive.Planning;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>
    /// The planner's rules (PLAN-Hive, M2 design), one test per rule, each asserting the exact placement and directives. The planner
    /// is a pure function, so these need no peers; the M2 gate runs it against real Swarm sessions.
    /// </summary>
    public abstract partial class HiveTestBase
    {
        private const long GB = 1_000_000_000;

        private static HiveSkill Skill(string key, long bytes = 4 * GB) => new(key, new[] { new HiveModel(key, bytes) });

        private static HivePeerState Peer(string id, long budget = 10 * GB, IEnumerable<HiveResidentModel>? resident = null, IEnumerable<string>? cached = null,
            int queue = 0, double speed = 1.0, string backend = "cuda", IReadOnlyDictionary<string, double>? measured = null) =>
            new(id, backend, budget, (resident ?? Array.Empty<HiveResidentModel>()).ToList(), (cached ?? Array.Empty<string>()).ToList(), queue, measured, speed);

        private static HiveResidentModel Res(string key, long bytes = 4 * GB, bool pinned = false, int leases = 0, long lastUsed = 0, HiveModelState state = HiveModelState.Ready) =>
            new(key, bytes, state, pinned, leases, lastUsed);

        private static HiveSkillDemand Want(HiveSkill s, double rps = 0.1, double secs = 1.0) => new(s, rps, secs);

        private static IReadOnlyDictionary<string, IReadOnlyList<string>> Placed(params (string Skill, string[] Peers)[] p) =>
            p.ToDictionary(x => x.Skill, x => (IReadOnlyList<string>)x.Peers);

        private static string Show(HivePlan plan) =>
            "placement {" + string.Join("; ", plan.Placement.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {string.Join(",", p.Value)}")) + "} " +
            "retiring {" + string.Join("; ", plan.Retiring.Select(p => $"{p.Key}: {string.Join(",", p.Value)}")) + "} " +
            "directives [" + string.Join("; ", plan.Directives.Select(d => $"{d.Kind} {d.SkillKey}@{d.PeerId} models={string.Join(",", d.Models)} mayEvict={(d.MayEvict == null ? "omitted" : string.Join(",", d.MayEvict))}")) + "]";

        private static IReadOnlyList<string> On(HivePlan plan, string skill) => plan.Placement.TryGetValue(skill, out var p) ? p : Array.Empty<string>();

        /// <summary>
        /// 0.3.6: the plan carries the seconds per request it planned each placed pair with: a peer's measured time for the skill, else
        /// the demand's expected time over its SpeedFactor. Routers pick and report by it.
        /// </summary>
        [TestMethod]
        public void Planner_SecondsPerRequest_PerPlacedPair()
        {
            var chat = Skill("chat");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[]
            {
                Peer("fast", resident: new[] { Res("chat") }, measured: new Dictionary<string, double> { ["chat"] = 0.5 }),
                Peer("slow", resident: new[] { Res("chat") }, speed: 0.25),
            }, new[] { Want(chat, rps: 5, secs: 2) }));
            Expect(On(plan, "chat").Contains("fast") && On(plan, "chat").Contains("slow"), $"expected chat on both: {Show(plan)}");
            var s = plan.SecondsPerRequest?["chat"];
            Expect(s != null && s.Count == 2 && s["fast"] == 0.5 && s["slow"] == 8,
                $"planned seconds: fast measured 0.5, slow 2 / 0.25 = 8: {(s == null ? "none" : string.Join(", ", s))}");
        }

        /// <summary>
        /// 0.3.6-local.3: the plan carries each placed pair's seconds until ready, from the peer's ADVERT (not the plan's own Loads):
        /// on disk = LoadSecondsPerGB, not on disk = DownloadSecondsPerGB, resident = 0. Lore's two-machine run, 2026-12-07: a peer that
        /// had to download the weights was picked as if it held them.
        /// </summary>
        [TestMethod]
        public void Planner_ReadySeconds_FromTheAdvert()
        {
            var chat = Skill("chat"); // 4 GB
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("cached", cached: new[] { "chat" }), Peer("cold"), Peer("warm", resident: new[] { Res("chat") }) },
                new[] { Want(chat, rps: 5, secs: 2) }));
            var r = plan.ReadySeconds?["chat"];
            Expect(r != null && On(plan, "chat").All(r.ContainsKey), $"every placed pair needs a ready time: {Show(plan)}");
            Expect(plan.Directives.Any(d => d.Kind == HiveDirectiveKind.Load), $"the plan should load on a peer without the model: {Show(plan)}");
            var o = new HivePlannerOptions();
            foreach (var (peer, expected) in new[] { ("cached", 4 * o.LoadSecondsPerGB), ("cold", 4 * o.DownloadSecondsPerGB), ("warm", 0.0) })
                if (r!.TryGetValue(peer, out var got))
                    Expect(Math.Abs(got - expected) < 1e-9, $"{peer}: ready {got} s, expected {expected} s: {string.Join(", ", r)}");
            Expect(r!.ContainsKey("warm") && r.Count >= 2, $"expected the warm peer and at least one other placed: {Show(plan)}");
        }

        /// <summary>
        /// A device that held two busy skills is gone, and each of the two that are left has one place free: each skill gets one of them. The
        /// busier skill used to take both, and the other had no peer for as long as the demand lasted (the M2 gate, 2026-12-25).
        /// </summary>
        [TestMethod]
        public void Planner_EverySkillHasAPeer_BeforeOneHasTwo()
        {
            var (chat, image, speech) = (Skill("chat", 6 * GB), Skill("image", 6 * GB), Skill("speech", 6 * GB));
            var cached = new[] { "chat", "image", "speech" };
            HivePeerState Holds(string id) => Peer(id, budget: 12 * GB, resident: new[] { Res("chat", 6 * GB) }, cached: cached);
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Holds("c"), Holds("d") },
                new[] { Want(chat, rps: 2, secs: 0.1), Want(image, rps: 1, secs: 0.1), Want(speech, rps: 0.6, secs: 0.1) }, Placed(("chat", new[] { "c", "d" }))));
            Expect(On(plan, "chat").Count == 2, $"chat keeps its two peers: {Show(plan)}");
            Expect(On(plan, "image").SequenceEqual(new[] { "c" }) && On(plan, "speech").SequenceEqual(new[] { "d" }), $"expected image on c and speech on d: {Show(plan)}");

            // With room for all of it, the second peers follow.
            var roomy = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("c", budget: 18 * GB, cached: cached), Peer("d", budget: 18 * GB, cached: cached) },
                new[] { Want(chat, rps: 2, secs: 0.1), Want(image, rps: 1, secs: 0.1), Want(speech, rps: 0.6, secs: 0.1) }));
            foreach (var s in cached) Expect(On(roomy, s).Count == 2, $"{s} is busy enough for two peers and there is room: {Show(roomy)}");
        }

        /// <summary>A peer that already holds the model gets the skill, and no load is sent.</summary>
        [TestMethod]
        public void Planner_ResidentPeer_ChosenWithoutLoad()
        {
            var chat = Skill("chat");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a"), Peer("b", resident: new[] { Res("chat") }), Peer("c") }, new[] { Want(chat) }));
            Expect(On(plan, "chat").SequenceEqual(new[] { "b" }), $"expected chat on b only: {Show(plan)}");
            Expect(plan.Directives.Count == 0, $"expected no directives: {Show(plan)}");
        }

        /// <summary>Between two peers without the model, the one with it on disk wins over a download.</summary>
        [TestMethod]
        public void Planner_CachedPeer_PreferredOverDownload()
        {
            var chat = Skill("chat");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a"), Peer("b", cached: new[] { "chat" }) }, new[] { Want(chat) }));
            Expect(On(plan, "chat").SequenceEqual(new[] { "b" }), $"expected chat on b (cached): {Show(plan)}");
            Expect(plan.Directives.Count == 1 && plan.Directives[0] is { Kind: HiveDirectiveKind.Load, PeerId: "b", SkillKey: "chat", MayEvict: null }, $"expected one Load on b with mayEvict omitted (it fits): {Show(plan)}");
        }

        /// <summary>A model that does not fit a peer's budget (and nothing there can be evicted) goes to a peer where it fits.</summary>
        [TestMethod]
        public void Planner_Budget_PlacesOnlyWhereItFits()
        {
            var big = Skill("big", 8 * GB);
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", budget: 6 * GB, cached: new[] { "big" }), Peer("b", budget: 12 * GB) }, new[] { Want(big) }));
            Expect(On(plan, "big").SequenceEqual(new[] { "b" }), $"expected big on b (a's 6 GB budget cannot hold 8 GB): {Show(plan)}");
        }

        /// <summary>
        /// To make room, the planner names idle, unpinned models with no demand, oldest first, and only as many as needed, in the
        /// Load's mayEvict (Data's finding A). The others stay.
        /// </summary>
        [TestMethod]
        public void Planner_Evicts_OldestIdleOnly_NamedInMayEvict()
        {
            var chat = Skill("chat", 4 * GB);
            var a = Peer("a", budget: 10 * GB, cached: new[] { "chat" }, resident: new[] { Res("old", 3 * GB, lastUsed: 100), Res("older", 3 * GB, lastUsed: 50), Res("newest", 3 * GB, lastUsed: 900) });
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { a }, new[] { Want(chat) }));
            var load = plan.Directives.SingleOrDefault(d => d.Kind == HiveDirectiveKind.Load);
            Expect(load != null && load.PeerId == "a", $"expected a Load on a: {Show(plan)}");
            // 9 GB used of 10, 4 needed: free 1, so 3 GB must go: exactly the oldest ("older").
            Expect(load!.MayEvict != null && load.MayEvict.SequenceEqual(new[] { "older" }), $"expected mayEvict [older] only: {Show(plan)}");
        }

        /// <summary>A pinned model, a model with requests in flight, and a model still loading are never named for eviction.</summary>
        [TestMethod]
        public void Planner_NeverEvicts_PinnedLeasedOrLoading()
        {
            var chat = Skill("chat", 4 * GB);
            var a = Peer("a", budget: 10 * GB, cached: new[] { "chat" }, resident: new[]
            {
                Res("pinned", 3 * GB, pinned: true, lastUsed: 1), Res("busy", 3 * GB, leases: 1, lastUsed: 2), Res("loading", 3 * GB, lastUsed: 3, state: HiveModelState.Loading),
            });
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { a, Peer("b", budget: 10 * GB) }, new[] { Want(chat) }));
            Expect(On(plan, "chat").SequenceEqual(new[] { "b" }), $"expected chat on b (nothing on a may be evicted): {Show(plan)}");
            Expect(plan.Directives.All(d => d.MayEvict == null), $"nothing may be named for eviction (mayEvict omitted): {Show(plan)}");
        }

        /// <summary>A peer that left is absent from the snapshot: its skill is placed again on a live peer.</summary>
        [TestMethod]
        public void Planner_DeadPeer_SkillPlacedAgain()
        {
            var chat = Skill("chat");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("b"), Peer("c", cached: new[] { "chat" }) }, new[] { Want(chat) }, Placed(("chat", new[] { "a" }))));
            Expect(On(plan, "chat").SequenceEqual(new[] { "c" }), $"expected chat moved to c: {Show(plan)}");
            Expect(plan.Directives.Any(d => d is { Kind: HiveDirectiveKind.Load, PeerId: "c" }), $"expected a Load on c: {Show(plan)}");
        }

        /// <summary>A placed peer keeps its skill when another is somewhat faster (no flapping), but loses it when another is more than MoveFactor faster.</summary>
        [TestMethod]
        public void Planner_Stability_KeepsUnlessMuchSlower()
        {
            var chat = Skill("chat");
            var placed = Placed(("chat", new[] { "a" }));
            var resident = new[] { Res("chat") };
            // b is 1.5x faster than a (both idle): a keeps it.
            var keep = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", resident: resident), Peer("b", resident: resident, speed: 1.5) }, new[] { Want(chat, rps: 0.1) }, placed));
            Expect(On(keep, "chat").SequenceEqual(new[] { "a" }), $"1.5x faster is not enough to move: {Show(keep)}");
            // b is 10x faster (a has 4 queued, b idle and faster): it moves.
            var move = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", resident: resident, queue: 4), Peer("b", resident: resident, speed: 2.0) }, new[] { Want(chat, rps: 0.1) }, placed));
            Expect(On(move, "chat").SequenceEqual(new[] { "b" }), $"10x faster must move it: {Show(move)}");
        }

        /// <summary>A hot skill is placed on two peers even when one could carry its load (redundancy).</summary>
        [TestMethod]
        public void Planner_HotSkill_GetsTwoPeers()
        {
            var chat = Skill("chat");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a"), Peer("b"), Peer("c") }, new[] { Want(chat, rps: 0.6, secs: 0.1) }));
            Expect(On(plan, "chat").Count == 2, $"expected two peers for a hot skill: {Show(plan)}");
        }

        /// <summary>A skill whose demand stopped is unloaded where it is idle; a pinned model is left loaded; a busy one retires first.</summary>
        [TestMethod]
        public void Planner_NoDemand_UnloadsIdle_KeepsPinned_RetiresBusy()
        {
            var placed = Placed(("idle", new[] { "a" }), ("pinned", new[] { "a" }), ("busy", new[] { "b" }));
            var plan = HivePlanner.Plan(new HiveSnapshot(
                new[] { Peer("a", resident: new[] { Res("idle"), Res("pinned", pinned: true) }), Peer("b", resident: new[] { Res("busy", leases: 2) }) },
                new[] { Want(Skill("idle"), rps: 0), Want(Skill("pinned"), rps: 0), Want(Skill("busy"), rps: 0) }, placed));
            Expect(plan.Placement.Count == 0, $"nothing should stay placed: {Show(plan)}");
            Expect(plan.Directives.Count == 1 && plan.Directives[0] is { Kind: HiveDirectiveKind.Unload, PeerId: "a", SkillKey: "idle" }, $"expected exactly Unload idle@a: {Show(plan)}");
            Expect(plan.Retiring.TryGetValue("busy", out var r) && r.SequenceEqual(new[] { "b" }), $"expected busy retiring on b: {Show(plan)}");
            // Next plan, once the busy model is idle: it is unloaded.
            var next = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("b", resident: new[] { Res("busy") }) }, Array.Empty<HiveSkillDemand>(), Retiring: plan.Retiring));
            Expect(next.Directives.Count == 1 && next.Directives[0] is { Kind: HiveDirectiveKind.Unload, PeerId: "b", SkillKey: "busy" }, $"expected Unload busy@b once idle: {Show(next)}");
        }

        /// <summary>A (peer, skill) pair that refused or failed a load is skipped.</summary>
        [TestMethod]
        public void Planner_UnusablePair_Skipped()
        {
            var chat = Skill("chat");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", cached: new[] { "chat" }), Peer("b") }, new[] { Want(chat) }, Unusable: new[] { ("a", "chat") }));
            Expect(On(plan, "chat").SequenceEqual(new[] { "b" }), $"expected b (a refused chat): {Show(plan)}");
        }

        /// <summary>
        /// Capacity is per peer (Data's finding B): one decode gate serves all a peer's skills. Two busy skills both cached on one
        /// peer are spread over two peers instead of stacked on the one that has them.
        /// </summary>
        [TestMethod]
        public void Planner_PerPeerCapacity_SpreadsBusySkills()
        {
            var s1 = Skill("s1", 2 * GB);
            var s2 = Skill("s2", 2 * GB);
            // a has the bigger budget, so every tie-break favours it: only the per-peer load can send s2 to b.
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", budget: 20 * GB, cached: new[] { "s1", "s2" }), Peer("b", budget: 10 * GB, cached: new[] { "s1", "s2" }) },
                new[] { Want(s1, rps: 0.3, secs: 2.0), Want(s2, rps: 0.29, secs: 2.0) }));
            Expect(On(plan, "s1").Count == 1 && On(plan, "s2").Count == 1 && On(plan, "s1")[0] != On(plan, "s2")[0], $"expected s1 and s2 on different peers: {Show(plan)}");
            // The peer's WHOLE queue counts: a is busy with another skill's 5 requests, so a new skill goes to idle b.
            var busy = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", budget: 20 * GB, cached: new[] { "s1" }, resident: new[] { Res("other", 2 * GB) }, queue: 5), Peer("b", budget: 10 * GB, cached: new[] { "s1" }) },
                new[] { Want(s1, rps: 0.1, secs: 2.0) }));
            Expect(On(busy, "s1").SequenceEqual(new[] { "b" }), $"expected s1 on idle b, not on a with 5 queued: {Show(busy)}");
        }

        /// <summary>A skill that needs a backend goes only to a peer with that backend (Lore: byte-identical results).</summary>
        [TestMethod]
        public void Planner_RequiredBackend_Respected()
        {
            var slice = new HiveSkill("slice", new[] { new HiveModel("dit", 3 * GB), new HiveModel("te", 2 * GB) }, HiveFitMode.Turns, RequiredBackend: "opencl/RX590");
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", resident: new[] { Res("dit", 3 * GB), Res("te", 2 * GB) }, backend: "cuda"), Peer("b", backend: "opencl/RX590") }, new[] { Want(slice) }));
            Expect(On(plan, "slice").SequenceEqual(new[] { "b" }), $"expected slice only on the opencl peer: {Show(plan)}");
        }

        /// <summary>Turns fit: a set whose SUM exceeds the budget still fits when each model fits alone (Lore: loaded in turns).</summary>
        [TestMethod]
        public void Planner_TurnsFit_EachModelAlone()
        {
            var slice = new HiveSkill("slice", new[] { new HiveModel("dit", 6 * GB), new HiveModel("te", 5 * GB) }, HiveFitMode.Turns);
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", budget: 8 * GB) }, new[] { Want(slice) }));
            Expect(On(plan, "slice").SequenceEqual(new[] { "a" }), $"11 GB in turns on an 8 GB peer must fit: {Show(plan)}");
            var tooBig = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("a", budget: 8 * GB) }, new[] { Want(new HiveSkill("x", new[] { new HiveModel("huge", 9 * GB) }, HiveFitMode.Turns)) }));
            Expect(tooBig.Placement.Count == 0, $"a 9 GB model cannot fit an 8 GB peer: {Show(tooBig)}");
        }

        /// <summary>
        /// Finding F: two hosts on one 12 GB GPU each advertise 12 GB. The planner splits the device (6 GB each), so together they never
        /// hold more than the card; a third 5 GB skill goes to the peer with its own device; each shared host gets a SetBudget of its share.
        /// </summary>
        [TestMethod]
        public void Planner_SharedDevice_NotOversubscribed_SetBudgetSent()
        {
            HivePeerState Shared(string id) => new(id, "cuda", 12 * GB, Array.Empty<HiveResidentModel>(), new[] { "s1", "s2", "s3" }, DeviceId: "gpu0", DeviceTotalBytes: 12 * GB, SupportsSetBudget: true);
            var c = Peer("c", budget: 12 * GB, cached: new[] { "s1", "s2", "s3" }, speed: 0.5); // slower, so the shared pair is tried first
            var skills = new[] { Skill("s1", 5 * GB), Skill("s2", 5 * GB), Skill("s3", 5 * GB) };
            var demand = skills.Select(s => Want(s, rps: 0.1)).ToArray();
            var first = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a"), Shared("b"), c }, demand));
            var budgets = first.Directives.Where(d => d.Kind == HiveDirectiveKind.SetBudget).OrderBy(d => d.PeerId).ToList();
            Expect(budgets.Count == 2 && budgets.All(d => d.BudgetBytes == 6 * GB) && budgets[0].PeerId == "a" && budgets[1].PeerId == "b", $"expected SetBudget 6 GB to a and b: {Show(first)}");
            // Both still advertise the whole 12 GB card (24 GB in force on it), so no Load goes to either before the shrinks are applied.
            Expect(!first.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.PeerId is "a" or "b"), $"a Load went to a shared host before the shrinks were applied: {Show(first)}");
            // The shrinks applied (both advertise 6 GB): the shared pair is loaded, never more than the card.
            HivePeerState Applied(string id) => Shared(id) with { BudgetBytes = 6 * GB };
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Applied("a"), Applied("b"), c }, demand, first.Placement));
            long OnDevice(string id) => plan.Placement.Where(p => p.Value.Contains(id)).Sum(p => 5 * GB);
            Expect(OnDevice("a") + OnDevice("b") <= 12 * GB, $"the shared GPU holds {(OnDevice("a") + OnDevice("b")) / GB} GB of a 12 GB card: {Show(plan)}");
            Expect(plan.Placement.Count == 3, $"all three skills should be placed (one on c): {Show(plan)}");
            Expect(!plan.Directives.Any(d => d.Kind == HiveDirectiveKind.SetBudget), $"the budgets moved again after being applied: {Show(plan)}");
        }

        /// <summary>
        /// Finding F, a skill larger than an equal part of a shared device's free memory (SpawnDev.AI M2 dry run, 2026-11-30): a holds
        /// a 2 GB model, so the 12 GB device's 10 GB free split equally gives a and b 5 GB each, but the wanted skill needs 6 GB. Nowhere
        /// fits within the shares, so a host that applies SetBudget takes the device's unclaimed memory: the skill is placed with a
        /// Load, the loader's SetBudget covers it, the other host keeps what it holds, and the budgets never exceed the device.
        /// </summary>
        [TestMethod]
        public void Planner_SharedDevice_SkillLargerThanEqualShare_PlacedByGrowingShare()
        {
            // Each host's current budget is the share an earlier SetBudget gave it (held + an equal part of the free rest).
            HivePeerState Shared(string id, long budget, params HiveResidentModel[] resident) => new(id, "cuda", budget, resident, new[] { "small", "large" }, DeviceId: "gpu0", DeviceTotalBytes: 12 * GB, SupportsSetBudget: true);
            var a = Shared("a", 7 * GB, Res("small", 2 * GB));
            var b = Shared("b", 5 * GB);
            // small is placed on a (kept by stability, so it cannot be evicted for large), as smollm2 was in the dry run.
            var current = new Dictionary<string, IReadOnlyList<string>> { ["small"] = new[] { "a" } };
            var demand = new[] { Want(Skill("large", 6 * GB), rps: 0.1), Want(Skill("small", 2 * GB), rps: 0.05) };
            var first = HivePlanner.Plan(new HiveSnapshot(new[] { a, b }, demand, current));
            Expect(On(first, "small").SequenceEqual(new[] { "a" }), $"small should stay on a: {Show(first)}");
            // Growing the loader's share shrinks the other host's, so the first plan only moves the budgets: the Load waits until the
            // shrink is applied (Planner_SharedDevice_LoadWaitsForAnotherHostsShrink).
            var budgets = first.Directives.Where(d => d.Kind == HiveDirectiveKind.SetBudget).ToDictionary(d => d.PeerId, d => d.BudgetBytes);
            var grown = budgets.Where(kv => kv.Value > (kv.Key == "a" ? a : b).BudgetBytes).Select(kv => kv.Key).ToList();
            Expect(grown.Count == 1, $"one host's share should grow to hold the 6 GB skill: {Show(first)}");
            var loader = grown[0];
            Expect(!first.Directives.Any(d => d.Kind == HiveDirectiveKind.Load), $"a Load went out with the other host's shrink unapplied: {Show(first)}");
            long Budget(string id) => budgets.TryGetValue(id, out var bb) ? bb : (id == "a" ? a : b).BudgetBytes;
            // The budgets applied (each host advertises its new budget), nothing loaded yet: now the Load, and no budget moves.
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a", Budget("a"), Res("small", 2 * GB)), Shared("b", Budget("b")) }, demand, first.Placement));
            Expect(On(plan, "large").SequenceEqual(new[] { loader }), $"the 6 GB skill should be placed on {loader}, whose share grew: {Show(plan)}");
            Expect(plan.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.PeerId == loader && d.SkillKey == "large"), $"no Load for the large skill on {loader}: {Show(plan)}");
            Expect(!plan.Directives.Any(d => d.Kind == HiveDirectiveKind.SetBudget), $"the budgets moved again after being applied: {Show(plan)}");
            long held(string id) => (id == "a" ? 2 * GB : 0) + (id == loader ? 6 * GB : 0);
            foreach (var id in new[] { "a", "b" })
                Expect(Budget(id) >= held(id), $"{id}'s budget ({Budget(id) / GB} GB) does not cover what it will hold ({held(id) / GB} GB): {Show(plan)}");
            Expect(Budget("a") + Budget("b") <= 12 * GB, $"the budgets exceed the 12 GB device: a {Budget("a")}, b {Budget("b")}: {Show(plan)}");
            Expect(plan.Directives.All(d => d.Kind != HiveDirectiveKind.Unload && (d.MayEvict == null || d.MayEvict.Count == 0)), $"nothing should be unloaded or evicted: {Show(plan)}");

            // The next plan, once the load is resident and the budgets applied: the shares must not move (Data saw 2565 / 3847 MB
            // alternate on consecutive plans, and a lowered budget can trim a host).
            HivePeerState After(string id) => Shared(id, Budget(id), (id == "a" ? new[] { Res("small", 2 * GB) } : Array.Empty<HiveResidentModel>())
                .Concat(id == loader ? new[] { Res("large", 6 * GB) } : Array.Empty<HiveResidentModel>()).ToArray());
            var placed = new Dictionary<string, IReadOnlyList<string>> { ["small"] = new[] { "a" }, ["large"] = new[] { loader } };
            var next = HivePlanner.Plan(new HiveSnapshot(new[] { After("a"), After("b") }, new[] { Want(Skill("large", 6 * GB), rps: 0.1), Want(Skill("small", 2 * GB), rps: 0.05) }, placed));
            Expect(next.Directives.Count == 0, $"the plan after the load should change nothing (no SetBudget swing): {Show(next)}");
        }

        /// <summary>
        /// A partial view (Data's 3-machine M2, 2026-12-01): a coordinator that has not seen every member yet never raises a host's
        /// share above what the host advertises. One host of a 12 GB device is known, advertising 6 GB; a whole view would give it all
        /// 12 GB (it is alone on the device as far as the coordinator knows). With the partial view it gets no SetBudget, and a skill
        /// that only fits by growing is not placed. The plan reports the view and the unseen members.
        /// </summary>
        [TestMethod]
        public void Planner_PartialView_NeverGrowsAShare()
        {
            HivePeerState Shared(string id, long budget) => new(id, "cuda", budget, Array.Empty<HiveResidentModel>(), new[] { "small", "large" }, DeviceId: "gpu0", DeviceTotalBytes: 12 * GB, SupportsSetBudget: true);
            var demand = new[] { Want(Skill("large", 8 * GB), rps: 0.1), Want(Skill("small", 2 * GB), rps: 0.1) };
            var whole = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a", 6 * GB) }, demand));
            Expect(whole.Directives.Any(d => d.Kind == HiveDirectiveKind.SetBudget && d.PeerId == "a" && d.BudgetBytes == 12 * GB),
                $"control: with a whole view the lone host should get the whole 12 GB device: {Show(whole)}");
            var partial = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a", 6 * GB) }, demand, PartialView: true, UnseenMembers: new[] { "b" }));
            Expect(!partial.Directives.Any(d => d.Kind == HiveDirectiveKind.SetBudget && d.BudgetBytes > 6 * GB), $"a partial view raised a share above the advert: {Show(partial)}");
            Expect(On(partial, "large").Count == 0, $"the 8 GB skill only fits by growing a's 6 GB share, which a partial view must not do: {Show(partial)}");
            Expect(On(partial, "small").SequenceEqual(new[] { "a" }), $"the 2 GB skill fits a's advertised 6 GB and should still be placed: {Show(partial)}");
            Expect(partial.PartialView && partial.UnseenMembers!.SequenceEqual(new[] { "b" }), $"the plan does not report the partial view: {partial.PartialView} [{string.Join(",", partial.UnseenMembers ?? Array.Empty<string>())}]");
            // A shrink is still allowed: a advertising more than an even share of what it can see is brought down.
            var shrink = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a", 12 * GB), Shared("b", 6 * GB) }, demand, PartialView: true, UnseenMembers: new[] { "c" }));
            Expect(shrink.Directives.Any(d => d.Kind == HiveDirectiveKind.SetBudget && d.PeerId == "a" && d.BudgetBytes == 6 * GB), $"a partial view should still shrink a's 12 GB to its 6 GB share: {Show(shrink)}");
        }

        /// <summary>
        /// A shrink first, then the load it makes room for (Data, 2026-12-01): a newcomer b joins a device where a holds a grown 12 GB
        /// budget. The plan shrinks a and would load on b; b's Load must wait until a has applied its smaller share, or for that moment
        /// the budgets in force sum above the device. So the first plan sends a's SetBudget and leaves b out of the placement; the plan
        /// after a acknowledges (a advertises its new budget) loads b.
        /// </summary>
        [TestMethod]
        public void Planner_SharedDevice_LoadWaitsForAnotherHostsShrink()
        {
            // a's host runs another backend, and large needs cuda: only b can take it, so the load is on the OTHER host of the device.
            HivePeerState Shared(string id, long budget, params HiveResidentModel[] resident) => new(id, id == "a" ? "opencl" : "cuda", budget, resident, new[] { "small", "large" }, DeviceId: "gpu0", DeviceTotalBytes: 12 * GB, SupportsSetBudget: true);
            var demand = new[] { Want(new HiveSkill("large", new[] { new HiveModel("large", 5 * GB) }, RequiredBackend: "cuda"), rps: 0.1), Want(Skill("small", 2 * GB), rps: 0.1) };
            var current = new Dictionary<string, IReadOnlyList<string>> { ["small"] = new[] { "a" } };
            var first = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a", 12 * GB, Res("small", 2 * GB)), Shared("b", 6 * GB) }, demand, current));
            var shrinkA = first.Directives.FirstOrDefault(d => d.Kind == HiveDirectiveKind.SetBudget && d.PeerId == "a");
            Expect(shrinkA != null && shrinkA.BudgetBytes < 12 * GB, $"a's grown 12 GB should be shrunk now that b shares the device: {Show(first)}");
            Expect(!first.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.PeerId == "b"), $"b was sent a Load before a applied its smaller share: {Show(first)}");
            Expect(!On(first, "large").Contains("b"), $"b is placed for large before its Load can be sent: {Show(first)}");
            // a acknowledged: it now advertises the smaller budget. The next plan loads b.
            var second = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a", shrinkA!.BudgetBytes, Res("small", 2 * GB)), first.Directives.Any(d => d.Kind == HiveDirectiveKind.SetBudget && d.PeerId == "b")
                    ? Shared("b", first.Directives.First(d => d.Kind == HiveDirectiveKind.SetBudget && d.PeerId == "b").BudgetBytes) : Shared("b", 6 * GB) }, demand, first.Placement));
            Expect(second.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.SkillKey == "large"), $"once a applied its share the large skill should be loaded: {Show(second)}");
        }

        /// <summary>
        /// Two hosts on ONE device: a holds the skill and has measured it at 12 s per request (the card is loaded); b is idle and has never
        /// run it, so its estimate is the demand's 2 s. Moving to b cannot help (same card), so the plan keeps the skill on a: b borrows
        /// a's measured time instead of the optimistic default (Data's M2 on Hive 0.2.10 under load: qwen3 moved P2 -> P1).
        /// </summary>
        [TestMethod]
        public void Planner_SharedDevice_UnmeasuredHostBorrowsTheDevicesMeasuredSpeed_NoMove()
        {
            HivePeerState Shared(string id, IReadOnlyList<HiveResidentModel> resident, Dictionary<string, double>? measured) =>
                new(id, "cuda", 6 * GB, resident, new[] { "s" }, 1, measured, DeviceId: "gpu0", DeviceTotalBytes: 12 * GB, SupportsSetBudget: true);
            var a = Shared("a", new[] { Res("s", 2 * GB) }, new Dictionary<string, double> { ["s"] = 12 });
            var b = Shared("b", Array.Empty<HiveResidentModel>(), null);
            var current = new Dictionary<string, IReadOnlyList<string>> { ["s"] = new[] { "a" } };
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { a, b }, new[] { new HiveSkillDemand(Skill("s", 2 * GB), 0.05, 2) }, current));
            Expect(On(plan, "s").SequenceEqual(new[] { "a" }), $"the skill moved off a to a host on the same device: {Show(plan)}");
            Expect(plan.Directives.All(d => d.Kind != HiveDirectiveKind.Load), $"a Load was sent though nothing should move: {Show(plan)}");
        }

        /// <summary>Finding F, a host that cannot apply SetBudget: none is sent, and the plan still stays within min(advertised, share).</summary>
        [TestMethod]
        public void Planner_SharedDevice_NoSetBudgetWhenUnsupported()
        {
            HivePeerState Shared(string id) => new(id, "cuda", 12 * GB, Array.Empty<HiveResidentModel>(), new[] { "s1", "s2" }, DeviceId: "gpu0", DeviceTotalBytes: 12 * GB, SupportsSetBudget: false);
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Shared("a"), Shared("b") }, new[] { Want(Skill("s1", 5 * GB)), Want(Skill("s2", 5 * GB)) }));
            Expect(plan.Directives.All(d => d.Kind != HiveDirectiveKind.SetBudget), $"no SetBudget to hosts that cannot apply it: {Show(plan)}");
            Expect(On(plan, "s1").Count == 1 && On(plan, "s2").Count == 1 && On(plan, "s1")[0] != On(plan, "s2")[0], $"one 5 GB skill per 6 GB share: {Show(plan)}");
        }

        /// <summary>
        /// Finding G: a Turns host keeps only what fits. Peer a (8 GB) advertises both x and y resident, but the Turns skills t1 {x} and
        /// t2 {y} need 10 GB together, so placing both there means swapping; t2 goes to b, which has y on disk, instead of counting a's
        /// stale "resident" y as free.
        /// </summary>
        [TestMethod]
        public void Planner_TurnsSwap_ResidentIsNotFreeWhenItCannotStay()
        {
            var t1 = new HiveSkill("t1", new[] { new HiveModel("x", 5 * GB) }, HiveFitMode.Turns);
            var t2 = new HiveSkill("t2", new[] { new HiveModel("y", 5 * GB) }, HiveFitMode.Turns);
            var a = Peer("a", budget: 8 * GB, resident: new[] { Res("x", 5 * GB), Res("y", 5 * GB) });
            var b = Peer("b", budget: 8 * GB, cached: new[] { "y" });
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { a, b }, new[] { Want(t1, rps: 0.2), Want(t2, rps: 0.1) }));
            Expect(On(plan, "t1").SequenceEqual(new[] { "a" }), $"t1 on a: {Show(plan)}");
            Expect(On(plan, "t2").SequenceEqual(new[] { "b" }), $"t2 should go to b (a would swap): {Show(plan)}");
        }

        /// <summary>Same input, same plan, whatever order the peers and demand arrive in.</summary>
        [TestMethod]
        public void Planner_Deterministic_InputOrderIrrelevant()
        {
            var skills = new[] { Skill("s1", 3 * GB), Skill("s2", 3 * GB), Skill("s3", 3 * GB) };
            var peers = new[] { Peer("a", budget: 8 * GB, cached: new[] { "s1" }), Peer("b", budget: 8 * GB), Peer("c", budget: 8 * GB, cached: new[] { "s2", "s3" }), Peer("d", budget: 8 * GB) };
            var demand = new[] { Want(skills[0], rps: 0.6), Want(skills[1], rps: 0.2), Want(skills[2], rps: 0.2) };
            var p1 = HivePlanner.Plan(new HiveSnapshot(peers, demand));
            var p2 = HivePlanner.Plan(new HiveSnapshot(peers.Reverse().ToArray(), demand.Reverse().ToArray()));
            Expect(Show(p1) == Show(p2), $"plans differ by input order:\n{Show(p1)}\n{Show(p2)}");
        }
    }
}
