using SpawnDev.Hive.Membership;
using SpawnDev.Hive.Planning;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>The membership pieces lifted from SpawnGen (Lore, 769538a): HiveMembership, HiveMember, HiveTabLeadership.</summary>
    public abstract partial class HiveTestBase
    {
        private async Task<(SwarmKey Root, byte[] HiveId, SwarmKey[] Keys, Func<ulong, Task<byte[]>> Registry)> NewMembershipHiveAsync(params string[] names)
        {
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var keys = new SwarmKey[names.Length];
            for (int i = 0; i < names.Length; i++) keys[i] = await SwarmKey.GenerateAsync(Crypto);
            async Task<byte[]> Registry(ulong seq) => (await SwarmRegistry.CreateSignedAsync(root, hiveId, seq,
                names.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, (ushort)(30 - i * 10), n, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>())).ToWire();
            return (root, hiveId, keys, Registry);
        }

        /// <summary>A membership verifies against its pinned root; the same registry under another hive's root is refused with a clear error.</summary>
        [TestMethod]
        public async Task Membership_Verifier_AcceptsItsHive_RefusesAnother()
        {
            var h = await NewMembershipHiveAsync("A");
            var m = new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), "ws://unused/announce");
            var v = await m.VerifierAsync(Crypto);
            Expect(v.Current?.Seq == 1 && v.Current.HasRole(h.Keys[0].PublicKey, SwarmRole.Coordinator), "the membership's registry was not adopted");
            var other = await SwarmKey.GenerateAsync(Crypto);
            Exception? refused = null;
            try { await (m with { RootPublicKey = other.PublicKey }).VerifierAsync(Crypto); } catch (Exception ex) { refused = ex; }
            Expect(refused is InvalidOperationException, $"a registry under another root was not refused ({refused?.GetType().Name ?? "no exception"})");
        }

        /// <summary>
        /// Two members started from memberships meet through the test server's tracker and route: B's request for A's skill goes to A.
        /// B starts with registry 1, A with registry 2: B learns 2 in the handshake and KEEPS it (Lore: a member that kept only registries
        /// handed to it restarted with an older one). A's starting registry is not "kept" again; one handed to A later (3) is.
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public async Task Member_TwoMembers_RouteAndKeepNewerRegistries()
        {
            const long GBx = 1_000_000_000;
            var h = await NewMembershipHiveAsync("A", "B");
            var keptA = new List<ulong>();
            var keptB = new List<ulong>();
            Task Keep(List<ulong> into, byte[] wire) { lock (into) into.Add(SwarmRegistry.FromWire(wire).Seq); return Task.CompletedTask; }
            var hostA = new HiveTestHost("test", 8 * GBx, new[] { "s" }, TimeSpan.FromMilliseconds(100));
            var nodeOptions = new HiveNodeOptions
            {
                AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
                AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), PickTimeout = TimeSpan.FromSeconds(25),
            };
            HiveMember? a = null, b = null;
            try
            {
                a = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(2), TrackerUrl), hostA,
                    new HiveMemberOptions { Node = nodeOptions, ConfigureSocket = TrackerSocketOptions, KeepRegistry = w => Keep(keptA, w) });
                b = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[1], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                    new HiveMemberOptions { Node = nodeOptions, ConfigureSocket = TrackerSocketOptions, KeepRegistry = w => Keep(keptB, w) });
                var by = DateTime.UtcNow.AddSeconds(60);
                while ((a.Sessions < 1 || b.Sessions < 1) && DateTime.UtcNow < by) await Task.Delay(200);
                Expect(a.Sessions >= 1 && b.Sessions >= 1, $"the two members did not meet through the tracker within 60 s (A {a.Sessions}, B {b.Sessions})");

                by = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < by) { lock (keptB) if (keptB.Contains(2)) break; await Task.Delay(100); }
                lock (keptB) Expect(keptB.SequenceEqual(new ulong[] { 2 }) && b.Registry?.Seq == 2, $"B kept [{string.Join(",", keptB)}] (holds {b.Registry?.Seq}): it should keep registry 2, learned in the handshake");

                var skill = new HiveSkill("s", new[] { new HiveModel("s", 1 * GBx) });
                using (var route = await b.Node.PickAsync(skill, 0.1, Guid.NewGuid()))
                    Expect(route.PeerId == a.DeviceId, $"B's request for A's skill went to {route.PeerId[..8]}, not A");

                Expect(await a.AcceptRegistryAsync(await h.Registry(3)) == RegistryDecision.Accepted, "A refused registry 3");
                Expect(await a.AcceptRegistryAsync(await h.Registry(3)) == RegistryDecision.NotNewer, "A accepted registry 3 twice");
                by = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < by) { lock (keptA) if (keptA.Count > 0) break; await Task.Delay(50); }
                await Task.Delay(300);
                lock (keptA) Expect(keptA.SequenceEqual(new ulong[] { 3 }), $"A kept [{string.Join(",", keptA)}]: only registry 3 (its starting 2 is already kept; 3 once)");
            }
            finally
            {
                if (a != null) await a.DisposeAsync();
                if (b != null) await b.DisposeAsync();
            }
        }

        /// <summary>
        /// Browser: the tab election on the origin's real LockManager and BroadcastChannel (two leaderships in one page share them as two
        /// tabs do; Lore). The first to start leads, the second waits; "move it here" stops the leader (Releasing awaited) and hands over;
        /// the old leader queues again and takes back over when the new one goes away (disposed, as a closed tab).
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task TabLeadership_ElectHandOverAndTakeBack()
        {
            if (!OperatingSystem.IsBrowser()) return; // Web Locks and BroadcastChannel are browser APIs
            var name = "hive-test-" + Guid.NewGuid().ToString("N");
            var one = new HiveTabLeadership(name);
            var two = new HiveTabLeadership(name);
            async Task Until(Func<bool> cond, string what)
            {
                var by = DateTime.UtcNow.AddSeconds(10);
                while (!cond()) { if (DateTime.UtcNow > by) throw new Exception($"timed out waiting for: {what} (one leader {one.IsLeader}, two leader {two.IsLeader})"); await Task.Delay(20); }
            }
            try
            {
                one.Start();
                await Until(() => one.IsLeader, "the first tab to lead");
                two.Start();
                await Task.Delay(300);
                Expect(one.IsLeader && !two.IsLeader, "two tabs lead at once");
                var released = false;
                one.Releasing += async () => { await Task.Delay(100); released = true; };
                two.AskToLead();
                await Until(() => two.IsLeader, "the asking tab to take over");
                Expect(released && !one.IsLeader, $"the handover did not await Releasing first (released {released}, one leader {one.IsLeader})");
                await two.DisposeAsync(); // the new leader's tab closes
                await Until(() => one.IsLeader, "the old leader (queued again) to take back over");
            }
            finally
            {
                await one.DisposeAsync();
                await two.DisposeAsync();
            }
        }
    }
}
