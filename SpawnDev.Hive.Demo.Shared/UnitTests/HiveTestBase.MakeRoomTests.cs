using SpawnDev.Hive.Planning;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>
    /// Rule 5's limit (with Data, 2026-12-25): a skill keeps its peers, but only its first one is safe from a skill that is asked for and has
    /// none. The planner's choices one by one, a hive under steady demand, and two real devices.
    /// </summary>
    public abstract partial class HiveTestBase
    {
        private const long Slot = 8 * GB, SlotModel = 6 * GB; // a device with room for one of these models

        private static HiveResidentModel Six(string key, int leases = 0) => Res(key, SlotModel, leases: leases);
        private static HiveSkill SixSkill(string key) => Skill(key, SlotModel);

        // The peers after every directive of the plan has been carried out.
        private static List<HivePeerState> CarriedOut(IEnumerable<HivePeerState> peers, HivePlan plan) => peers.Select(p =>
        {
            var resident = p.Resident.ToList();
            foreach (var d in plan.Directives.Where(d => d.PeerId == p.PeerId))
            {
                if (d.Kind == HiveDirectiveKind.Unload) resident.RemoveAll(r => d.Models.Contains(r.Key));
                if (d.Kind != HiveDirectiveKind.Load) continue;
                resident.RemoveAll(r => d.MayEvict?.Contains(r.Key) == true);
                resident.AddRange(d.Models.Select(m => Six(m)));
                Expect(resident.Sum(r => r.Bytes) <= p.BudgetBytes, $"{p.PeerId} would hold more than its budget: {Show(plan)}");
            }
            return p with { Resident = resident };
        }).ToList();

        /// <summary>A second copy gives way, on the peer that has the asked skill's model on disk, and it is named as what may be dropped.</summary>
        [TestMethod]
        public void MakeRoom_SecondCopyGivesWay_WhereTheModelIsOnDisk()
        {
            var peers = new[] { Peer("a", Slot, new[] { Six("chat") }), Peer("b", Slot, new[] { Six("chat") }, cached: new[] { "image" }) };
            var demand = new[] { Want(SixSkill("chat"), rps: 2, secs: 0.1), Want(SixSkill("image"), rps: 0.05, secs: 0.1) };
            var plan = HivePlanner.Plan(new HiveSnapshot(peers, demand, Placed(("chat", new[] { "a", "b" }))));
            Expect(On(plan, "chat").SequenceEqual(new[] { "a" }) && On(plan, "image").SequenceEqual(new[] { "b" }), $"expected chat on a and image on b: {Show(plan)}");
            Expect(plan.Directives.Count == 1 && plan.Directives[0] is { Kind: HiveDirectiveKind.Load, PeerId: "b", SkillKey: "image" } load && load.MayEvict?.SequenceEqual(new[] { "chat" }) == true,
                $"expected one Load of image on b that may drop chat: {Show(plan)}");
            Expect(plan.MadeRoom.Count == 1 && plan.MadeRoom[0].PeerId == "b" && plan.MadeRoom[0].Skill.Key == "image", "the plan does not say where room was made");

            // Also when b is answering and a could change at once: a would have to download the model first.
            var busy = HivePlanner.Plan(new HiveSnapshot(new[] { peers[0], peers[1] with { Resident = new[] { Six("chat", leases: 1) } } }, demand, Placed(("chat", new[] { "a", "b" }))));
            Expect(On(busy, "chat").SequenceEqual(new[] { "a" }) && busy.Directives.Count == 0 && busy.MadeRoom.Single().PeerId == "b", $"expected image to wait for b, which has it on disk: {Show(busy)}");

            // Known, but not asked for: nothing gives way.
            var idle = HivePlanner.Plan(new HiveSnapshot(peers, new[] { demand[0], Want(SixSkill("image"), rps: 0) }, Placed(("chat", new[] { "a", "b" }))));
            Expect(On(idle, "chat").Count == 2 && idle.Directives.Count == 0 && idle.MadeRoom.Count == 0, $"a skill nobody asks for took a place: {Show(idle)}");
        }

        /// <summary>The copy with the least demand per peer goes, and a first copy never does.</summary>
        [TestMethod]
        public void MakeRoom_LeastDemandPerPeerGoes_FirstCopiesStay()
        {
            var disk = new[] { "chat", "speech", "image" };
            // The devices with speech are slower, so by the time a request takes the others would be chosen.
            HivePeerState On1(string id, string model) => Peer(id, Slot, new[] { Six(model) }, cached: disk, speed: model == "speech" ? 0.6 : 1.0);
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { On1("a", "chat"), On1("b", "chat"), On1("c", "speech"), On1("d", "speech") },
                new[] { Want(SixSkill("chat"), rps: 4, secs: 0.1), Want(SixSkill("speech"), rps: 0.6, secs: 0.1), Want(SixSkill("image"), rps: 0.05, secs: 0.1) },
                Placed(("chat", new[] { "a", "b" }), ("speech", new[] { "c", "d" }))));
            Expect(On(plan, "chat").Count == 2 && On(plan, "speech").Count == 1 && On(plan, "image").Count == 1, $"expected speech, asked for less, to give up one peer: {Show(plan)}");

            var full = HivePlanner.Plan(new HiveSnapshot(new[] { On1("a", "chat"), On1("c", "speech") },
                new[] { Want(SixSkill("chat"), rps: 4, secs: 0.1), Want(SixSkill("speech"), rps: 0.6, secs: 0.1), Want(SixSkill("image"), rps: 9, secs: 0.1) },
                Placed(("chat", new[] { "a" }), ("speech", new[] { "c" }))));
            Expect(On(full, "chat").Count == 1 && On(full, "speech").Count == 1 && On(full, "image").Count == 0 && full.Directives.Count == 0,
                $"a first copy was taken away: {Show(full)}");
        }

        /// <summary>
        /// The peer is answering with the model that has to go: it gets no new requests, nothing is dropped or loaded until it has finished, and
        /// the skill that gave way does not get the place back in the meantime.
        /// </summary>
        [TestMethod]
        public void MakeRoom_BusyPeerFinishesFirst()
        {
            var demand = new[] { Want(SixSkill("chat"), rps: 2, secs: 0.1), Want(SixSkill("image"), rps: 0.05, secs: 0.1) };
            HivePeerState[] Peers(int leases) => new[] { Peer("a", Slot, new[] { Six("chat", 1) }), Peer("b", Slot, new[] { Six("chat", leases) }, cached: new[] { "image" }) };
            var plan = HivePlanner.Plan(new HiveSnapshot(Peers(1), demand, Placed(("chat", new[] { "a", "b" }))));
            for (int i = 0; i < 3; i++)
            {
                Expect(On(plan, "chat").SequenceEqual(new[] { "a" }) && On(plan, "image").Count == 0 && plan.Directives.Count == 0
                    && plan.Retiring.TryGetValue("chat", out var r) && r.SequenceEqual(new[] { "b" }), $"plan {i + 1}: expected b to finish its chat requests, and nothing else: {Show(plan)}");
                plan = HivePlanner.Plan(new HiveSnapshot(Peers(1), demand, plan.Placement, plan.Retiring));
            }
            plan = HivePlanner.Plan(new HiveSnapshot(Peers(0), demand, plan.Placement, plan.Retiring));
            Expect(On(plan, "chat").SequenceEqual(new[] { "a" }) && On(plan, "image").SequenceEqual(new[] { "b" }) && plan.Directives.Count == 1, $"b is done, expected image there: {Show(plan)}");
        }

        /// <summary>
        /// Two busy skills that want two peers each, a third skill, and three places: once the third has its place, no model moves again, however
        /// often is planned and whichever of the two is busier at the moment.
        /// </summary>
        [TestMethod]
        public void MakeRoom_SteadyDemand_NoModelMovesAgain()
        {
            var disk = new[] { "chat", "speech", "image" };
            IReadOnlyList<HivePeerState> peers = new[] { Peer("a", Slot, new[] { Six("chat") }, disk), Peer("b", Slot, new[] { Six("chat") }, disk), Peer("c", Slot, new[] { Six("speech") }, disk) };
            var (placement, retiring) = (Placed(("chat", new[] { "a", "b" }), ("speech", new[] { "c" })), (IReadOnlyDictionary<string, IReadOnlyList<string>>?)null);
            var changes = new List<int>();
            for (int i = 0; i < 30; i++)
            {
                var (chat, speech) = i % 2 == 0 ? (3.0, 1.0) : (1.0, 3.0);
                var plan = HivePlanner.Plan(new HiveSnapshot(peers, new[] { Want(SixSkill("chat"), chat, 0.1), Want(SixSkill("speech"), speech, 0.1), Want(SixSkill("image"), 0.05, 0.1) }, placement, retiring));
                foreach (var s in disk) Expect(On(plan, s).Count == 1, $"plan {i + 1}: {s} is not on exactly one peer: {Show(plan)}");
                changes.Add(plan.Directives.Count);
                (peers, placement, retiring) = (CarriedOut(peers, plan), plan.Placement, plan.Retiring);
            }
            Expect(changes[0] == 1 && changes.Skip(1).All(c => c == 0), $"expected one model change, then none: {string.Join(",", changes)}");
        }

        /// <summary>A skill that was given a place and is not asked for any more keeps it while it is held; then the second copy comes back.</summary>
        [TestMethod]
        public void MakeRoom_PlaceKeptWhileHeld_ThenGivenBack()
        {
            var disk = new[] { "chat", "image", "speech" };
            var peers = new[] { Peer("a", Slot, new[] { Six("chat") }, disk), Peer("b", Slot, new[] { Six("image") }, disk) };
            var chat = Want(SixSkill("chat"), rps: 2, secs: 0.1);
            var before = Placed(("chat", new[] { "a" }), ("image", new[] { "b" }));
            var held = new[] { ("b", SixSkill("image")) };
            var plan = HivePlanner.Plan(new HiveSnapshot(peers, new[] { chat }, before) { Held = held });
            Expect(On(plan, "chat").SequenceEqual(new[] { "a" }) && plan.Directives.Count == 0, $"the place was taken back at once: {Show(plan)}");

            // Another skill that is asked for and has no peer may have it.
            var asked = HivePlanner.Plan(new HiveSnapshot(peers, new[] { chat, Want(SixSkill("speech"), 0.05, 0.1) }, before) { Held = held });
            Expect(On(asked, "speech").SequenceEqual(new[] { "b" }), $"a held place kept out a skill that has no peer: {Show(asked)}");

            // Not held any more: not forgotten either.
            var after = HivePlanner.Plan(new HiveSnapshot(peers, new[] { chat }, plan.Placement, plan.Retiring));
            Expect(On(after, "chat").Count == 2 && after.Directives.Any(d => d.Kind == HiveDirectiveKind.Load && d.PeerId == "b"), $"chat did not get its second peer back: {Show(after)}");
        }

        /// <summary>
        /// A skill of several models, one of them loaded: that one is not memory to be won for the others. It was counted as such, so a peer too
        /// small for the whole skill was told to drop one of its models to load the other.
        /// </summary>
        [TestMethod]
        public void Planner_ASkillsOwnModels_AreNotEvictedForIt()
        {
            var image = new HiveSkill("image", new[] { new HiveModel("encoder", 4 * GB), new HiveModel("painter", 8 * GB) });
            var plan = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("small", 10 * GB, new[] { Res("encoder") }) }, new[] { Want(image) }));
            Expect(On(plan, "image").Count == 0 && plan.Directives.Count == 0, $"12 GB were placed on a peer with 10: {Show(plan)}");
            var fits = HivePlanner.Plan(new HiveSnapshot(new[] { Peer("big", 12 * GB, new[] { Res("encoder", lastUsed: 1), }) }, new[] { Want(image) }));
            Expect(On(fits, "image").Count == 1 && fits.Directives.Single().Models.SequenceEqual(new[] { "painter" }) && fits.Directives[0].MayEvict == null, $"expected only the painter to be loaded: {Show(fits)}");
        }

        /// <summary>
        /// Two real devices with room for one model each, both serving a busy skill. A request for another skill is served all the same, no
        /// request of the busy one fails, the place is not taken back at once, and afterwards the busy skill gets its second device again.
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public Task MakeRoom_TwoDevices_BothSkillsServed() => TwoDevicesAsync(null);

        /// <summary>
        /// The same, and a request of the busy skill reaches the chosen device just before its Load: the Load is refused, for the model to
        /// be dropped is in use. The same device gets it again once that request is done. Until 0.3.17 it was unusable for 30 s after that,
        /// got the busy skill back, and the other device dropped its model instead (seen once in a release gate, 2026-12-29).
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public Task MakeRoom_RefusedWhileInUse_SameDeviceGetsItAgain() => TwoDevicesAsync(TimeSpan.FromMilliseconds(700));

        private async Task TwoDevicesAsync(TimeSpan? inUse)
        {
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var names = new[] { "A", "B" };
            var keys = new List<SwarmKey>();
            foreach (var _ in names) keys.Add(await SwarmKey.GenerateAsync(Crypto));
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                names.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, (ushort)(40 - i * 10), n, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            var (chat, image) = (SixSkill("chat"), SixSkill("image"));
            var g = new Gate();
            for (int i = 0; i < names.Length; i++)
            {
                var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey);
                Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry");
                // Demand counts for 4 s. A load from disk is planned with 1.2 s, so the place is kept for 6 s after that.
                g.Members.Add(await NewGateMemberAsync(names[i], keys[i], v, new HiveTestHost("test", Slot, new[] { "chat", "image" }, TimeSpan.FromMilliseconds(300)),
                    new HiveNodeOptions
                    {
                        AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1), AdvertWait = TimeSpan.FromSeconds(1),
                        PickTimeout = TimeSpan.FromSeconds(25), DemandWindow = TimeSpan.FromSeconds(4), Planner = new HivePlannerOptions { LoadSecondsPerGB = 0.2 },
                    }));
            }
            var (A, B) = (g["A"], g["B"]);
            using var stop = new CancellationTokenSource();
            var chats = new List<Task<string>>();
            Task? pump = null;
            int Loads(string skill) => g.Members.Sum(m => m.Host.Loads.Count(l => l == skill));
            async Task Until(Func<bool> what, int seconds, string message)
            {
                for (int i = 0; i < seconds * 20 && !what(); i++) await Task.Delay(50);
                Expect(what(), $"{message}; loads A: {string.Join(",", A.Host.Loads)}, B: {string.Join(",", B.Host.Loads)}; {A.Node.DebugState()} {B.Node.DebugState()}");
            }
            try
            {
                await LinkAsync(g, A, B);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                pump = Task.Run(async () => { for (int i = 0; !stop.IsCancellationRequested; i++) { lock (chats) chats.Add(RequestAsync(g, g.Members[i % 2], chat, 50)); await Task.Delay(250); } });
                bool ChatOnBoth() => g.Members.All(m => m.Node.Placement?.Placement.TryGetValue("chat", out var p) == true && p.Count == 2) && g.Members.All(m => m.Host.Served.GetValueOrDefault("chat") > 0);
                await Until(ChatOnBoth, 20, "the busy skill is not on both devices");
                var chatLoads = Loads("chat");
                string? refusedBy = null;
                if (inUse is TimeSpan t)
                    foreach (var m in g.Members)
                        m.Host.LoadArrives = (h, skill) => { if (skill == "image" && Interlocked.CompareExchange(ref refusedBy, m.Name, null) == null) h.Use("chat", t); };

                var started = Environment.TickCount64;
                var by = await RequestAsync(g, A, image, 50);
                var took = Environment.TickCount64 - started;
                Expect(took < 10_000, $"the second skill waited {took} ms for a place");
                if (inUse != null)
                {
                    Expect(g.Members.Sum(m => m.Host.Refusals.Count(s => s == "image")) == 1, $"the Load was not refused once: A {A.Host.Refusals.Count}, B {B.Host.Refusals.Count}");
                    Expect(by == refusedBy, $"{refusedBy} was in use for {inUse.Value.TotalMilliseconds:0} ms, and {by} dropped its model instead");
                }
                Expect(Loads("image") == 1, $"image was loaded {Loads("image")} times");

                await Task.Delay(7000); // 4 s of demand, and 3 of the 6 s after it
                Expect(Loads("chat") == chatLoads, $"the place of {by} was taken back at once: chat was loaded {Loads("chat") - chatLoads} more times");
                await Until(() => Loads("chat") == chatLoads + 1 && ChatOnBoth(), 20, "the busy skill did not get its second device back");
                Expect(Loads("image") == 1, $"image was loaded {Loads("image")} times");
            }
            finally
            {
                stop.Cancel();
                if (pump != null) await pump;
                try { Task<string>[] all; lock (chats) all = chats.ToArray(); await Task.WhenAll(all); } // throws when one failed
                finally { foreach (var m in g.Members) Kill(m); }
            }
        }
    }
}
