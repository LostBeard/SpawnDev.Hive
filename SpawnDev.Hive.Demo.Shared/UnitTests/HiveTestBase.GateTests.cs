using System.Collections.Concurrent;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Canonical;
using SpawnDev.Swarm.Coordination;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>
    /// The M2 gate in one process (PLAN-Hive, M2 design): real Swarm sessions (SwarmLink: real RTC, DTLS, the handshake), real
    /// SwarmCoordinators holding the lease, a HiveNode per member planning with HivePlanner, and HiveTestHosts with SpawnDev.AI's rules.
    /// Requests travel on test-only types 0x4F0/0x4F1, as a consumer's would on its own types.
    /// </summary>
    public abstract partial class HiveTestBase
    {
        private const ushort TestRequest = 0x4F0, TestReply = 0x4F1;
        // Holds the receiving session's control-channel dispatch for the given milliseconds (messages behind it wait): makes "the
        // directive is still on its way" deterministic in tests.
        private const ushort TestBlock = 0x4F2;
        private static readonly TimeSpan GateLease = TimeSpan.FromSeconds(2);

        private sealed class GateMember
        {
            public required string Name { get; init; }
            public required SwarmKey Key { get; init; }
            public required RegistryVerifier Verifier { get; init; }
            public required SwarmCoordinator Coordinator { get; init; }
            public required HiveTestHost Host { get; init; }
            public required HiveNode Node { get; init; }
            public List<SwarmLink> Links { get; } = new();
            public bool Killed;
        }

        private sealed class Gate
        {
            public List<GateMember> Members { get; } = new();
            public ConcurrentDictionary<Guid, TaskCompletionSource<(bool Ok, string By)>> Pending { get; } = new();
            public ConcurrentBag<string> Log { get; } = new();
            public GateMember this[string n] => Members.Single(m => m.Name == n);
        }

        private async Task<GateMember> NewGateMemberAsync(string name, SwarmKey key, RegistryVerifier verifier, HiveTestHost host, HiveNodeOptions? options = null)
        {
            var coordinator = new SwarmCoordinator(Crypto, key, verifier, GateLease);
            var node = new HiveNode(coordinator, key.PublicKey, host, options ?? new HiveNodeOptions
            {
                AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
                AdvertWait = TimeSpan.FromSeconds(1), RetryAfter = TimeSpan.FromSeconds(5), DirectiveResendAfter = TimeSpan.FromSeconds(3),
                PickTimeout = TimeSpan.FromSeconds(25), DemandWindow = TimeSpan.FromSeconds(30),
            });
            await Task.CompletedTask;
            return new GateMember { Name = name, Key = key, Verifier = verifier, Coordinator = coordinator, Host = host, Node = node };
        }

        // Wires one end of a link: the coordinator, the Hive node, and the test request/reply types; then starts the session.
        private static void WireEnd(Gate g, GateMember m, SwarmSession s)
        {
            m.Coordinator.Attach(s);
            m.Node.Attach(s);
            s.Register(TestRequest, SwarmRole.Worker, msg =>
            {
                var r = new CanonicalReader(msg.Payload); var id = new Guid(r.Bytes()); var skill = r.String(); var ms = (int)r.U32(); r.End();
                _ = Task.Run(async () =>
                {
                    bool ok;
                    try { await m.Host.ServeAsync(skill, TimeSpan.FromMilliseconds(ms)); ok = true; } catch (HiveNotServedException) { ok = false; }
                    try { await s.SendAsync(TestReply, new CanonicalWriter().Bytes(id.ToByteArray()).Bool(ok).String(m.Name).ToArray()); } catch (InvalidOperationException) { }
                });
                return Task.CompletedTask;
            });
            s.Register(TestBlock, SwarmRole.Worker, async msg =>
            {
                var r = new CanonicalReader(msg.Payload); var ms = (int)r.U32(); r.End();
                await Task.Delay(ms);
            });
            s.Register(TestReply, SwarmRole.Worker, msg =>
            {
                var r = new CanonicalReader(msg.Payload); var id = new Guid(r.Bytes()); var ok = r.Bool(); var by = r.String(); r.End();
                if (g.Pending.TryGetValue(id, out var tcs)) tcs.TrySetResult((ok, by));
                return Task.CompletedTask;
            });
        }

        private async Task LinkAsync(Gate g, GateMember x, GateMember y)
        {
            // A session closes after 6 s of silence. A connector then connects again; here nobody does, and the device would be missing for the rest of the test. On a computer
            // whose processors were all taken for 15 s at a time (2027-01-01, somebody else's builds) that happened while the devices were still being connected.
            var link = await SwarmLink.ConnectAsync(Crypto, x.Key, x.Verifier, y.Key, y.Verifier,
                e => new SwarmSession(e.PeerDevicePublicKey, e.Verifier, e.Control, e.Bulk) { PeerVersion = e.PeerVersion, MissedBeatsBeforeClose = 60 });
            x.Links.Add(link); y.Links.Add(link);
            WireEnd(g, x, link.A); WireEnd(g, y, link.B);
            link.A.Start(); link.B.Start();
        }

        private static void Kill(GateMember m)
        {
            m.Killed = true;
            m.Node.Dispose();
            m.Coordinator.Dispose();
            foreach (var l in m.Links) l.Dispose(); // every connection drops, as when the process dies
        }

        // One client request with failover: pick, send, and on a refusal (stale placement) or a dropped peer, exclude it and pick again.
        private static async Task<string> RequestAsync(Gate g, GateMember client, HiveSkill skill, int workMs)
        {
            var id = Guid.NewGuid();
            var exclude = new List<string>();
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var route = await client.Node.PickAsync(skill, workMs / 1000.0, id, exclude);
                if (route.Session == null)
                {
                    try { await client.Host.ServeAsync(skill.Key, TimeSpan.FromMilliseconds(workMs)); return client.Name; }
                    catch (HiveNotServedException) { client.Node.ReportStale(route.PeerId, skill.Key); continue; } // stale only until a newer placement
                }
                var tcs = new TaskCompletionSource<(bool Ok, string By)>(TaskCreationOptions.RunContinuationsAsynchronously);
                g.Pending[id] = tcs;
                try { await route.Session.SendAsync(TestRequest, new CanonicalWriter().Bytes(id.ToByteArray()).String(skill.Key).U32((uint)workMs).ToArray()); }
                catch (InvalidOperationException) { exclude.Add(route.PeerId); continue; }
                var done = await Task.WhenAny(tcs.Task, route.Session.Closed, Task.Delay(15000));
                g.Pending.TryRemove(id, out _);
                if (done == tcs.Task)
                {
                    var (ok, by) = tcs.Task.Result;
                    if (ok) return by;
                    // Not served: the placement is stale there. The router skips that peer only until a newer placement arrives
                    // (the peer may be loading it again), so it is not excluded for good.
                    client.Node.ReportStale(route.PeerId, skill.Key);
                    g.Log.Add($"{client.Name} {skill.Key} attempt {attempt} via {route.PeerId[..8]}: not served");
                    continue;
                }
                g.Log.Add($"{client.Name} {skill.Key} attempt {attempt} via {route.PeerId[..8]}: {(done == route.Session.Closed ? "peer dropped" : "timeout")}");
                exclude.Add(route.PeerId);
            }
            throw new Exception($"request for {skill.Key} from {client.Name} failed after 8 attempts");
        }

        private static async Task<List<string>> BurstAsync(Gate g, IEnumerable<(GateMember Client, HiveSkill Skill)> requests, int workMs, int spacingMs)
        {
            var tasks = new List<Task<string>>();
            foreach (var (c, s) in requests)
            {
                tasks.Add(RequestAsync(g, c, s, workMs));
                if (spacingMs > 0) await Task.Delay(spacingMs);
            }
            return (await Task.WhenAll(tasks)).ToList();
        }

        private static string Ids(Gate g, IEnumerable<string> ids) => string.Join(",", ids.Select(id => g.Members.FirstOrDefault(m => m.Node.SelfId == id)?.Name ?? id[..8]));

        /// <summary>
        /// The production wiring: three members meet through the test server's tracker with SwarmConnector (not SwarmLink), each
        /// attaching its coordinator and HiveNode in OnSession before starting the session. Requests from every member are served,
        /// each by a peer the placement names; then one member's process dies (its connector and node disposed) and requests still
        /// complete, failing over.
        /// </summary>
        [TestMethod(Timeout = 180_000)]
        public async Task Hive_OverSwarmConnector_RoutesAndFailsOver()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var names = new[] { "A", "B", "C" };
            var keys = new List<SwarmKey>();
            foreach (var _ in names) keys.Add(await SwarmKey.GenerateAsync(Crypto));
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                names.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, (ushort)(30 - i * 10), n, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            var g = new Gate();
            var connectors = new Dictionary<string, SwarmConnector>();
            var sessionCount = new ConcurrentDictionary<string, int>();
            try
            {
                for (int i = 0; i < names.Length; i++)
                {
                    var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey);
                    Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry");
                    var m = await NewGateMemberAsync(names[i], keys[i], v, new HiveTestHost("test", 12 * GBx, new[] { "s1", "s2" }, TimeSpan.FromMilliseconds(200)));
                    g.Members.Add(m);
                    var c = new SwarmConnector(Crypto, keys[i], v, TrackerUrl)
                    {
                        ConfigureSocket = TrackerSocketOptions,
                        OnSession = s => { WireEnd(g, m, s); s.Start(); sessionCount.AddOrUpdate(m.Name, 1, (_, n) => n + 1); return Task.CompletedTask; },
                    };
                    connectors[names[i]] = c;
                }
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                foreach (var c in connectors.Values) await c.StartAsync();
                // Wait for the full mesh before any request: until then each member is alone, claims the lease for itself and places
                // everything on itself (that is how a first version of this test passed with routing broken).
                var meshBy = DateTime.UtcNow.AddSeconds(60);
                while (names.Any(n => sessionCount.GetValueOrDefault(n) < 2))
                {
                    if (DateTime.UtcNow > meshBy) throw new Exception($"the mesh did not form within 60 s: {string.Join(",", names.Select(n => $"{n}:{sessionCount.GetValueOrDefault(n)}"))}");
                    await Task.Delay(200);
                }
                // Each member can say how it reaches each other one: directly here, all are on one PC.
                foreach (var m in g.Members)
                {
                    var routes = await m.Node.GetRoutesAsync();
                    var others = g.Members.Where(o => o != m).Select(o => o.Node.SelfId).OrderBy(s => s, StringComparer.Ordinal);
                    Expect(routes.Keys.OrderBy(s => s, StringComparer.Ordinal).SequenceEqual(others), $"{m.Name} has routes to {string.Join(",", routes.Keys)}");
                    Expect(routes.Values.All(r => r is { IsRelayed: false }), $"{m.Name}'s routes: {string.Join(", ", routes.Values.Select(r => r?.ToString() ?? "none"))}");
                }
                var skills = new[] { new HiveSkill("s1", new[] { new HiveModel("s1", 6 * GBx) }), new HiveSkill("s2", new[] { new HiveModel("s2", 6 * GBx) }) };
                // Sessions form through the tracker; the first picks wait for them and for the first placement.
                // Every member asks for BOTH skills (member and skill indices must not move together, or a placement that happens to
                // put each skill on the member asking for it serves everything locally: seen in a release gate, 2026-11-30).
                var reqs = Enumerable.Range(0, 12).Select(i => (g.Members[i % 3], skills[(i / 3) % 2])).ToList();
                var first = await BurstAsync(g, reqs, 100, 150);
                Expect(first.Count == 12, "requests lost before the kill");
                // Two 6 GB skills at low demand get one peer each, so at least one member lacks each skill: requests MUST cross a session.
                // (A first version passed with HiveNode.Attach broken, every member having placed everything on itself.)
                var remote = reqs.Zip(first, (r, by) => r.Item1.Name != by).Count(x => x);
                Expect(remote > 0, $"no request crossed a session: every one was served by its requester ({string.Join(",", first)})");
                var victim = g.Members.Single(m => m.Name == first.GroupBy(x => x).OrderByDescending(x => x.Count()).First().Key); // the busiest server
                victim.Killed = true;
                await connectors[victim.Name].DisposeAsync();
                victim.Node.Dispose(); victim.Coordinator.Dispose();
                var survivors = g.Members.Where(m => !m.Killed).ToArray();
                var reqs2 = Enumerable.Range(0, 12).Select(i => (survivors[i % survivors.Length], skills[(i / survivors.Length) % 2])).ToList();
                var after = await BurstAsync(g, reqs2, 100, 150);
                Expect(after.Count == 12 && after.All(by => by != victim.Name), $"after {victim.Name} died: served by {string.Join(",", after)}");
                Expect(reqs2.Zip(after, (r, by) => r.Item1.Name != by).Any(x => x), $"after the kill no request crossed a session ({string.Join(",", after)})");
            }
            catch (Exception ex)
            {
                throw new Exception(ex.Message + " || STATE: " + string.Join(" ", g.Members.Select(m => $"{m.Name}{(m.Killed ? "(killed)" : "")}={m.Node.DebugState()}")) + " || LOG: " + string.Join(" | ", g.Log));
            }
            finally
            {
                foreach (var (n, c) in connectors) if (!g[n].Killed) await c.DisposeAsync();
                foreach (var m in g.Members.Where(m => !m.Killed)) { m.Node.Dispose(); m.Coordinator.Dispose(); }
            }
        }

        /// <summary>
        /// A coordinator that has not seen every member plans with a partial view (Data's 3-machine M2, 2026-12-01: a member that had
        /// met no one gave its own host the whole shared device while another host held half of it). A alone, top-ranked in a registry
        /// of three, coordinates; its host advertises 6 GB of a 12 GB shared device. While B and C are unseen, every plan is partial
        /// and the host keeps 6 GB (a whole view would raise it to 12). When the grace runs out with them still unseen,
        /// PartialViewExpired names them and the share may grow.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Node_PartialView_NoGrowUntilEveryMemberSeenOrGraceEnds()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kb = await SwarmKey.GenerateAsync(Crypto);
            var kc = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kb.PublicKey, SwarmRole.Coordinator, 10, "B", 1), new SwarmMember(kc.PublicKey, SwarmRole.Worker, 5, "C", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey);
            Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry");
            var host = new HiveTestHost("test", 6 * GBx, Array.Empty<string>(), TimeSpan.Zero) { DeviceId = "gpu0", DeviceTotalBytes = 12 * GBx, SupportsSetBudget = true };
            using var coordinator = new SwarmCoordinator(Crypto, ka, v, GateLease);
            var grace = TimeSpan.FromSeconds(4);
            using var node = new HiveNode(coordinator, ka.PublicKey, host, new HiveNodeOptions
            {
                AdvertInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromMilliseconds(500), AdvertWait = TimeSpan.FromSeconds(1), PartialViewGrace = grace,
            });
            var plans = new List<HivePlan>();
            node.Planned += p => { lock (plans) plans.Add(p); };
            var expired = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            node.PartialViewExpired += m => expired.TrySetResult(m);
            coordinator.Start(); node.Start();
            var started = DateTime.UtcNow;
            var unseenIds = new[] { kb, kc }.Select(k => Convert.ToHexString(k.PublicKey).ToLowerInvariant()).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            // Inside the grace: plans happen, all partial, naming B and C, and the host's budget never grows.
            var by = DateTime.UtcNow.AddSeconds(20);
            while (true) { lock (plans) if (plans.Count >= 2) break; if (DateTime.UtcNow > by) throw new Exception($"A did not plan alone (coordinator {coordinator.IsCoordinator})"); await Task.Delay(100); }
            List<HivePlan> early;
            lock (plans) early = plans.ToList();
            Expect(early.All(p => p.PartialView && p.UnseenMembers!.SequenceEqual(unseenIds)), $"a plan inside the grace was not partial over B and C: {string.Join("; ", early.Select(p => $"{p.PartialView} [{string.Join(",", p.UnseenMembers ?? Array.Empty<string>())}]"))}");
            Expect(host.BudgetBytes == 6 * GBx, $"the lone host's budget grew to {host.BudgetBytes / GBx} GB with B and C unseen");
            Expect(!early.SelectMany(p => p.Directives).Any(d => d.Kind == HiveDirectiveKind.SetBudget && d.BudgetBytes > 6 * GBx), "a plan inside the grace raised a share");
            // The grace ends with B and C still unseen: reported once, and the share may now grow to the whole device.
            var missing = await Within(expired.Task, 20000, "PartialViewExpired");
            Expect(missing.SequenceEqual(unseenIds), $"PartialViewExpired named [{string.Join(",", missing)}], expected B and C");
            Expect(DateTime.UtcNow - started >= grace - TimeSpan.FromMilliseconds(200), "the grace ended early");
            by = DateTime.UtcNow.AddSeconds(10);
            while (host.BudgetBytes != 12 * GBx && DateTime.UtcNow < by) await Task.Delay(100);
            Expect(host.BudgetBytes == 12 * GBx, $"after the grace the lone host's share should grow to the whole device, got {host.BudgetBytes / GBx} GB");
        }

        /// <summary>
        /// Wire version 2 on live sessions: a directive of a kind this member does not know (from a newer coordinator) is answered
        /// Refused("unsupported ..."), and a Hive message type it does not know is dropped and counted; neither closes the session.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Node_UnknownDirectiveKindAndType_SessionStaysUp()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kb = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kb.PublicKey, SwarmRole.Coordinator, 10, "B", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            var g = new Gate();
            var a = await NewGateMemberAsync("A", ka, await V(), new HiveTestHost("test", 12 * GBx, Array.Empty<string>(), TimeSpan.Zero));
            var b = await NewGateMemberAsync("B", kb, await V(), new HiveTestHost("test", 12 * GBx, Array.Empty<string>(), TimeSpan.Zero));
            g.Members.Add(a); g.Members.Add(b);
            var acked = new TaskCompletionSource<HiveDirectiveAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.Node.AckSent += (m, ack) => { if ((int)m.Kind == 9) acked.TrySetResult(ack); };
            try
            {
                await LinkAsync(g, a, b);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                var agreeBy = DateTime.UtcNow.AddSeconds(20);
                while (!(a.Coordinator.IsCoordinator && b.Coordinator.Coordinator is byte[] c && c.AsSpan().SequenceEqual(ka.PublicKey)))
                {
                    if (DateTime.UtcNow > agreeBy) throw new Exception("A and B did not agree on A as the lease holder");
                    await Task.Delay(100);
                }
                var sessionToB = a.Links[0].A;
                var directive = new CanonicalWriter().Tag("spawndev.hive/directive/v2").U64(a.Coordinator.Term).U64(1).Bytes(Guid.NewGuid().ToByteArray()).U8(9).String("chat")
                    .List(new[] { "chat" }, (w, k) => w.String(k)).Optional<HiveSkill>(null, (w, s) => { }).Optional<IReadOnlyList<string>>(null, (w, l) => { })
                    .Extensions(null).ToArray();
                await sessionToB.SendAsync(Wire.HiveWireTypes.Directive, directive);
                var ack = await Within(acked.Task, 10000, "B's answer to a directive of kind 9");
                Expect(ack.Status == Wire.HiveAckStatus.Refused && ack.Reason.Contains("unsupported"), $"expected Refused(unsupported ...), got {ack.Status} {ack.Reason}");
                await sessionToB.SendAsync(0x4F7, new byte[] { 1 });
                var sessionAtB = a.Links[0].B;
                var by = DateTime.UtcNow.AddSeconds(10);
                while (sessionAtB.IgnoredMessages < 1 && DateTime.UtcNow < by) await Task.Delay(50);
                Expect(sessionAtB.IgnoredMessages == 1, $"B ignored {sessionAtB.IgnoredMessages} unknown Hive messages, expected 1");
                Expect(!sessionAtB.Closed.IsCompleted && !sessionToB.Closed.IsCompleted, "a session closed on an unknown kind or type");
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        /// <summary>
        /// Finding F on live sessions: two members whose hosts share one 12 GB device, each advertising the whole card, are each sent a
        /// SetBudget of their 6 GB share; they apply it and advertise it, and the planner stops sending it.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Node_SharedDevice_SetBudgetApplied()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kb = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kb.PublicKey, SwarmRole.Coordinator, 10, "B", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            HiveTestHost Host() => new("test", 12 * GBx, Array.Empty<string>(), TimeSpan.Zero) { DeviceId = "gpu0", DeviceTotalBytes = 12 * GBx, SupportsSetBudget = true };
            var g = new Gate();
            var a = await NewGateMemberAsync("A", ka, await V(), Host());
            var b = await NewGateMemberAsync("B", kb, await V(), Host());
            g.Members.Add(a); g.Members.Add(b);
            try
            {
                await LinkAsync(g, a, b);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                var by = DateTime.UtcNow.AddSeconds(20);
                while ((a.Host.BudgetBytes != 6 * GBx || b.Host.BudgetBytes != 6 * GBx) && DateTime.UtcNow < by) await Task.Delay(100);
                Expect(a.Host.BudgetBytes == 6 * GBx && b.Host.BudgetBytes == 6 * GBx, $"expected both shares at 6 GB, got A {a.Host.BudgetBytes / GBx} GB, B {b.Host.BudgetBytes / GBx} GB");
                await Task.Delay(3000); // several more plans: the shares are now advertised, so no further SetBudget
                Expect(a.Host.BudgetsSet.Count == 1 && b.Host.BudgetsSet.Count == 1, $"SetBudget repeated: A {a.Host.BudgetsSet.Count}, B {b.Host.BudgetsSet.Count}");
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        /// <summary>
        /// Placement before Load (Data, SpawnDev.AI M2 dry run, 2026-11-30): the coordinator's own router saw a new placement the moment
        /// it was made, while the Load directive to the placed peer was still on the wire, so the request reached a peer with no
        /// assignment and was refused. Here A is the coordinator and the only requester (its budget fits nothing), B the only host (a
        /// 3 s load). B's control channel is held busy for 2 s first (TestBlock), so the directive is still queued when the placement
        /// is made. A's first route to B must come AFTER B received its Load directive.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Node_PlacedPeer_NotRoutableBeforeItReceivesItsLoad()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kb = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kb.PublicKey, SwarmRole.Coordinator, 10, "B", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            var skill = new HiveSkill("s", new[] { new HiveModel("s", 1 * GBx) });
            var g = new Gate();
            var a = await NewGateMemberAsync("A", ka, await V(), new HiveTestHost("test", GBx / 2, Array.Empty<string>(), TimeSpan.Zero));
            var b = await NewGateMemberAsync("B", kb, await V(), new HiveTestHost("test", 4 * GBx, new[] { "s" }, TimeSpan.FromSeconds(3)));
            g.Members.Add(a); g.Members.Add(b);
            long receivedAt = 0;
            b.Node.DirectiveReceived += m => { if (m.Kind == HiveDirectiveKind.Load) Interlocked.CompareExchange(ref receivedAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0); };
            try
            {
                await LinkAsync(g, a, b);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                var by = DateTime.UtcNow.AddSeconds(20);
                while (!a.Coordinator.IsCoordinator && DateTime.UtcNow < by) await Task.Delay(50);
                Expect(a.Coordinator.IsCoordinator, "A never became coordinator");
                await Task.Delay(1500); // adverts in
                // B's control channel is busy for 2 s, so the Load directive the coordinator sends next waits in B's queue: without
                // the fix, A's router would route to B long before B has it.
                var toB = a.Links[0].A;
                await toB.SendAsync(TestBlock, new CanonicalWriter().U32(2000).ToArray());
                using var route = await a.Node.PickAsync(skill, 0.1, Guid.NewGuid());
                var routedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                Expect(route.PeerId == b.Node.SelfId, $"routed to {route.PeerId[..8]}, not B");
                var got = Interlocked.Read(ref receivedAt);
                Expect(got != 0 && got <= routedAt, got == 0
                    ? "A's router routed to B before B had received any Load directive"
                    : $"A's router routed to B {(got - routedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms before B received its Load directive");
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        /// <summary>
        /// Lore's bisect (2026-12-01, SpawnGen server tests failing since 0.2.6): the coordinator places a skill on ITSELF, its host loads
        /// and serves it but never lists the model as resident (SpawnGen's measured residency skips a 1000-byte model). Every plan saw it
        /// not resident and sent the Load again; 0.2.6's routable filter then withheld the peer at every broadcast, so no request was
        /// ever routed (970 plans in 90 s). A Ready-acked Load now counts as assigned: the request is served and the Load is sent once.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Node_HostThatNeverAdvertisesItsModel_IsLoadedOnceAndRouted()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kb = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kb.PublicKey, SwarmRole.Coordinator, 10, "B", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            var skill = new HiveSkill("tiny", new[] { new HiveModel("tiny", 1000) });
            var g = new Gate();
            // A coordinates AND hosts the only place the skill fits; B only requests.
            var a = await NewGateMemberAsync("A", ka, await V(), new HiveTestHost("test", 4 * GBx, new[] { "tiny" }, TimeSpan.Zero) { HideResident = true });
            var b = await NewGateMemberAsync("B", kb, await V(), new HiveTestHost("test", 500, Array.Empty<string>(), TimeSpan.Zero));
            g.Members.Add(a); g.Members.Add(b);
            try
            {
                await LinkAsync(g, a, b);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                var by = DateTime.UtcNow.AddSeconds(20);
                while (!a.Coordinator.IsCoordinator && DateTime.UtcNow < by) await Task.Delay(50);
                Expect(a.Coordinator.IsCoordinator, "A never became coordinator");
                var served = await RequestAsync(g, b, skill, 20);
                Expect(served == "A", $"served by {served}, not A");
                await Task.Delay(3000); // several plans at 1 s: the Load must not be re-sent each time
                Expect(a.Host.Loads.Count(l => l == "tiny") <= 2, $"A was sent {a.Host.Loads.Count(l => l == "tiny")} Loads for 'tiny' (the coordinator re-loads a model its host never advertises)");
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        /// <summary>
        /// The stale re-plan race (Data, 2026-11-30, SpawnDev.AI M2 (3a)): B unloads the skill behind the coordinator's back and its
        /// advert stays FROZEN at "resident". The request is refused once (409) and reported stale; the coordinator must then plan the
        /// skill as not resident on B (a Load) instead of re-placing B from its stale advert, so the second send is served. Before 0.2.7
        /// the report did not say which (peer, skill) refused, the re-plan named B again with no Load, that newer placement cleared the
        /// router's stale mark, and the request went back to B for another refusal. Then the same pair again, within RetryAfter (0.2.8).
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Node_StaleReport_ReplansAsNotResident_SecondSendServed()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kb = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kb.PublicKey, SwarmRole.Coordinator, 10, "B", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            var skill = new HiveSkill("s", new[] { new HiveModel("s", 1 * GBx) });
            var g = new Gate();
            var a = await NewGateMemberAsync("A", ka, await V(), new HiveTestHost("test", GBx / 2, Array.Empty<string>(), TimeSpan.Zero));
            var b = await NewGateMemberAsync("B", kb, await V(), new HiveTestHost("test", 4 * GBx, new[] { "s" }, TimeSpan.FromMilliseconds(300)));
            g.Members.Add(a); g.Members.Add(b);
            try
            {
                await LinkAsync(g, a, b);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                var first = await RequestAsync(g, a, skill, 50);
                Expect(first == "B", $"the first request was served by {first}, not B");
                await Task.Delay(1500); // B's advert now shows s resident
                await b.Host.FreezeStateAsync();
                b.Host.UnloadSilently("s");
                var before = g.Log.Count(l => l.Contains("not served"));
                var by = await RequestAsync(g, a, skill, 50);
                var refusals = g.Log.Count(l => l.Contains("not served")) - before;
                Expect(by == "B" && refusals == 1, $"after the silent unload: served by {by} with {refusals} refusal(s), expected B after exactly 1 (log: {string.Join(" | ", g.Log)})");

                // Data's (3b), 2026-12-01: the SAME pair unloaded again within RetryAfter (its first report now resolved but still
                // echoed). The new refusal must re-open it, and the old echo must not clear the new mark: again exactly 1 refusal.
                await Task.Delay(500);
                b.Host.UnloadSilently("s");
                before = g.Log.Count(l => l.Contains("not served"));
                var second = System.Diagnostics.Stopwatch.StartNew();
                by = await RequestAsync(g, a, skill, 50);
                refusals = g.Log.Count(l => l.Contains("not served")) - before;
                // Without the re-open the request is not refused twice but WAITS for the old report to expire (RetryAfter, 5 s here).
                Expect(second.Elapsed < TimeSpan.FromSeconds(3), $"the second round took {second.ElapsedMilliseconds} ms: the new report was not acted on (it waited for the old one to expire)");
                Expect(by == "B" && refusals == 1, $"after the SECOND silent unload of the same pair: served by {by} with {refusals} refusal(s), expected B after exactly 1 (log: {string.Join(" | ", g.Log)})");
            }
            finally
            {
                b.Host.Unfreeze();
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        /// <summary>
        /// A requester whose host can serve a skill locally (CanServeLocally) is a router candidate even though the planner placed the
        /// skill only on A. R has nothing on disk, so serving locally costs it the 4 GB download first (120 s at DownloadSecondsPerGB 30,
        /// the ready term since 0.3.6-local.3; before it, R kept a 50 MB request to save 5 s of transfer and then downloaded 4 GB, Lore's
        /// two-machine run). So: 2 GB (200 s of transfer at 10 MB/s) stays on R; 50 MB (5 s) and none go to A.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Router_LocalCapableRequester_IsCandidateWhenUnplaced()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var kr = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 50, "A", 1), new SwarmMember(kr.PublicKey, SwarmRole.Coordinator, 10, "R", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            var g = new Gate();
            var a = await NewGateMemberAsync("A", ka, await V(), new HiveTestHost("test", 12 * GBx, new[] { "s1" }, TimeSpan.FromMilliseconds(100)));
            // R has nothing on disk, so the planner places s1 on A only; but R's host says it could serve s1 itself.
            var r = await NewGateMemberAsync("R", kr, await V(), new HiveTestHost("test", 12 * GBx, Array.Empty<string>(), TimeSpan.Zero) { ServesLocally = true });
            g.Members.Add(a); g.Members.Add(r);
            var skill = new HiveSkill("s1", new[] { new HiveModel("s1", 4 * GBx) });
            try
            {
                await LinkAsync(g, a, r);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                // Wait for a placement of s1 on A (A's request makes demand).
                using (var first = await a.Node.PickAsync(skill, 0.1, Guid.NewGuid())) { }
                var by = DateTime.UtcNow.AddSeconds(20);
                while (r.Node.Placement?.Placement.ContainsKey("s1") != true && DateTime.UtcNow < by) await Task.Delay(100);
                Expect(r.Node.Placement?.Placement.TryGetValue("s1", out var placed) == true && placed.SequenceEqual(new[] { a.Node.SelfId }), "expected s1 placed on A only");
                using (var huge = await r.Node.PickAsync(skill, 0.1, Guid.NewGuid(), transferBytes: 2_000_000_000))
                    Expect(huge.PeerId == r.Node.SelfId && huge.Session == null
                        && huge.Candidates.Single(c => c.IsSelf).ReadySeconds == 4 * new HivePlannerOptions().DownloadSecondsPerGB,
                        $"a 2 GB request should stay on the capable requester (download 120 s < transfer 200 s): {string.Join("; ", huge.Candidates)}");
                using (var big = await r.Node.PickAsync(skill, 0.1, Guid.NewGuid(), transferBytes: 50_000_000))
                    Expect(big.PeerId == a.Node.SelfId, $"a 50 MB request should go to A: R would first download 4 GB: {string.Join("; ", big.Candidates)}");
                using (var small = await r.Node.PickAsync(skill, 0.1, Guid.NewGuid(), transferBytes: 0))
                    Expect(small.PeerId == a.Node.SelfId, "with no transfer the placed peer A should win");
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        private static async Task<T> Within<T>(Task<T> task, int ms, string what)
        {
            if (await Task.WhenAny(task, Task.Delay(ms)) != task) throw new Exception($"timed out after {ms} ms waiting for {what}");
            return await task;
        }

        /// <summary>
        /// A member with no host (it only sends requests: Lore's SpawnGen requester) is never placed on, yet routes requests and, holding
        /// the Swarm lease, plans for the hive. R (no host, ranked first, so it coordinates) and A (a host) over a real session: R's
        /// requests are served by A, and no placement ever names R.
        /// </summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Hive_RequesterOnlyMember_RoutesButIsNeverPlaced()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var kr = await SwarmKey.GenerateAsync(Crypto);
            var ka = await SwarmKey.GenerateAsync(Crypto);
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                new[] { new SwarmMember(kr.PublicKey, SwarmRole.Coordinator, 50, "R", 1), new SwarmMember(ka.PublicKey, SwarmRole.Coordinator, 10, "A", 1) },
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            async Task<RegistryVerifier> V() { var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey); Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry"); return v; }
            var g = new Gate();
            var hostA = new HiveTestHost("test", 12 * GBx, new[] { "s1" }, TimeSpan.FromMilliseconds(200));
            var a = await NewGateMemberAsync("A", ka, await V(), hostA);
            var vr = await V();
            var coordR = new SwarmCoordinator(Crypto, kr, vr, GateLease);
            var nodeR = new HiveNode(coordR, kr.PublicKey, host: null, new HiveNodeOptions
            {
                AdvertInterval = TimeSpan.FromSeconds(1), DemandInterval = TimeSpan.FromSeconds(1), PlanInterval = TimeSpan.FromSeconds(1),
                AdvertWait = TimeSpan.FromSeconds(1), PickTimeout = TimeSpan.FromSeconds(25),
            });
            // R's host is never used: the member record needs one, so it gets an empty stand-in the test never serves from.
            var r = new GateMember { Name = "R", Key = kr, Verifier = vr, Coordinator = coordR, Host = new HiveTestHost("none", 0, Array.Empty<string>(), TimeSpan.Zero), Node = nodeR };
            g.Members.Add(r); g.Members.Add(a);
            var placements = new List<HivePlacementMessage>();
            nodeR.PlacementChanged += p => { lock (placements) placements.Add(p); };
            try
            {
                await LinkAsync(g, r, a);
                foreach (var m in g.Members) { m.Coordinator.Start(); m.Node.Start(); }
                var skill = new HiveSkill("s1", new[] { new HiveModel("s1", 4 * GBx) });
                var served = await BurstAsync(g, Enumerable.Range(0, 6).Select(_ => (r, skill)), 100, 100);
                Expect(served.All(by => by == "A"), $"every request should be served by A: {string.Join(",", served)}");
                Expect(coordR.IsCoordinator, "R (ranked first) should hold the lease and plan");
                lock (placements)
                {
                    Expect(placements.Count > 0, "R received no placement");
                    Expect(placements.All(p => p.Placement.Values.All(peers => !peers.Contains(nodeR.SelfId))), "a placement named R, which hosts nothing");
                }
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }

        /// <summary>
        /// M2 gate (in process). Peers A, B, C serve three 6 GB skills on 12 GB budgets (at most two skills each). Then D joins while
        /// skill s1 turns hot: the planner must give s1 a second peer, and with D idle that is D. Then B is killed mid-traffic: its
        /// skill must be placed again and B must leave the placement. Then the coordinator A is killed: a new term plans and requests
        /// keep completing. Every request completes (failing over where needed), no host ever exceeds its budget.
        /// </summary>
        [TestMethod(Timeout = 240_000)]
        public async Task M2_Hive_JoinHotKillAndCoordinatorLoss_NoRequestLost()
        {
            const long GBx = 1_000_000_000;
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var names = new[] { "A", "B", "C", "D" };
            var keys = new List<SwarmKey>();
            foreach (var _ in names) keys.Add(await SwarmKey.GenerateAsync(Crypto));
            var reg = await SwarmRegistry.CreateSignedAsync(root, hiveId, 1,
                names.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, (ushort)(40 - i * 10), n, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "root", 1) }, Array.Empty<SwarmRevocation>());
            var skills = new[] { "s1", "s2", "s3" }.Select(k => new HiveSkill(k, new[] { new HiveModel(k, 6 * GBx) })).ToArray();
            var g = new Gate();
            for (int i = 0; i < names.Length; i++)
            {
                var v = new RegistryVerifier(Crypto, hiveId, root.PublicKey);
                Expect(await v.AcceptAsync(reg.ToWire()) == RegistryDecision.Accepted, "registry");
                g.Members.Add(await NewGateMemberAsync(names[i], keys[i], v, new HiveTestHost("test", 12 * GBx, new[] { "s1", "s2", "s3" }, TimeSpan.FromMilliseconds(300))));
            }
            var (A, B, C, D) = (g["A"], g["B"], g["C"], g["D"]);
            string Placement() { var p = g.Members.Where(m => !m.Killed).Select(m => m.Node.Placement).Where(p => p != null).OrderByDescending(p => p!.Term).ThenByDescending(p => p!.PlanSeq).FirstOrDefault(); return p == null ? "none" : $"term {p.Term} seq {p.PlanSeq}: " + string.Join("; ", p.Placement.OrderBy(e => e.Key).Select(e => $"{e.Key}={Ids(g, e.Value)}")); }
            try
            {
                // Phase 1: A, B, C meshed; light demand on all three skills.
                await LinkAsync(g, A, B); await LinkAsync(g, A, C); await LinkAsync(g, B, C);
                foreach (var m in new[] { A, B, C }) { m.Coordinator.Start(); m.Node.Start(); }
                var p1 = await BurstAsync(g, Enumerable.Range(0, 12).Select(i => (new[] { A, B, C }[i % 3], skills[i % 3])), 100, 150);
                Expect(p1.Count == 12, "phase 1 lost requests");
                g.Log.Add("after phase 1: " + Placement());

                // Phase 2: D joins; s1 turns hot (20 requests in a few seconds).
                await LinkAsync(g, D, A); await LinkAsync(g, D, B); await LinkAsync(g, D, C);
                D.Coordinator.Start(); D.Node.Start();
                var p2 = await BurstAsync(g, Enumerable.Range(0, 24).Select(i => (new[] { A, B, C, D }[i % 4], i % 6 == 5 ? skills[1 + (i / 6) % 2] : skills[0])), 100, 120);
                Expect(p2.Count == 24, "phase 2 lost requests");
                await Task.Delay(2500); // let the hot plan land and D load
                var p2b = await BurstAsync(g, Enumerable.Range(0, 12).Select(i => (new[] { A, B, C, D }[i % 4], skills[0])), 100, 80);
                g.Log.Add("after phase 2: " + Placement());
                Expect(D.Host.Loads.Contains("s1"), $"D was never given the hot skill s1 (D loads: {string.Join(",", D.Host.Loads)}); placement {Placement()}; log: {string.Join(" | ", g.Log)}");
                Expect(p2b.Contains("D"), $"D served none of the hot burst (served by {string.Join(",", p2b)}); placement {Placement()}");

                // Phase 3: kill B in the middle of traffic on every skill.
                var p3task = BurstAsync(g, Enumerable.Range(0, 18).Select(i => (new[] { A, C, D }[i % 3], skills[i % 3])), 150, 150);
                await Task.Delay(900);
                Kill(B);
                var p3 = await p3task;
                Expect(p3.Count == 18, "phase 3 lost requests");
                await Task.Delay(2500);
                var after = Placement();
                Expect(!after.Contains("B,") && !after.Contains("=B") && !after.Contains(",B;") && !after.EndsWith(",B"), $"B is still placed after it died: {after}");
                foreach (var s in skills) Expect(after.Contains(s.Key + "="), $"{s.Key} is not placed after B died: {after}");

                // Phase 4: kill the coordinator (A ranks first).
                var termBefore = A.Coordinator.Term;
                Expect(A.Coordinator.IsCoordinator, $"expected A (rank 1) to coordinate; coordinators: {string.Join(",", g.Members.Where(m => !m.Killed && m.Coordinator.IsCoordinator).Select(m => m.Name))}");
                Kill(A);
                var p4 = await BurstAsync(g, Enumerable.Range(0, 12).Select(i => (new[] { C, D }[i % 2], skills[i % 3])), 100, 200);
                Expect(p4.Count == 12, "phase 4 lost requests");
                var newCoord = g.Members.Where(m => !m.Killed && m.Coordinator.IsCoordinator).ToList();
                Expect(newCoord.Count == 1 && newCoord[0].Coordinator.Term > termBefore, $"expected one new coordinator at a higher term than {termBefore}: {string.Join(",", newCoord.Select(m => $"{m.Name}@{m.Coordinator.Term}"))}");
                foreach (var m in g.Members) Expect(m.Host.MaxUsedBytes <= m.Host.BudgetBytes, $"{m.Name} held {m.Host.MaxUsedBytes} bytes, over its {m.Host.BudgetBytes} budget");
            }
            catch (Exception ex)
            {
                throw new Exception(ex.Message + " || STATE: " + string.Join(" ", g.Members.Select(m => $"{m.Name}{(m.Killed ? "(killed)" : "")}={m.Node.DebugState()} loads={string.Join(",", m.Host.Loads)}")) + " || LOG: " + string.Join(" | ", g.Log));
            }
            finally
            {
                foreach (var m in g.Members.Where(m => !m.Killed)) Kill(m);
            }
        }
    }
}
