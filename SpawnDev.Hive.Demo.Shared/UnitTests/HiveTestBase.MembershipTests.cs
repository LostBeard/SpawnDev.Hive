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
        /// A registry signed by a co-owner: the root alone does not prove it, and the error says what is missing. With the trust state the
        /// device kept, the same membership starts.
        /// </summary>
        [TestMethod]
        public async Task Membership_CoOwnersRegistry_NeedsTheTrustState()
        {
            var h = await NewMembershipHiveAsync("A");
            var coOwner = await SwarmKey.GenerateAsync(Crypto);
            async Task<byte[]> Signed(SwarmKey by, ulong seq) => (await SwarmRegistry.CreateSignedAsync(by, h.HiveId, seq,
                new[] { new SwarmMember(h.Keys[0].PublicKey, SwarmRole.Coordinator, 30, "A", 1) },
                new[] { new SwarmOwner(h.Root.PublicKey, "root", 1), new SwarmOwner(coOwner.PublicKey, "co-owner", 1) }, Array.Empty<SwarmRevocation>())).ToWire();
            var device = new RegistryVerifier(Crypto, h.HiveId, h.Root.PublicKey);
            Expect(await device.AcceptAsync(await Signed(h.Root, 1)) == RegistryDecision.Accepted, "the root's registry was refused");
            var second = await Signed(coOwner, 2);
            Expect(await device.AcceptAsync(second) == RegistryDecision.Accepted, "the co-owner's registry was refused");

            var m = new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, second, "ws://unused/announce");
            Exception? refused = null;
            try { await m.VerifierAsync(Crypto); } catch (Exception ex) { refused = ex; }
            Expect(refused is InvalidOperationException && refused.Message.Contains("TrustState"), $"without the trust state: expected an error that names it, got {refused?.Message ?? "no error"}");
            var v = await (m with { TrustState = device.ExportTrustState() }).VerifierAsync(Crypto);
            Expect(v.Current?.Seq == 2, $"with the trust state the device holds {v.Current?.Seq}, expected 2");
        }

        /// <summary>
        /// Two owners changed the hive while apart, so there are two registries with one number. The member that held the dropped one keeps the
        /// other for its next start too, although the number is the same, and is told which change was dropped.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Member_ForkedRegistry_KeptAndTold()
        {
            var h = await NewMembershipHiveAsync("A");
            async Task<byte[]> Named(string name) => (await SwarmRegistry.CreateSignedAsync(h.Root, h.HiveId, 2,
                new[] { new SwarmMember(h.Keys[0].PublicKey, SwarmRole.Coordinator, 30, name, 1) },
                new[] { new SwarmOwner(h.Root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>())).ToWire();
            var (dropped, stands) = (await Named("one"), await Named("two"));
            var probe = new RegistryVerifier(Crypto, h.HiveId, h.Root.PublicKey);
            Expect(await probe.AcceptAsync(dropped) == RegistryDecision.Accepted, "the first of the two was refused");
            if (await probe.AcceptAsync(stands) != RegistryDecision.Accepted) (dropped, stands) = (stands, dropped);

            var kept = new List<byte[]>();
            var told = new List<RegistryFork>();
            async Task KeptCount(int n)
            {
                var by = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < by) { lock (kept) if (kept.Count >= n) return; await Task.Delay(20); }
            }
            await using var a = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions, KeepRegistry = w => { lock (kept) kept.Add(w); return Task.CompletedTask; } });
            a.RegistryForked += f => { lock (told) told.Add(f); };
            Expect(await a.AcceptRegistryAsync(dropped) == RegistryDecision.Accepted, "the member refused the first of the two");
            await KeptCount(1);
            Expect(await a.AcceptRegistryAsync(stands) == RegistryDecision.Accepted, "the member refused the one that stands");
            await KeptCount(2);
            Expect(await a.AcceptRegistryAsync(dropped) == RegistryDecision.NotNewer, "the member went back to the dropped one");
            await Task.Delay(300);
            lock (kept) Expect(kept.Count == 2 && kept[0].AsSpan().SequenceEqual(dropped) && kept[1].AsSpan().SequenceEqual(stands),
                $"kept {kept.Count} registries, expected 2: the first, then the one that stands");
            lock (told) Expect(told.Count == 1 && told[0].Dropped.ToWire().AsSpan().SequenceEqual(dropped) && told[0].Kept.ToWire().AsSpan().SequenceEqual(stands) && told[0].WasCurrent,
                $"told {told.Count} time(s), expected once with the dropped registry and the one that stands");
        }

        /// <summary>
        /// Worf, 2026-12-27: a person settled a conflict, the app then left the hive, and at the next start the conflict was there again: the keep
        /// ran on another thread and nobody waited for it. When DisposeAsync returns, the last registry and trust state are kept.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Member_Dispose_WaitsForTheLastKeep()
        {
            var h = await NewMembershipHiveAsync("A");
            byte[]? registry = null, trust = null;
            // A store that takes its time, as a disk or IndexedDB on a busy device does.
            var m = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                new HiveMemberOptions
                {
                    ConfigureSocket = TrackerSocketOptions,
                    KeepRegistry = async w => { await Task.Delay(300); registry = w; },
                    KeepTrustState = async w => { await Task.Delay(300); trust = w; },
                });
            var second = await h.Registry(2);
            Expect(await m.AcceptRegistryAsync(second) == RegistryDecision.Accepted, "the member refused the newer registry");
            await m.DisposeAsync();
            Expect(registry != null && registry.AsSpan().SequenceEqual(second), $"the registry accepted just before the end was {(registry == null ? "not kept" : "kept as another one")}");
            Expect(trust != null, "no trust state was kept");
            var next = await RegistryVerifier.RestoreAsync(Crypto, h.HiveId, trust!);
            Expect(next.Current?.Seq == 2, $"the kept trust state is at registry {next.Current?.Seq}, expected 2");
        }

        /// <summary>A trust state that could not be kept is not forgotten: the end of the membership tries once more, without a new change.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Member_Dispose_KeepsWhatFailedBefore()
        {
            var h = await NewMembershipHiveAsync("A");
            byte[]? trust = null;
            int calls = 0, failed = 0;
            var m = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                new HiveMemberOptions
                {
                    ConfigureSocket = TrackerSocketOptions,
                    OnMember = x => x.KeepTrustStateFailed += _ => Interlocked.Increment(ref failed),
                    KeepTrustState = w => Interlocked.Increment(ref calls) == 1 ? Task.FromException(new IOException("the disk is full")) : Task.FromResult(trust = w),
                });
            var by = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref failed) == 0 && DateTime.UtcNow < by) await Task.Delay(20);
            Expect(failed == 1 && trust == null, $"setup: expected one failed keep and nothing kept, got {failed} failed");
            await m.DisposeAsync();
            Expect(calls == 2 && trust != null, $"the state that could not be kept was {(trust == null ? "lost" : "kept")} after {calls} call(s), expected kept with the second");
        }

        /// <summary>An app that leaves from inside a keep (the new registry no longer names this device) does not wait for itself.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Member_DisposedInsideAKeep_Ends()
        {
            var h = await NewMembershipHiveAsync("A");
            HiveMember? m = null;
            var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            m = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                new HiveMemberOptions
                {
                    ConfigureSocket = TrackerSocketOptions,
                    KeepRegistry = async _ => { await m!.DisposeAsync(); left.TrySetResult(); },
                });
            Expect(await m.AcceptRegistryAsync(await h.Registry(2)) == RegistryDecision.Accepted, "the member refused the newer registry");
            Expect(await Task.WhenAny(left.Task, Task.Delay(15_000)) == left.Task, "DisposeAsync inside KeepRegistry did not return within 15 s: it waits for itself");
        }

        /// <summary>
        /// HiveMemberOptions.OnMember (Worf, 2026-12-25): an app gets the member before it starts, so an event that is raised once cannot come before
        /// its handler. The mark for "before": the tracker offers no TURN, and the member says so while it starts.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Member_OnMember_GivenTheMemberBeforeItStarts()
        {
            var h = await NewMembershipHiveAsync("A");
            var order = new List<string>();
            var seen = new List<HiveMember>();
            await using var a = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                new HiveMemberOptions
                {
                    ConfigureSocket = TrackerSocketOptions,
                    UseTrackerTurn = true,
                    OnTurnWarning = _ => { lock (order) order.Add("starting"); },
                    OnMember = m => { lock (order) { order.Add("member"); seen.Add(m); } },
                });
            lock (order)
            {
                Expect(seen.Count == 1 && ReferenceEquals(seen[0], a), $"OnMember was called {seen.Count} time(s){(seen.Count == 1 ? ", with another member" : "")}, expected once with the one that StartAsync returns");
                Expect(string.Join(",", order) == "member,starting", $"the order was {string.Join(",", order)}, expected the member before it starts");
            }
        }

        /// <summary>
        /// An app that was stopped after it kept a registry and before it kept the trust state starts with a registry that is one newer than the trust
        /// state's, signed by another owner. Whether that one follows is not known, so it stays open for a device that knows (RegistryForked).
        /// </summary>
        [TestMethod]
        public async Task Membership_RegistryNewerThanTheTrustState_StaysOpen()
        {
            var h = await NewMembershipHiveAsync("A", "B");
            var members = h.Keys.Select(k => new SwarmMember(k.PublicKey, SwarmRole.Coordinator, 20, "device", 1)).ToArray();
            var owners = new[] { new SwarmOwner(h.Root.PublicKey, "root", 1), new SwarmOwner(h.Keys[1].PublicKey, "B", 1) };
            async Task<byte[]> Signed(SwarmKey by, ulong seq) => (await SwarmRegistry.CreateSignedAsync(by, h.HiveId, seq, members, owners, Array.Empty<SwarmRevocation>())).ToWire();
            var own = new RegistryVerifier(Crypto, h.HiveId, h.Root.PublicKey);
            var (first, second, third) = (await Signed(h.Root, 1), await Signed(h.Root, 2), await Signed(h.Keys[1], 3));
            foreach (var r in new[] { first, second }) Expect(await own.AcceptAsync(r) == RegistryDecision.Accepted, "test setup: the first two registries");
            var trust = own.ExportTrustState();
            foreach (var (registry, seq, format, what) in new[] { (second, 2ul, RegistryVerifier.TrustStateFormatWithProof, "nothing newer"), (third, 3ul, RegistryVerifier.TrustStateFormatUnsettled, "one newer") })
            {
                var v = await new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, registry, TrackerUrl) { TrustState = trust }.VerifierAsync(Crypto);
                Expect(v.Current?.Seq == seq, $"{what}: the device holds {v.Current?.Seq}, expected {seq}");
                Expect(v.ExportTrustState()[0] == format, $"{what}: the trust state has format {v.ExportTrustState()[0]}, expected {format}");
            }
        }

        /// <summary>
        /// HiveMemberOptions.OnNode (Data, 2026-12-02): an app gets the node as soon as it exists, before it starts and before any
        /// session, so a host that observes it (SpawnDev.AI's worker host) cannot miss a directive that arrives early. Called once,
        /// with the member's own node, before StartAsync returns.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Member_OnNode_GivenTheNodeBeforeItStarts()
        {
            var h = await NewMembershipHiveAsync("A");
            var seen = new List<HiveNode>();
            HiveMember? a = null;
            try
            {
                a = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                    new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions, OnNode = n => { lock (seen) seen.Add(n); } });
                lock (seen) Expect(seen.Count == 1 && ReferenceEquals(seen[0], a.Node), $"OnNode was called {seen.Count} time(s){(seen.Count == 1 ? ", with another node" : "")}, expected once with the member's node");
            }
            finally
            {
                if (a != null) await a.DisposeAsync();
            }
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
            // SpeedFactor 4: A's planned time for "s" is B's expected 0.1 s / 4 = 0.025 s, which differs from the 0.1 s the router falls
            // back to, so the route's estimate shows the coordinator's planned time reached B over the wire (placement extension 3).
            var hostA = new HiveTestHost("test", 8 * GBx, new[] { "s" }, TimeSpan.FromMilliseconds(100)) { SpeedFactor = 4 };
            var nodeOptions = new HiveNodeOptions
            {
                AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
                AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), PickTimeout = TimeSpan.FromSeconds(25),
            };
            HiveMember? a = null, b = null;
            // (count raised, Sessions read in the handler): SessionsChanged must fire AFTER the set changes, so the two agree.
            var changedA = new List<(int Raised, int Read)>();
            try
            {
                a = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(2), TrackerUrl), hostA,
                    new HiveMemberOptions { Node = nodeOptions, ConfigureSocket = TrackerSocketOptions, KeepRegistry = w => Keep(keptA, w) });
                var memberA = a;
                a.SessionsChanged += n => { lock (changedA) changedA.Add((n, memberA.Sessions)); };
                b = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[1], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                    new HiveMemberOptions { Node = nodeOptions, ConfigureSocket = TrackerSocketOptions, KeepRegistry = w => Keep(keptB, w) });
                var by = DateTime.UtcNow.AddSeconds(60);
                while ((a.Sessions < 1 || b.Sessions < 1) && DateTime.UtcNow < by) await Task.Delay(200);
                Expect(a.Sessions >= 1 && b.Sessions >= 1, $"the two members did not meet through the tracker within 60 s (A {a.Sessions}, B {b.Sessions})");
                // The set changes first, then the event is raised: on the desktop the loop above can look in between.
                by = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < by) { lock (changedA) if (changedA.Count > 0 && changedA[^1].Raised == a.Sessions) break; await Task.Delay(50); }
                lock (changedA) Expect(changedA.Count > 0 && changedA.All(c => c.Raised == c.Read) && changedA[^1].Raised == a.Sessions,
                    $"A's SessionsChanged must fire after the session set changes, with the count Sessions then reads: [{string.Join(",", changedA)}], Sessions {a.Sessions}");

                by = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < by) { lock (keptB) if (keptB.Contains(2)) break; await Task.Delay(100); }
                lock (keptB) Expect(keptB.SequenceEqual(new ulong[] { 2 }) && b.Registry?.Seq == 2, $"B kept [{string.Join(",", keptB)}] (holds {b.Registry?.Seq}): it should keep registry 2, learned in the handshake");

                var skill = new HiveSkill("s", new[] { new HiveModel("s", 1 * GBx) });
                using (var route = await b.Node.PickAsync(skill, 0.1, Guid.NewGuid()))
                {
                    Expect(route.PeerId == a.DeviceId, $"B's request for A's skill went to {route.PeerId[..8]}, not A");
                    var est = route.Candidates.SingleOrDefault(c => c.PeerId == a.DeviceId);
                    // Ready: A has "s" (1 GB) on disk, so 2 s (LoadSecondsPerGB) until its Load is acknowledged, 0 after.
                    Expect(est != null && Math.Abs(est.SecondsPerRequest - 0.025) < 1e-9 && (est.ReadySeconds == 0 || Math.Abs(est.ReadySeconds - 2) < 1e-9)
                        && Math.Abs(route.EstimatedSeconds - (est.ReadySeconds + 0.025)) < 1e-9,
                        $"the route's estimate for A must be ready (0 or 2 s) + the coordinator's planned 0.1 s / SpeedFactor 4 = 0.025 s: {string.Join("; ", route.Candidates)} est {route.EstimatedSeconds}");
                }
                // Once A holds the model the ready term is 0.
                var readyBy = DateTime.UtcNow.AddSeconds(15);
                double lastReady = -1;
                while (DateTime.UtcNow < readyBy)
                {
                    using (var r2 = await b.Node.PickAsync(skill, 0.1, Guid.NewGuid())) lastReady = r2.Candidates.Single(c => c.PeerId == a.DeviceId).ReadySeconds;
                    if (lastReady == 0) break;
                    await Task.Delay(200);
                }
                Expect(lastReady == 0, $"A's ready time did not drop to 0 once it holds the model (last {lastReady} s)");

                var third = await h.Registry(3); // one registry: signing again makes another one with the same number (its time differs)
                Expect(await a.AcceptRegistryAsync(third) == RegistryDecision.Accepted, "A refused registry 3");
                Expect(await a.AcceptRegistryAsync(third) == RegistryDecision.NotNewer, "A accepted registry 3 twice");
                by = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < by) { lock (keptA) if (keptA.Count > 0) break; await Task.Delay(50); }
                await Task.Delay(300);
                lock (keptA) Expect(keptA.SequenceEqual(new ulong[] { 3 }), $"A kept [{string.Join(",", keptA)}]: only registry 3 (its starting 2 is already kept; 3 once)");

                // B leaves: A's session closes and SessionsChanged reports it, after the set changed.
                await b.DisposeAsync(); b = null;
                by = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < by) { lock (changedA) if (changedA[^1].Raised == 0) break; await Task.Delay(100); }
                lock (changedA) Expect(changedA[^1] == (0, 0), $"A's SessionsChanged did not report 0 within 30 s of B leaving: [{string.Join(",", changedA)}]");
            }
            finally
            {
                if (a != null) await a.DisposeAsync();
                if (b != null) await b.DisposeAsync();
            }
        }

        /// <summary>
        /// Swarm 0.3.2's registry push through members (Lore: "the owner removes a CONNECTED device"): A and B are connected; A adopts
        /// a registry that no longer lists B; B learns it over the open session within seconds and raises RemovedFromHive.
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public async Task Member_RemovedWhileConnected_RaisesRemovedFromHive()
        {
            var h = await NewMembershipHiveAsync("A", "B");
            var r2 = (await SwarmRegistry.CreateSignedAsync(h.Root, h.HiveId, 2,
                new[] { new SwarmMember(h.Keys[0].PublicKey, SwarmRole.Coordinator, 30, "A", 1) },
                new[] { new SwarmOwner(h.Root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>())).ToWire();
            var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            HiveMember? a = null, b = null;
            try
            {
                a = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[0], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                    new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions });
                b = await HiveMember.StartAsync(Crypto, new HiveMembership(h.Keys[1], h.Root.PublicKey, h.HiveId, await h.Registry(1), TrackerUrl), null,
                    new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions });
                b.RemovedFromHive += () => removed.TrySetResult();
                var by = DateTime.UtcNow.AddSeconds(60);
                while ((a.Sessions < 1 || b.Sessions < 1) && DateTime.UtcNow < by) await Task.Delay(200);
                Expect(a.Sessions >= 1 && b.Sessions >= 1, "the two members did not meet within 60 s");
                Expect(await a.AcceptRegistryAsync(r2) == RegistryDecision.Accepted, "A refused the registry without B");
                Expect(await Task.WhenAny(removed.Task, Task.Delay(10_000)) == removed.Task, "B, still connected, was not told it was removed");
            }
            finally
            {
                if (a != null) await a.DisposeAsync();
                if (b != null) await b.DisposeAsync();
            }
        }

        /// <summary>
        /// HiveMemberOptions.UseTrackerTurn reaches the member's connector, and HiveMember.HandshakeFailed passes its failures
        /// through (Lore: the Studio says "this device needs an update" on LocalVersionTooOld). The test tracker offers no TURN, so
        /// the member calls OnTurnWarning (during StartAsync) and still starts. B's registry is older; A's NEWER one no longer lists B, so A refuses B's
        /// handshake (PeerNotEnrolled) and raises HandshakeFailed.
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public async Task Member_TrackerTurnWarning_And_HandshakeFailedPassThrough()
        {
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var a = await SwarmKey.GenerateAsync(Crypto);
            var b = await SwarmKey.GenerateAsync(Crypto);
            var owners = new[] { new SwarmOwner(root.PublicKey, "root", 1) };
            var r1 = (await SwarmRegistry.CreateSignedAsync(root, hiveId, 1, new[] { new SwarmMember(a.PublicKey, SwarmRole.Coordinator, 20, "A", 1), new SwarmMember(b.PublicKey, SwarmRole.Coordinator, 10, "B", 1) }, owners, Array.Empty<SwarmRevocation>())).ToWire();
            var r2 = (await SwarmRegistry.CreateSignedAsync(root, hiveId, 2, new[] { new SwarmMember(a.PublicKey, SwarmRole.Coordinator, 20, "A", 1) }, owners, Array.Empty<SwarmRevocation>())).ToWire();
            var warned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = new TaskCompletionSource<SpawnDev.Swarm.Handshake.SwarmHandshakeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            HiveMember? ma = null, mb = null;
            try
            {
                ma = await HiveMember.StartAsync(Crypto, new HiveMembership(a, root.PublicKey, hiveId, r2, TrackerUrl), null,
                    new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions, UseTrackerTurn = true, OnTurnWarning = w => warned.TrySetResult(w) });
                Expect(warned.Task.IsCompleted, "OnTurnWarning was not called for a tracker that offers no TURN");
                ma.HandshakeFailed += r => failed.TrySetResult(r);
                mb = await HiveMember.StartAsync(Crypto, new HiveMembership(b, root.PublicKey, hiveId, r1, TrackerUrl), null,
                    new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions });
                Expect(await Task.WhenAny(failed.Task, Task.Delay(60_000)) == failed.Task, "HandshakeFailed was not raised for a peer the registry no longer lists");
                Expect(failed.Task.Result.Failure == SpawnDev.Swarm.Handshake.HandshakeFailure.PeerNotEnrolled, $"HandshakeFailed carried {failed.Task.Result.Failure}, expected PeerNotEnrolled");
            }
            finally
            {
                if (ma != null) await ma.DisposeAsync();
                if (mb != null) await mb.DisposeAsync();
            }
        }

        /// <summary>
        /// Owner takeover through a member (Swarm 0.3.0; Lore, Data): the member keeps its trust state at start and after a takeover,
        /// a restart from the kept state follows the new root (the membership's RootPublicKey stays the original), and a conflict
        /// is surfaced, kept, and still unresolved after a restart.
        /// </summary>
        [TestMethod(Timeout = 120_000)]
        public async Task Member_Takeover_KeepsTrustState_RestartFollowsPin_ConflictKept()
        {
            var root = await SwarmKey.GenerateAsync(Crypto);
            var co = await SwarmKey.GenerateAsync(Crypto);
            var device = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var owners = new[] { new SwarmOwner(root.PublicKey, "root", 1), new SwarmOwner(co.PublicKey, "co-owner", 1) };
            var members = new[] { new SwarmMember(device.PublicKey, SwarmRole.Coordinator, 10, "member", 1) };
            var r1 = (await SwarmRegistry.CreateSignedAsync(root, hiveId, 1, members, owners, Array.Empty<SwarmRevocation>())).ToWire();
            var membership = new HiveMembership(device, root.PublicKey, hiveId, r1, TrackerUrl);
            byte[]? kept = null;
            var keeps = 0;
            Task Keep(byte[] blob) { lock (this) { kept = blob; keeps++; } return Task.CompletedTask; }
            async Task<byte[]> WaitKept(Func<RegistryVerifier, bool> done, string what)
            {
                var by = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < by)
                {
                    byte[]? blob; lock (this) blob = kept;
                    if (blob != null && done(await RegistryVerifier.RestoreAsync(Crypto, hiveId, blob))) return blob;
                    await Task.Delay(50);
                }
                throw new Exception($"the member did not keep {what} within 10 s");
            }
            var options = new HiveMemberOptions { ConfigureSocket = TrackerSocketOptions, KeepTrustState = Keep };

            HiveMember? m = null;
            try
            {
                m = await HiveMember.StartAsync(Crypto, membership, null, options);
                await WaitKept(v => v.Current?.Seq == 1, "its starting state");
                var takeover = await RootRotation.CreateTakeoverAsync(co, hiveId, root.PublicKey, 1, 1);
                RootRotation? rotated = null;
                m.RootRotated += r => rotated = r;
                Expect(await m.AcceptRootRotationAsync(takeover.ToWire()) == RegistryDecision.Accepted, "the member refused the takeover");
                Expect(rotated != null && m.PinnedRoot.AsSpan().SequenceEqual(co.PublicKey), "RootRotated / PinnedRoot did not follow the takeover");
                var afterTakeover = await WaitKept(v => v.PinnedRoot.AsSpan().SequenceEqual(co.PublicKey), "the takeover");
                await m.DisposeAsync(); m = null;

                // Restart from the kept state: the pin is the co-owner, and the new root's registry is accepted.
                m = await HiveMember.StartAsync(Crypto, membership with { TrustState = afterTakeover }, null, options);
                Expect(m.PinnedRoot.AsSpan().SequenceEqual(co.PublicKey), "the restarted member did not follow the takeover");
                var r2 = (await SwarmRegistry.CreateSignedAsync(co, hiveId, 2, members, new[] { new SwarmOwner(co.PublicKey, "root", 1) },
                    new[] { new SwarmRevocation(root.PublicKey, 2, "lost") })).ToWire();
                Expect(await m.AcceptRegistryAsync(r2) == RegistryDecision.Accepted, "the restarted member refused the new root's registry");

                // A rival out of the old root (a thief holding it): surfaced, kept, and still unresolved after a restart.
                RotationConflict? surfaced = null;
                m.RotationConflicted += c => surfaced = c;
                var thief = await SwarmKey.GenerateAsync(Crypto);
                var rival = await RootRotation.CreateSignedAsync(root, hiveId, thief.PublicKey, 1);
                Expect(await m.AcceptRootRotationAsync(rival.ToWire()) == RegistryDecision.Conflict, "the rival was not a conflict");
                Expect(surfaced != null && m.Conflict != null, "the conflict was not surfaced");
                var conflicted = await WaitKept(v => v.IsConflicted, "the conflict");
                await m.DisposeAsync(); m = null;
                m = await HiveMember.StartAsync(Crypto, membership with { TrustState = conflicted }, null, options);
                Expect(m.Conflict != null, "the restarted member forgot the conflict");
                await m.ResolveConflictAsync(takeover);
                Expect(m.Conflict == null && m.PinnedRoot.AsSpan().SequenceEqual(co.PublicKey), "resolving on the member did not keep the takeover");
            }
            finally
            {
                if (m != null) await m.DisposeAsync();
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
