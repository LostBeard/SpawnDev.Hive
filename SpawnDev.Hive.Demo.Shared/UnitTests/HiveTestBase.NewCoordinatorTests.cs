using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>
    /// A new coordinator starts without knowing what is asked for and what is loaded where; both come from the other devices. Until it has
    /// heard from them it must not take what it does not know for "nobody needs it" (2026-12-25).
    /// </summary>
    public abstract partial class HiveTestBase
    {
        // A is the coordinator, B is the next one. Every device can hold one of the models; A none, when it has none on disk.
        private async Task<(Gate Gate, List<HivePlan> Plans, List<string> Directives)> NewCoordinatorHiveAsync(HiveNodeOptions options, string onA, params (string Name, string OnDisk)[] others)
        {
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var all = others.Prepend((Name: "A", OnDisk: onA)).ToArray();
            var keys = new List<SwarmKey>();
            foreach (var _ in all) keys.Add(await SwarmKey.GenerateAsync(Crypto));
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                all.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, (ushort)(90 - i * 10), n.Name, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            var (g, plans, directives) = (new Gate(), new List<HivePlan>(), new List<string>());
            for (int i = 0; i < all.Length; i++)
            {
                var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey);
                Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry");
                var m = await NewGateMemberAsync(all[i].Name, keys[i], v, new HiveTestHost("test", all[i].OnDisk == "" ? GB : Slot, new[] { all[i].OnDisk }, TimeSpan.FromMilliseconds(200)), options);
                m.Node.DirectiveReceived += d => { lock (directives) directives.Add($"{d.Kind} {d.SkillKey} at {m.Name}"); };
                if (i == 1) m.Node.Planned += p => { lock (plans) plans.Add(p); };
                g.Members.Add(m);
            }
            for (int i = 0; i < all.Length; i++)
                for (int j = i + 1; j < all.Length; j++) await LinkAsync(g, g.Members[i], g.Members[j]);
            foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
            return (g, plans, directives);
        }

        private static string Where(Gate g, IReadOnlyDictionary<string, IReadOnlyList<string>>? placement) => placement == null ? "none" : string.Join(" ", placement.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key}@{string.Join("+", p.Value.Select(id => g.Members.First(m => Convert.ToHexString(m.Key.PublicKey).Equals(id, StringComparison.OrdinalIgnoreCase)).Name).Order())}"));

        // Kills A, waits until B has planned for the given time, and returns what each of B's plans placed where. Silent: A's connections stay
        // open and nobody answers there, as for a while after a device has lost its power.
        private static async Task<List<string>> TakenOverAsync(Gate g, List<HivePlan> plans, List<string> directives, TimeSpan watch, bool silent = false)
        {
            lock (directives) directives.Clear();
            if (silent) { g["A"].Host.StateDelay = TimeSpan.FromMinutes(5); g["A"].Killed = true; g["A"].Node.Dispose(); g["A"].Coordinator.Dispose(); } else Kill(g["A"]);
            for (int i = 0; i < 400; i++) { lock (plans) if (plans.Count > 0) break; await Task.Delay(50); }
            await Task.Delay(watch);
            lock (plans) { Expect(plans.Count > 0, $"B did not take over: {g["B"].Node.DebugState()}"); return plans.Select(p => Where(g, p.Placement)).ToList(); }
        }

        /// <summary>
        /// The coordinator goes while nothing is being answered. The next one leaves every model where it is: the devices' demand counts,
        /// also when their next regular report is not due yet.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task NewCoordinator_LeavesTheModelsWhereTheyAre()
        {
            // The default is a report every 5 s; with 20 none happens to be due when B takes over.
            var (g, plans, directives) = await NewCoordinatorHiveAsync(new HiveNodeOptions { DemandInterval = TimeSpan.FromSeconds(20) }, "", ("B", "chat"), ("C", "image"));
            try
            {
                foreach (var s in new[] { "chat", "image" }) await RequestAsync(g, g["C"], SixSkill(s), 20);
                Expect(Where(g, g["C"].Node.Placement?.Placement) == "chat@B image@C", $"unexpected start: {Where(g, g["C"].Node.Placement?.Placement)}");
                var placed = await TakenOverAsync(g, plans, directives, TimeSpan.FromSeconds(4));
                lock (directives) Expect(directives.Count == 0, $"the new coordinator moved models: {string.Join(", ", directives)}; its plans: {string.Join(" | ", placed)}");
                Expect(placed.All(p => p == "chat@B image@C"), $"the new coordinator forgot a place: {string.Join(" | ", placed)}");
                foreach (var s in new[] { "chat", "image" }) await RequestAsync(g, g["C"], SixSkill(s), 20);
            }
            finally { foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m); }
        }

        /// <summary>
        /// D, the only one with image, is slow to tell the new coordinator what it holds, longer than that waits for its first plan. It keeps
        /// its place and is asked meanwhile, and no other device gives up its model for image.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task NewCoordinator_WaitsForASlowDevice()
        {
            var (g, plans, directives) = await NewCoordinatorHiveAsync(new HiveNodeOptions { DemandInterval = TimeSpan.FromSeconds(1) }, "", ("B", "chat"), ("C", "chat"), ("D", "image"));
            try
            {
                for (int i = 0; i < 30; i++) await RequestAsync(g, g["C"], SixSkill("chat"), 5); // one a second over the window: two devices
                await RequestAsync(g, g["C"], SixSkill("image"), 20);
                for (int i = 0; i < 200 && Where(g, g["C"].Node.Placement?.Placement) != "chat@B+C image@D"; i++) await Task.Delay(50);
                Expect(Where(g, g["C"].Node.Placement?.Placement) == "chat@B+C image@D", $"unexpected start: {Where(g, g["C"].Node.Placement?.Placement)}");
                g["D"].Host.StateDelay = TimeSpan.FromSeconds(5);
                var placed = await TakenOverAsync(g, plans, directives, TimeSpan.FromMilliseconds(500));
                var started = Environment.TickCount64;
                var by = await RequestAsync(g, g["C"], SixSkill("image"), 20);
                var took = Environment.TickCount64 - started;
                await Task.Delay(8000);
                lock (plans) placed = plans.Select(p => Where(g, p.Placement)).ToList();
                lock (directives) Expect(directives.Count == 0, $"the new coordinator moved models: {string.Join(", ", directives)}; image was answered by {by} after {took} ms; plans: {string.Join(" | ", placed)}");
                Expect(placed.All(p => p == "chat@B+C image@D"), $"the new coordinator forgot a place: {string.Join(" | ", placed)}");
                Expect(by == "D" && took < 1000, $"image was answered by {by} after {took} ms");
            }
            finally { foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m); }
        }

        /// <summary>
        /// The old coordinator is not such a slow device, although it still looks connected: its lease ran out. What only it had is placed anew
        /// in the first plan, and no request is sent to it any more.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task NewCoordinator_DoesNotWaitForTheOldOne()
        {
            var (g, plans, directives) = await NewCoordinatorHiveAsync(new HiveNodeOptions { DemandInterval = TimeSpan.FromSeconds(1) }, "image", ("B", "chat"), ("C", "chat"));
            try
            {
                for (int i = 0; i < 30; i++) await RequestAsync(g, g["C"], SixSkill("chat"), 5);
                await RequestAsync(g, g["C"], SixSkill("image"), 20);
                for (int i = 0; i < 200 && Where(g, g["C"].Node.Placement?.Placement) != "chat@B+C image@A"; i++) await Task.Delay(50);
                Expect(Where(g, g["C"].Node.Placement?.Placement) == "chat@B+C image@A", $"unexpected start: {Where(g, g["C"].Node.Placement?.Placement)}");
                var placed = await TakenOverAsync(g, plans, directives, TimeSpan.FromSeconds(1), silent: true);
                Expect(placed.All(p => !p.Contains('A')) && placed[0] is "chat@B image@C" or "chat@C image@B", $"the old coordinator is still planned with, or image has no place: {string.Join(" | ", placed)}");
                var by = await RequestAsync(g, g["C"], SixSkill("image"), 20);
                Expect(by is "B" or "C", $"image was answered by {by}");
            }
            finally { foreach (var m in g.Members) Kill(m); }
        }

        /// <summary>
        /// Before a device gives up its model for a skill without a place, every device has been asked. D has room, but answers a second after the
        /// others: image goes there, and chat keeps both of its places.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task NewCoordinator_HearsEverybodyBeforeAnyoneGivesWay()
        {
            var (g, plans, directives) = await NewCoordinatorHiveAsync(new HiveNodeOptions { DemandInterval = TimeSpan.FromSeconds(1) }, "image", ("B", "chat"), ("C", "chat"), ("D", "other"));
            try
            {
                for (int i = 0; i < 30; i++) await RequestAsync(g, g["C"], SixSkill("chat"), 5);
                await RequestAsync(g, g["C"], SixSkill("image"), 20);
                for (int i = 0; i < 200 && Where(g, g["C"].Node.Placement?.Placement) != "chat@B+C image@A"; i++) await Task.Delay(50);
                Expect(Where(g, g["C"].Node.Placement?.Placement) == "chat@B+C image@A", $"unexpected start: {Where(g, g["C"].Node.Placement?.Placement)}");
                g["D"].Host.StateDelay = TimeSpan.FromSeconds(1);
                var placed = await TakenOverAsync(g, plans, directives, TimeSpan.FromSeconds(4));
                Expect(placed.All(p => p == "chat@B+C image@D"), $"expected image on D, which has room: {string.Join(" | ", placed)}");
                lock (directives) Expect(directives.SequenceEqual(new[] { "Load image at D" }), $"expected one load: {string.Join(", ", directives)}");
            }
            finally { foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m); }
        }

        /// <summary>What the planner does with pairs it may not judge: they stay, count as places, and nothing is unloaded or evicted for them.</summary>
        [TestMethod]
        public void NewCoordinator_Planner_PresumedPairsStay()
        {
            var peers = new[] { Peer("b", Slot, new[] { Six("chat") }, new[] { "image" }), Peer("c", Slot, new[] { Six("chat") }, new[] { "image" }), Peer("e", Slot, new[] { Six("speech") }, new[] { "chat" }) };
            var demand = new[] { Want(SixSkill("chat"), rps: 12, secs: 0.2), Want(SixSkill("image"), rps: 0.05, secs: 0.1) }; // chat would like a third peer
            var before = Placed(("chat", new[] { "b", "c" }), ("image", new[] { "d" }), ("speech", new[] { "e" }));
            var plan = HivePlanner.Plan(new HiveSnapshot(peers, demand, before) { Presumed = new[] { ("b", "chat"), ("d", "image"), ("e", "speech") } });
            Expect(plan.Directives.Count == 0 && On(plan, "chat").Count == 2 && On(plan, "image").SequenceEqual(new[] { "d" }) && On(plan, "speech").SequenceEqual(new[] { "e" }),
                $"d has not answered and nobody has said yet whether speech is asked for: expected no change: {Show(plan)}");
            // Once both are known to be wrong, the places go.
            var known = HivePlanner.Plan(new HiveSnapshot(peers, demand, plan.Placement, plan.Retiring));
            Expect(On(known, "speech").Count == 0 && On(known, "image").Count == 1 && !On(known, "image").Contains("d") && known.Directives.Count > 0, $"expected image on a peer that is there, in speech's place: {Show(known)}");
        }
    }
}
