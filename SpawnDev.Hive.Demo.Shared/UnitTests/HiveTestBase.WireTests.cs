using SpawnDev.Hive;
using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Canonical;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>The Hive core wire (0x400-0x4FF): every message round-trips exactly, and malformed input is refused, never half-read.</summary>
    public abstract partial class HiveTestBase
    {
        private static readonly byte[] Id16 = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

        private static HiveSkill WireSkill() => new("anima-sampler", new[] { new HiveModel("sha256:dit", 3_500_000_000), new HiveModel("sha256:qwen3", 1_200_000_000) }, HiveFitMode.Turns, "opencl/RX590");

        private static void Throws<T>(Action a, string what) where T : Exception
        {
            try { a(); }
            catch (T) { return; }
            catch (Exception ex) { throw new Exception($"{what}: expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}"); }
            throw new Exception($"{what}: expected {typeof(T).Name}, nothing was thrown");
        }

        /// <summary>An advert, a demand report, a directive (with and without mayEvict), an ack, a placement and an advert request all round-trip exactly.</summary>
        [TestMethod]
        public void Wire_EveryMessage_RoundTrips()
        {
            var advert = new HiveAdvert(7, "cuda/RTX2060", 12_000_000_000,
                new[] { new HiveResidentModel("chat", 4_000_000_000, HiveModelState.Ready, Pinned: true, Leases: 2, LastUsedMs: 123456), new HiveResidentModel("embed", 500_000_000, HiveModelState.Loading) },
                new[] { "chat", "embed", "tts" }, 3, new Dictionary<string, double> { ["chat"] = 1.25, ["embed"] = 0.0625 }, 1.5, false, new[] { "broken" });
            var a2 = HiveWire.DecodeAdvert(HiveWire.Encode(advert));
            Expect(a2.Term == 7 && a2.Backend == "cuda/RTX2060" && a2.BudgetBytes == 12_000_000_000 && a2.QueueDepth == 3 && a2.SpeedFactor == 1.5 && !a2.PluggedIn, "advert scalars");
            Expect(a2.Resident.SequenceEqual(advert.Resident), "advert resident");
            Expect(a2.Cached.SequenceEqual(advert.Cached) && a2.FailedSkills.SequenceEqual(new[] { "broken" }), "advert cached / failed");
            Expect(a2.MeasuredSecondsPerRequest.Count == 2 && a2.MeasuredSecondsPerRequest["chat"] == 1.25 && a2.MeasuredSecondsPerRequest["embed"] == 0.0625, "advert telemetry");

            var demand = new HiveDemandReport(new[] { new HiveSkillDemand(WireSkill(), 0.75, 23.6), new HiveSkillDemand(new HiveSkill("chat", new[] { new HiveModel("chat", 4) }), 2, 1) }, Urgent: true);
            var d2 = HiveWire.DecodeDemand(HiveWire.Encode(demand));
            Expect(d2.Urgent && d2.Skills.Count == 2, "demand header");
            var s = d2.Skills[0].Skill;
            Expect(s.Key == "anima-sampler" && s.FitMode == HiveFitMode.Turns && s.RequiredBackend == "opencl/RX590" && s.Models.SequenceEqual(WireSkill().Models), "demand skill");
            Expect(d2.Skills[0].RequestsPerSecond == 0.75 && d2.Skills[0].ExpectedSecondsPerRequest == 23.6 && d2.Skills[1].Skill.RequiredBackend == null, "demand numbers");
            Expect(d2.Stale.Count == 0, "a demand report without stale pairs decoded some");
            // 0.2.7: the (peer, skill) pairs a router found stale ride in extension 1.
            var withStale = demand with { Stale = new[] { new HiveStalePair("peer-b", "anima-sampler"), new HiveStalePair("peer-c", "chat") } };
            var d3 = HiveWire.DecodeDemand(HiveWire.Encode(withStale));
            Expect(d3.Stale.SequenceEqual(withStale.Stale) && d3.Skills.Count == 2 && d3.Urgent, $"stale pairs did not round-trip: [{string.Join(",", d3.Stale)}]");
            // 0.2.8: report ids ride in extension 2; a 0.2.7 report (extension 1 only) decodes with id 0.
            var withIds = demand with { Stale = new[] { new HiveStalePair("peer-b", "anima-sampler", 7), new HiveStalePair("peer-c", "chat", ulong.MaxValue) } };
            Expect(HiveWire.DecodeDemand(HiveWire.Encode(withIds)).Stale.SequenceEqual(withIds.Stale), "stale report ids did not round-trip");
            var v027 = new CanonicalWriter().Tag("spawndev.hive/demand/v2").List(Array.Empty<HiveSkillDemand>(), (w, x) => { }).Bool(true)
                .Extensions(new[] { new CanonicalExtension(1, new CanonicalWriter().List(new[] { ("peer-b", "s") }, (w, x) => w.String(x.Item1).String(x.Item2)).ToArray()) }).ToArray();
            Expect(HiveWire.DecodeDemand(v027).Stale.SequenceEqual(new[] { new HiveStalePair("peer-b", "s", 0) }), "a 0.2.7 stale report (no ids) did not decode with id 0");

            foreach (var mayEvict in new IReadOnlyList<string>?[] { null, new[] { "old" } })
            {
                var dir = new HiveDirectiveMessage(3, 9, Id16, HiveDirectiveKind.Load, "anima-sampler", new[] { "sha256:dit" }, WireSkill(), mayEvict);
                var m2 = HiveWire.DecodeDirective(HiveWire.Encode(dir));
                Expect(m2.Term == 3 && m2.PlanSeq == 9 && m2.DirectiveId.SequenceEqual(Id16) && m2.Kind == HiveDirectiveKind.Load && m2.SkillKey == "anima-sampler", "directive header");
                Expect(m2.Models.SequenceEqual(new[] { "sha256:dit" }) && m2.Skill!.Models.SequenceEqual(WireSkill().Models), "directive models");
                Expect(mayEvict == null ? m2.MayEvict == null : m2.MayEvict != null && m2.MayEvict.SequenceEqual(mayEvict), $"mayEvict {(mayEvict == null ? "omitted" : "listed")} did not round-trip");
            }

            var ack = HiveWire.DecodeAck(HiveWire.Encode(new HiveDirectiveAck(Id16, HiveAckStatus.Refused, 0.5, "over budget", new[] { "x", "y" })));
            Expect(ack.DirectiveId.SequenceEqual(Id16) && ack.Status == HiveAckStatus.Refused && ack.Progress == 0.5 && ack.Reason == "over budget" && ack.Needs.SequenceEqual(new[] { "x", "y" }), "ack");

            var placement = HiveWire.DecodePlacement(HiveWire.Encode(new HivePlacementMessage(4, 2, new Dictionary<string, IReadOnlyList<string>> { ["b"] = new[] { "p2", "p1" }, ["a"] = new[] { "p3" } })));
            Expect(placement.Term == 4 && placement.PlanSeq == 2 && placement.Placement["b"].SequenceEqual(new[] { "p2", "p1" }) && placement.Placement["a"].SequenceEqual(new[] { "p3" }), "placement (peer order kept)");
            Expect(placement.StaleSeen == null, "a placement without StaleSeen decoded one (it must stay null: an older coordinator)");
            // 0.2.7: the stale reports a placement was planned with (extension 1); an empty list is not the same as none.
            var echo = new HivePlacementMessage(5, 3, new Dictionary<string, IReadOnlyList<string>> { ["a"] = new[] { "p1" } }) { StaleSeen = new[] { new HiveStalePair("p2", "a") } };
            var echo2 = HiveWire.DecodePlacement(HiveWire.Encode(echo));
            Expect(echo2.StaleSeen != null && echo2.StaleSeen.SequenceEqual(echo.StaleSeen!), "StaleSeen did not round-trip");
            var empty = HiveWire.DecodePlacement(HiveWire.Encode(echo with { StaleSeen = Array.Empty<HiveStalePair>() }));
            Expect(empty.StaleSeen != null && empty.StaleSeen.Count == 0, "an empty StaleSeen decoded as absent");
            // 0.3.6: the planned seconds per request per placed pair (extension 3), alone and after StaleSeen's extensions 1 and 2.
            Expect(placement.SecondsPerRequest == null && placement.ReadySeconds == null, "a placement without timing decoded some (it must stay null: an older coordinator)");
            var timing = new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                ["b"] = new Dictionary<string, double> { ["p2"] = 8.25, ["p1"] = 30.5 },
                ["a"] = new Dictionary<string, double> { ["p3"] = 0.000001 },
            };
            foreach (var stale in new IReadOnlyList<HiveStalePair>?[] { null, new[] { new HiveStalePair("p2", "a") { ReportId = 9 } } })
            {
                var timed = HiveWire.DecodePlacement(HiveWire.Encode(new HivePlacementMessage(6, 1, new Dictionary<string, IReadOnlyList<string>> { ["b"] = new[] { "p2", "p1" }, ["a"] = new[] { "p3" } })
                    { StaleSeen = stale, SecondsPerRequest = timing, ReadySeconds = new Dictionary<string, IReadOnlyDictionary<string, double>> { ["b"] = new Dictionary<string, double> { ["p1"] = 120, ["p2"] = 0 } } }));
                Expect(timed.ReadySeconds is { } rd && rd.Count == 1 && rd["b"]["p1"] == 120 && rd["b"]["p2"] == 0, "placement ready seconds (extension 4) did not round-trip");
                Expect(timed.SecondsPerRequest is { } got && got.Count == 2 && got["b"]["p2"] == 8.25 && got["b"]["p1"] == 30.5 && got["a"]["p3"] == 0.000001,
                    $"placement timing did not round-trip (StaleSeen {(stale == null ? "absent" : "present")})");
                Expect(stale == null ? timed.StaleSeen == null : timed.StaleSeen!.SequenceEqual(stale), "StaleSeen changed beside timing");
            }

            Expect(HiveWire.DecodeAdvertRequest(HiveWire.EncodeAdvertRequest(11)) == 11, "advert request");
        }

        /// <summary>
        /// Malformed messages are refused with CanonicalFormatException: truncated, with trailing bytes, one message type decoded as
        /// another (domain tags), a directive id that is not 16 bytes, and a skill listed twice in a placement. (An unknown ENUM value is
        /// not malformed since wire version 2: see <see cref="Wire_V2_UnknownExtensionsAndValues_Tolerated"/>.)
        /// </summary>
        [TestMethod]
        public void Wire_Malformed_Refused()
        {
            var dir = HiveWire.Encode(new HiveDirectiveMessage(1, 1, Id16, HiveDirectiveKind.Unload, "chat", new[] { "chat" }, null, null));
            Throws<CanonicalFormatException>(() => HiveWire.DecodeDirective(dir.AsMemory(0, dir.Length - 1)), "truncated");
            Throws<CanonicalFormatException>(() => HiveWire.DecodeDirective(dir.Concat(new byte[] { 0 }).ToArray()), "trailing byte");
            Throws<CanonicalFormatException>(() => HiveWire.DecodeAck(dir), "a directive decoded as an ack");


            var shortId = new CanonicalWriter().Tag("spawndev.hive/directive-ack/v2").Bytes(new byte[8]).U8(1).I64(0).String("").List(Array.Empty<string>(), (w, s) => w.String(s)).Extensions(null).ToArray();
            Throws<CanonicalFormatException>(() => HiveWire.DecodeAck(shortId), "an 8-byte directive id");

            var dup = new CanonicalWriter().Tag("spawndev.hive/placement/v2").U64(1).U64(1)
                .List(new[] { "chat", "chat" }, (w, k) => w.String(k).List(new[] { "p" }, (w2, p) => w2.String(p))).Extensions(null).ToArray();
            Throws<CanonicalFormatException>(() => HiveWire.DecodePlacement(dup), "a skill twice in a placement");
        }

        /// <summary>
        /// Placement ordering across coordinators. From the same coordinator a higher (term, plan sequence) wins. From a different
        /// coordinator in the SAME term the new one wins whatever its sequence (two members can coordinate one term before the lease
        /// converges, and their sequences are unrelated). An older term never wins.
        /// </summary>
        [TestMethod]
        public void Node_PlacementOrdering_AcrossCoordinators()
        {
            HivePlacementMessage P(ulong term, ulong seq) => new(term, seq, new Dictionary<string, IReadOnlyList<string>>());
            Expect(HiveNode.SupersedesPlacement(null, null, P(1, 1), "a"), "the first placement");

            // 0.2.7, the router's stale mark (Data's M2 race: a placement planned BEFORE the coordinator saw the report, broadcast after
            // it, cleared the mark and sent the request back to the refusing peer). A newer placement clears the mark only when it
            // echoes the report, or when it comes from an older coordinator (no StaleSeen), or once the mark is older than RetryAfter.
            var planned = P(1, 7) with { StaleSeen = Array.Empty<HiveStalePair>() };
            Expect(!HiveNode.ClearsStaleMark(planned, "b", "s", 42, markedAt: 1000, now: 1100, retryAfterMs: 5000), "a placement planned without the report cleared the stale mark");
            Expect(HiveNode.ClearsStaleMark(planned with { StaleSeen = new[] { new HiveStalePair("b", "s", 42) } }, "b", "s", 42, 1000, 1100, 5000), "a placement echoing the report did not clear the mark");
            Expect(!HiveNode.ClearsStaleMark(planned with { StaleSeen = new[] { new HiveStalePair("c", "s", 42) } }, "b", "s", 42, 1000, 1100, 5000), "another pair's echo cleared the mark");
            Expect(HiveNode.ClearsStaleMark(P(1, 7), "b", "s", 42, 1000, 1100, 5000), "a placement from an older coordinator (no StaleSeen) must clear marks as before");
            Expect(HiveNode.ClearsStaleMark(planned, "b", "s", 42, 1000, 7000, 5000), "a mark older than RetryAfter was kept");
            // 0.2.8 (Data, 2026-12-01): the echo of an EARLIER report of the same pair (id 41, since resolved) must not clear the mark of
            // a new refusal (id 42); an echo without ids (a 0.2.7 coordinator) still answers by pair.
            Expect(!HiveNode.ClearsStaleMark(planned with { StaleSeen = new[] { new HiveStalePair("b", "s", 41) } }, "b", "s", 42, 1000, 1100, 5000), "an older report's echo cleared a new report's mark");
            Expect(HiveNode.ClearsStaleMark(planned with { StaleSeen = new[] { new HiveStalePair("b", "s", 0) } }, "b", "s", 42, 1000, 1100, 5000), "a 0.2.7 echo (no id) did not clear the mark by pair");
            Expect(HiveNode.SupersedesPlacement(P(1, 5), "a", P(1, 6), "a"), "same coordinator, higher sequence");
            Expect(!HiveNode.SupersedesPlacement(P(1, 5), "a", P(1, 5), "a"), "same coordinator, same sequence (a repeat)");
            Expect(!HiveNode.SupersedesPlacement(P(1, 5), "a", P(1, 4), "a"), "same coordinator, lower sequence (reordered)");
            Expect(HiveNode.SupersedesPlacement(P(1, 20), "b", P(1, 2), "a"), "a different coordinator in the same term must win (b planned alone up to 20)");
            Expect(HiveNode.SupersedesPlacement(P(1, 20), "b", P(2, 1), "a"), "a higher term wins");
            Expect(!HiveNode.SupersedesPlacement(P(3, 1), "b", P(2, 99), "a"), "an older term never wins");
        }

        /// <summary>
        /// Wire version 2 forward compatibility: a directive carrying extension tags this version does not know decodes (the tags are
        /// skipped); a directive kind and an ack status from a newer peer decode as their raw values instead of throwing (the node then
        /// refuses or treats them as failed); the advert carries the wire version and its feature list.
        /// </summary>
        [TestMethod]
        public void Wire_V2_UnknownExtensionsAndValues_Tolerated()
        {
            var future = new[] { new CanonicalExtension(5, new byte[] { 1, 2, 3 }), new CanonicalExtension(900, new byte[] { 4 }) };
            var dir = new CanonicalWriter().Tag("spawndev.hive/directive/v2").U64(3).U64(4).Bytes(Id16).U8(9).String("chat")
                .List(new[] { "chat" }, (w, k) => w.String(k)).Optional<HiveSkill>(null, (w, s) => { }).Optional<IReadOnlyList<string>>(null, (w, l) => { })
                .Extensions(future).ToArray();
            var m = HiveWire.DecodeDirective(dir);
            Expect(m.Term == 3 && m.PlanSeq == 4 && m.SkillKey == "chat" && (int)m.Kind == 9, $"a directive with unknown extensions and kind 9 must decode (kind {(int)m.Kind})");

            var ack = new CanonicalWriter().Tag("spawndev.hive/directive-ack/v2").Bytes(Id16).U8(7).I64(0).String("").List(Array.Empty<string>(), (w, s) => w.String(s))
                .Extensions(future).ToArray();
            Expect((int)HiveWire.DecodeAck(ack).Status == 7, "an ack status from a newer peer must decode as its raw value");

            var advert = HiveWire.DecodeAdvert(HiveWire.Encode(new HiveAdvert(1, "cuda", 1, Array.Empty<HiveResidentModel>(), Array.Empty<string>(), 0,
                new Dictionary<string, double>(), 1, true, Array.Empty<string>(), Features: new[] { "set-budget" })));
            Expect(advert.WireVersion == HiveWire.Version && HiveWire.Version == 2 && advert.Features!.SequenceEqual(new[] { "set-budget" }), "advert wire version / features");
        }

        /// <summary>
        /// The router weighs transfer (Lore's offload rule 3): with no transfer, the peer with the fewest outstanding requests wins; with a
        /// large transfer, this device wins even with more queued; between two remote peers the faster link wins; ties keep placement order.
        /// </summary>
        [TestMethod]
        public void Router_TransferBytes_WeighedAgainstLinkSpeed()
        {
            HiveNode.RouteCandidate C(string id, bool self, int outstanding, double bps) => new(id, self, outstanding, bps);
            var local = C("me", true, 2, 0);
            var remote = C("r", false, 0, 10_000_000);
            Expect(HiveNode.ChooseRoute(new[] { local, remote }, 1.0, 0) == "r", "no transfer: fewest outstanding (remote, 0 vs 2)");
            Expect(HiveNode.ChooseRoute(new[] { local, remote }, 1.0, 50_000_000) == "me", "50 MB at 10 MB/s (5 s) costs more than 2 extra queued seconds: local");
            var slow = C("slow", false, 0, 1_000_000);
            var fast = C("fast", false, 0, 100_000_000);
            Expect(HiveNode.ChooseRoute(new[] { slow, fast }, 1.0, 10_000_000) == "fast", "the faster link wins");
            Expect(HiveNode.ChooseRoute(new[] { C("a", false, 0, 1e7), C("b", false, 0, 1e7) }, 1.0, 1000) == "a", "a tie keeps placement order");
            Expect(HiveNode.ChooseRoute(Array.Empty<HiveNode.RouteCandidate>(), 1.0, 0) == null, "no candidates");
        }

        /// <summary>
        /// 0.3.6: the router weighs each peer's own seconds per request (the coordinator's planned time, or this device's measured
        /// time) and reports the estimate behind its pick. Lore's case: this device ~30 s, a desktop ~8 s plus 2 s of transfer.
        /// </summary>
        [TestMethod]
        public void Router_PerPeerSeconds_PickAndEstimate()
        {
            var here = new HiveNode.RouteCandidate("me", true, 0, 0, 30);
            var desktop = new HiveNode.RouteCandidate("desk", false, 0, 10_000_000, 8);
            var est = HiveNode.EstimateRoutes(new[] { here, desktop }, 5, 20_000_000);
            Expect(est.Count == 2 && est[0].PeerId == "me" && est[0].EstimatedSeconds == 30 && est[0].TransferSeconds == 0,
                $"this device: 30 s, no transfer: {string.Join("; ", est)}");
            Expect(est[1].SecondsPerRequest == 8 && est[1].TransferSeconds == 2 && est[1].EstimatedSeconds == 10, $"desktop: 8 s + 2 s transfer: {string.Join("; ", est)}");
            Expect(HiveNode.ChooseRoute(new[] { here, desktop }, 5, 20_000_000) == "desk", "the faster desktop wins despite the transfer");
            // Its queue counts: with 3 already outstanding there the desktop costs 4 x 8 + 2 = 34 s, more than 30 s here.
            Expect(HiveNode.ChooseRoute(new[] { here, desktop with { Outstanding = 3 } }, 5, 20_000_000) == "me", "a busy desktop loses to this device");
            // The ready term (Lore's two-machine run): this device has the weights on disk (2 s to load) but serves in 30 s; the desktop
            // serves in 8 s but must download them first (120 s). This device wins until the desktop holds the weights.
            var cachedHere = here with { ReadySeconds = 2 };
            var coldDesk = desktop with { ReadySeconds = 120 };
            var withReady = HiveNode.EstimateRoutes(new[] { cachedHere, coldDesk }, 5, 20_000_000);
            Expect(withReady[0].EstimatedSeconds == 32 && withReady[0].ReadySeconds == 2 && withReady[1].EstimatedSeconds == 130 && withReady[1].ReadySeconds == 120,
                $"ready + service + transfer: {string.Join("; ", withReady)}");
            Expect(HiveNode.ChooseRoute(new[] { cachedHere, coldDesk }, 5, 20_000_000) == "me", "a desktop that must download first loses to this device");
            Expect(HiveNode.ChooseRoute(new[] { cachedHere, coldDesk with { ReadySeconds = 0 } }, 5, 20_000_000) == "desk", "once the desktop holds the weights it wins");
            // A peer without a known time falls back to the caller's expected seconds.
            var unknown = HiveNode.EstimateRoutes(new[] { new HiveNode.RouteCandidate("x", false, 1, 1e9) }, 5, 0);
            Expect(unknown[0].SecondsPerRequest == 5 && unknown[0].EstimatedSeconds == 10, $"unknown peer: 2 x 5 s: {string.Join("; ", unknown)}");
        }

        private static int FindSubsequence(byte[] hay, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= hay.Length; i++)
                if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
            throw new Exception("subsequence not found");
        }
    }
}
