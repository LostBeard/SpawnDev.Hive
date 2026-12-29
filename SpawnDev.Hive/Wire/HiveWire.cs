using SpawnDev.Hive.Planning;
using SpawnDev.Swarm.Canonical;

namespace SpawnDev.Hive.Wire
{
    /// <summary>
    /// Hive core's Swarm message types, 0x400-0x4FF (PLAN-Hive, "Message-type allocation"). Requests never travel here: the router hands
    /// back a session and consumers use their own types (SpawnDev.AI 0x100, SpawnGen 0x200).
    /// </summary>
    public static class HiveWireTypes
    {
        /// <summary>Peer to coordinator: capability advert with live telemetry (the planned separate Telemetry, 0x401, is folded in).</summary>
        public const ushort Advert = 0x400;
        /// <summary>Peer to coordinator: its router's demand report.</summary>
        public const ushort Demand = 0x402;
        /// <summary>Coordinator to peer: a directive.</summary>
        public const ushort Directive = 0x403;
        /// <summary>Peer to coordinator: a directive's progress and outcome.</summary>
        public const ushort DirectiveAck = 0x404;
        /// <summary>Coordinator to all: the current placement.</summary>
        public const ushort Placement = 0x405;
        /// <summary>A new coordinator to all: send an advert now.</summary>
        public const ushort AdvertRequest = 0x406;
        /// <summary>Do you give this file, from this byte on? (<see cref="Files.HiveFiles"/>)</summary>
        public const ushort FileAsk = 0x410;
        /// <summary>The answer, or later that the transfer has ended early.</summary>
        public const ushort FileAnswer = 0x411;
        /// <summary>Bytes of a file, on the bulk channel: the request's id (16), their offset (I64), then the bytes. No tag and no extension list, so a browser sends them as they are.</summary>
        public const ushort FilePiece = 0x412;
        /// <summary>The sender may send up to this byte; 0: stop.</summary>
        public const ushort FileCredit = 0x413;
    }

    /// <summary>What a device says to a request for a file.</summary>
    public enum HiveFileStatus
    {
        /// <summary>It gives the file, as soon as it may send.</summary>
        Ok,
        /// <summary>It does not give this file, for whatever reason.</summary>
        Unknown,
        /// <summary>It is giving a file to another device.</summary>
        Busy,
        /// <summary>The connection goes through a relay, or it cannot tell.</summary>
        NotDirect,
        /// <summary>It has stopped before the end.</summary>
        Ended,
    }

    /// <summary>A peer's capability advert, with its live telemetry.</summary>
    /// <param name="Term">The coordinator term this answers (an AdvertRequest's), or 0 when unsolicited.</param>
    /// <param name="Backend">The peer's backend string.</param>
    /// <param name="BudgetBytes">Its model budget.</param>
    /// <param name="Resident">Its resident models.</param>
    /// <param name="Cached">Keys of models it has on disk or in OPFS.</param>
    /// <param name="QueueDepth">Requests queued plus active on the whole peer.</param>
    /// <param name="MeasuredSecondsPerRequest">Measured seconds per request, by skill key.</param>
    /// <param name="SpeedFactor">Relative speed until telemetry exists.</param>
    /// <param name="PluggedIn">Mains power.</param>
    /// <param name="FailedSkills">Skills whose last load failed (SpawnDev.AI's Failed assignments): unusable here for now.</param>
    /// <param name="WireVersion">The sender's Hive wire version (<see cref="HiveWire.Version"/>), so a coordinator can say which wire a peer speaks.</param>
    /// <param name="Features">Optional features the sender supports (a coordinator sends a feature's messages only to peers that list it).</param>
    /// <param name="DeviceId">The physical device (finding F); travels as extension 1, so wire-version-2 peers without it skip it.</param>
    /// <param name="DeviceTotalBytes">The device's whole model memory (extension 2; 0 = unknown).</param>
    /// <param name="DeviceFreeBytes">Device-wide free memory where the backend reports it, all processes counted (extension 3; -1 = unknown).</param>
    public sealed record HiveAdvert(ulong Term, string Backend, long BudgetBytes, IReadOnlyList<HiveResidentModel> Resident, IReadOnlyList<string> Cached,
        int QueueDepth, IReadOnlyDictionary<string, double> MeasuredSecondsPerRequest, double SpeedFactor, bool PluggedIn, IReadOnlyList<string> FailedSkills,
        int WireVersion = HiveWire.Version, IReadOnlyList<string>? Features = null,
        string? DeviceId = null, long DeviceTotalBytes = 0, long DeviceFreeBytes = -1);

    /// <summary>A router's demand report.</summary>
    /// <param name="Skills">Demand per skill over the report window.</param>
    /// <param name="Urgent">True when sent at once for an unplaced skill (Data's finding D) rather than on the periodic tick.</param>
    public sealed record HiveDemandReport(IReadOnlyList<HiveSkillDemand> Skills, bool Urgent)
    {
        /// <summary>
        /// The (peer, skill) pairs this router found stale (refused "not assigned"; <see cref="HiveNode.ReportStale"/>), so the
        /// coordinator plans that skill as NOT resident there instead of trusting the peer's last advert (Data, 2026-11-30). Wire
        /// extension 1; a pre-0.2.7 coordinator ignores it.
        /// </summary>
        public IReadOnlyList<HiveStalePair> Stale { get; init; } = Array.Empty<HiveStalePair>();
    }

    /// <summary>
    /// A peer that refused a skill it was placed for. <paramref name="ReportId"/> (0.2.8) names the router's report, so a new refusal of
    /// the same pair re-opens it at the coordinator and an echo clears only the mark it answers; 0 from a 0.2.7 member (pair only).
    /// </summary>
    public readonly record struct HiveStalePair(string PeerId, string SkillKey, ulong ReportId = 0);

    /// <summary>A directive as sent to one peer (the session says which).</summary>
    /// <param name="Term">The coordinator's Swarm lease term.</param>
    /// <param name="PlanSeq">The plan within the term.</param>
    /// <param name="DirectiveId">16 bytes; a re-sent directive with the same id is answered, not repeated.</param>
    /// <param name="Kind">Load or unload.</param>
    /// <param name="SkillKey">The skill.</param>
    /// <param name="Models">Model keys to load or unload.</param>
    /// <param name="Skill">For a Load: the skill's definition (models with bytes, fit mode, backend), so the host can load it.</param>
    /// <param name="MayEvict">For a Load: the only models the host may drop; null = omitted (Data's interim contract).</param>
    /// <param name="BudgetBytes">For a SetBudget: the host's new budget (extension 1).</param>
    public sealed record HiveDirectiveMessage(ulong Term, ulong PlanSeq, byte[] DirectiveId, HiveDirectiveKind Kind, string SkillKey, IReadOnlyList<string> Models,
        HiveSkill? Skill, IReadOnlyList<string>? MayEvict, long BudgetBytes = 0);

    /// <summary>How a directive went.</summary>
    public enum HiveAckStatus
    {
        /// <summary>Still running; <see cref="HiveDirectiveAck.Progress"/> says how far.</summary>
        Progress,
        /// <summary>Done.</summary>
        Ready,
        /// <summary>Tried and failed.</summary>
        Failed,
        /// <summary>Not attempted: over budget, or it would have had to drop models it was not allowed to (<see cref="HiveDirectiveAck.Needs"/>).</summary>
        Refused,
    }

    /// <summary>A peer's answer to a directive.</summary>
    /// <param name="DirectiveId">The directive's id.</param>
    /// <param name="Status">Its status.</param>
    /// <param name="Progress">0 to 1 while loading.</param>
    /// <param name="Reason">Why it failed or was refused.</param>
    /// <param name="Needs">For a refusal: the models the host would have had to drop.</param>
    public sealed record HiveDirectiveAck(byte[] DirectiveId, HiveAckStatus Status, double Progress, string Reason, IReadOnlyList<string> Needs);

    /// <summary>The coordinator's placement, for every member's router.</summary>
    /// <param name="Term">The lease term.</param>
    /// <param name="PlanSeq">The plan within the term.</param>
    /// <param name="Placement">Skill key to peer ids, best first.</param>
    public sealed record HivePlacementMessage(ulong Term, ulong PlanSeq, IReadOnlyDictionary<string, IReadOnlyList<string>> Placement)
    {
        /// <summary>
        /// The stale (peer, skill) reports this placement was PLANNED with (0.2.7, wire extension 1; null from an older coordinator).
        /// A router clears its stale mark for a pair only when a placement echoes it, so a placement planned before the coordinator saw
        /// the report (and broadcast after it) cannot send the request straight back to the refusing peer.
        /// </summary>
        public IReadOnlyList<HiveStalePair>? StaleSeen { get; init; }

        /// <summary>
        /// Skill key to (peer id to seconds per request): the service time the coordinator planned each placed pair with
        /// (<see cref="HivePlan.SecondsPerRequest"/>; wire extension 3, 0.3.6; null from an older coordinator, which older members skip).
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? SecondsPerRequest { get; init; }

        /// <summary>
        /// Skill key to (peer id to seconds until ready): <see cref="HivePlan.ReadySeconds"/>, 0 for a pair whose Load the peer has since
        /// acknowledged Ready (wire extension 4, 0.3.6-local.3; null from an older coordinator).
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? ReadySeconds { get; init; }
    }

    /// <summary>Encodes and decodes the Hive core messages in Swarm's canonical form, each with its own domain tag.</summary>
    public static class HiveWire
    {
        /// <summary>
        /// The Hive wire version. 2 (Hive 0.2.0): every message ends with a Swarm extension list (unknown tags skipped); a value a newer
        /// peer may add (a directive kind, an ack status, a model state, a fit mode) decodes without throwing and is handled
        /// conservatively; the advert carries this version and a feature list; HiveNode reserves 0x400-0x4FF on every session, so an
        /// unknown Hive message type is dropped, not a session close. Version 1 (0.1.x) had none of this and does not interoperate.
        /// </summary>
        public const int Version = 2;

        /// <summary>The largest Hive core message accepted.</summary>
        public const int MaxMessageBytes = 1024 * 1024;

        private const string AdvertTag = "spawndev.hive/advert/v2";
        private const string DemandTag = "spawndev.hive/demand/v2";
        private const string DirectiveTag = "spawndev.hive/directive/v2";
        private const string AckTag = "spawndev.hive/directive-ack/v2";
        private const string PlacementTag = "spawndev.hive/placement/v2";
        private const string AdvertRequestTag = "spawndev.hive/advert-request/v2";
        private const string FileAskTag = "spawndev.hive/file-ask/v1";
        private const string FileAnswerTag = "spawndev.hive/file-answer/v1";
        private const string FileCreditTag = "spawndev.hive/file-credit/v1";

        // Fractional values travel as millionths, so encoding is exact and platform-independent.
        private static long Micro(double v) => double.IsFinite(v) ? (long)Math.Round(v * 1e6) : throw new ArgumentOutOfRangeException(nameof(v), "not finite");
        private static double FromMicro(long v) => v / 1e6;

        // Enum values travel as their byte and are NOT range-checked: a value a newer peer adds must not close the session. Each user
        // treats an unknown value conservatively (an unknown directive kind is refused, an unknown ack status counts as failed, an unknown
        // model state as loading, an unknown fit mode as unplaceable).
        private static T Raw<T>(byte b) where T : struct, System.Enum => (T)(object)(int)b;

        private static CanonicalReader Reader(ReadOnlyMemory<byte> data, string tag) => new CanonicalReader(data, MaxMessageBytes).ExpectTag(tag);

        private static void WriteSkill(CanonicalWriter w, HiveSkill s) => w
            .String(s.Key)
            .List(s.Models, (w2, m) => w2.String(m.Key).I64(m.Bytes))
            .U8((byte)s.FitMode)
            .Optional(s.RequiredBackend, (w2, b) => w2.String(b));

        private static HiveSkill ReadSkill(CanonicalReader r) => new(
            r.String(),
            r.List(r2 => new HiveModel(r2.String(), r2.I64())),
            Raw<HiveFitMode>(r.U8()),
            r.OptionalRef(r2 => r2.String()));

        /// <summary>Encodes an advert.</summary>
        public static byte[] Encode(HiveAdvert a) => new CanonicalWriter().Tag(AdvertTag)
            .U64(a.Term).String(a.Backend).I64(a.BudgetBytes)
            .List(a.Resident, (w, m) => w.String(m.Key).I64(m.Bytes).U8((byte)m.State).Bool(m.Pinned).U32((uint)m.Leases).I64(m.LastUsedMs))
            .List(a.Cached, (w, c) => w.String(c))
            .U32((uint)a.QueueDepth)
            .List(a.MeasuredSecondsPerRequest.OrderBy(p => p.Key, StringComparer.Ordinal).ToList(), (w, p) => w.String(p.Key).I64(Micro(p.Value)))
            .I64(Micro(a.SpeedFactor)).Bool(a.PluggedIn)
            .List(a.FailedSkills, (w, f) => w.String(f))
            .U16((ushort)a.WireVersion).List(a.Features ?? Array.Empty<string>(), (w, f) => w.String(f))
            .Extensions(AdvertExtensions(a))
            .ToArray();

        // Advert extensions (wire version 2, additive): 1 = DeviceId (UTF-8), 2 = DeviceTotalBytes (i64), 3 = DeviceFreeBytes (i64).
        private static List<CanonicalExtension> AdvertExtensions(HiveAdvert a)
        {
            var list = new List<CanonicalExtension>();
            if (a.DeviceId != null) list.Add(new CanonicalExtension(1, System.Text.Encoding.UTF8.GetBytes(a.DeviceId)));
            if (a.DeviceTotalBytes > 0) list.Add(new CanonicalExtension(2, new CanonicalWriter().I64(a.DeviceTotalBytes).ToArray()));
            if (a.DeviceFreeBytes >= 0) list.Add(new CanonicalExtension(3, new CanonicalWriter().I64(a.DeviceFreeBytes).ToArray()));
            return list;
        }

        private static long ExtI64(IReadOnlyList<CanonicalExtension> ext, ushort tag, long missing)
        {
            foreach (var e in ext) if (e.Tag == tag) { var r = new CanonicalReader(e.Value); var v = r.I64(); r.End(); return v; }
            return missing;
        }

        /// <summary>Decodes an advert; throws <see cref="CanonicalFormatException"/> on anything malformed.</summary>
        public static HiveAdvert DecodeAdvert(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, AdvertTag);
            var a = new HiveAdvert(r.U64(), r.String(), r.I64(),
                r.List(r2 => new HiveResidentModel(r2.String(), r2.I64(), Raw<HiveModelState>(r2.U8()), r2.Bool(), (int)Math.Min(int.MaxValue, r2.U32()), r2.I64())),
                r.List(r2 => r2.String()),
                (int)Math.Min(int.MaxValue, r.U32()),
                r.List(r2 => (Key: r2.String(), Value: FromMicro(r2.I64()))).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
                FromMicro(r.I64()), r.Bool(),
                r.List(r2 => r2.String()),
                r.U16(), r.List(r2 => r2.String()));
            var ext = r.Extensions();
            r.End();
            string? deviceId = null;
            foreach (var e in ext)
                if (e.Tag == 1)
                {
                    try { deviceId = new System.Text.UTF8Encoding(false, true).GetString(e.Value.Span); }
                    catch (System.Text.DecoderFallbackException) { throw new CanonicalFormatException("Invalid UTF-8 in the advert's DeviceId."); }
                }
            return a with { DeviceId = deviceId, DeviceTotalBytes = ExtI64(ext, 2, 0), DeviceFreeBytes = ExtI64(ext, 3, -1) };
        }

        /// <summary>Encodes a demand report.</summary>
        public static byte[] Encode(HiveDemandReport d) => new CanonicalWriter().Tag(DemandTag)
            .List(d.Skills, (w, s) => { WriteSkill(w, s.Skill); w.I64(Micro(s.RequestsPerSecond)).I64(Micro(s.ExpectedSecondsPerRequest)); })
            .Bool(d.Urgent)
            .Extensions(StaleExtensions(d.Stale))
            .ToArray();

        // Stale pairs ride in extension 1 as (peer, skill), exactly as 0.2.7 reads them, and their report ids in extension 2 (one u64
        // per pair, same order), which 0.2.7 skips.
        private static CanonicalExtension[]? StaleExtensions(IReadOnlyList<HiveStalePair>? pairs) => pairs == null || pairs.Count == 0 ? null : new[]
        {
            new CanonicalExtension(1, new CanonicalWriter().List(pairs, (w, p) => w.String(p.PeerId).String(p.SkillKey)).ToArray()),
            new CanonicalExtension(2, new CanonicalWriter().List(pairs, (w, p) => w.U64(p.ReportId)).ToArray()),
        };

        // Reads extensions 1 and 2 (see StaleExtensions); null when extension 1 is absent. Ids that do not match the pairs are ignored.
        private static List<HiveStalePair>? ReadStale(IReadOnlyList<CanonicalExtension> ext)
        {
            List<HiveStalePair>? pairs = null;
            List<ulong>? ids = null;
            foreach (var e in ext)
            {
                if (e.Tag == 1) { var er = new CanonicalReader(e.Value); pairs = er.List(x => new HiveStalePair(x.String(), x.String())); er.End(); }
                else if (e.Tag == 2) { var er = new CanonicalReader(e.Value); ids = er.List(x => x.U64()); er.End(); }
            }
            if (pairs != null && ids != null && ids.Count == pairs.Count)
                for (int i = 0; i < pairs.Count; i++) pairs[i] = pairs[i] with { ReportId = ids[i] };
            return pairs;
        }

        /// <summary>Decodes a demand report.</summary>
        public static HiveDemandReport DecodeDemand(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, DemandTag);
            var d = new HiveDemandReport(r.List(r2 => new HiveSkillDemand(ReadSkill(r2), FromMicro(r2.I64()), FromMicro(r2.I64()))), r.Bool());
            if (ReadStale(r.Extensions()) is { } stale) d = d with { Stale = stale };
            r.End();
            return d;
        }

        /// <summary>Encodes a directive.</summary>
        public static byte[] Encode(HiveDirectiveMessage m)
        {
            if (m.DirectiveId is not { Length: 16 }) throw new ArgumentException("A directive id is 16 bytes.", nameof(m));
            return new CanonicalWriter().Tag(DirectiveTag)
                .U64(m.Term).U64(m.PlanSeq).Bytes(m.DirectiveId).U8((byte)m.Kind).String(m.SkillKey)
                .List(m.Models, (w, k) => w.String(k))
                .Optional(m.Skill, WriteSkill)
                .Optional(m.MayEvict, (w, l) => w.List(l, (w2, k) => w2.String(k)))
                .Extensions(m.Kind == HiveDirectiveKind.SetBudget ? new[] { new CanonicalExtension(1, new CanonicalWriter().I64(m.BudgetBytes).ToArray()) } : null)
                .ToArray();
        }

        /// <summary>Decodes a directive.</summary>
        public static HiveDirectiveMessage DecodeDirective(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, DirectiveTag);
            var term = r.U64(); var seq = r.U64(); var id = r.Bytes();
            if (id.Length != 16) throw new CanonicalFormatException("A directive id is 16 bytes.");
            var m = new HiveDirectiveMessage(term, seq, id, Raw<HiveDirectiveKind>(r.U8()), r.String(), r.List(r2 => r2.String()),
                r.OptionalRef(ReadSkill), r.OptionalRef(r2 => (IReadOnlyList<string>)r2.List(r3 => r3.String())));
            var ext = r.Extensions();
            r.End();
            return m with { BudgetBytes = ExtI64(ext, 1, 0) };
        }

        /// <summary>Encodes a directive ack.</summary>
        public static byte[] Encode(HiveDirectiveAck a)
        {
            if (a.DirectiveId is not { Length: 16 }) throw new ArgumentException("A directive id is 16 bytes.", nameof(a));
            return new CanonicalWriter().Tag(AckTag)
                .Bytes(a.DirectiveId).U8((byte)a.Status).I64(Micro(a.Progress)).String(a.Reason)
                .List(a.Needs, (w, k) => w.String(k))
                .Extensions(null)
                .ToArray();
        }

        /// <summary>Decodes a directive ack.</summary>
        public static HiveDirectiveAck DecodeAck(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, AckTag);
            var id = r.Bytes();
            if (id.Length != 16) throw new CanonicalFormatException("A directive id is 16 bytes.");
            var a = new HiveDirectiveAck(id, Raw<HiveAckStatus>(r.U8()), FromMicro(r.I64()), r.String(), r.List(r2 => r2.String()));
            r.Extensions();
            r.End();
            return a;
        }

        /// <summary>Encodes a placement.</summary>
        public static byte[] Encode(HivePlacementMessage p)
        {
            var ext = new List<CanonicalExtension>();
            if (p.StaleSeen != null)
                ext.AddRange(StaleExtensions(p.StaleSeen) ?? new[] { new CanonicalExtension(1, new CanonicalWriter().List(Array.Empty<HiveStalePair>(), (w, s) => { }).ToArray()) });
            if (p.SecondsPerRequest is { Count: > 0 } seconds) ext.Add(new CanonicalExtension(3, EncodePairSeconds(seconds)));
            if (p.ReadySeconds is { Count: > 0 } ready) ext.Add(new CanonicalExtension(4, EncodePairSeconds(ready)));
            return new CanonicalWriter().Tag(PlacementTag)
                .U64(p.Term).U64(p.PlanSeq)
                .List(p.Placement.OrderBy(e => e.Key, StringComparer.Ordinal).ToList(), (w, e) => w.String(e.Key).List(e.Value, (w2, id) => w2.String(id)))
                .Extensions(ext.Count == 0 ? null : ext)
                .ToArray();
        }

        // Extensions 3 and 4 of a placement: skill key to (peer id to seconds), in microseconds, both levels sorted by key.
        private static byte[] EncodePairSeconds(IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> map) => new CanonicalWriter()
            .List(map.OrderBy(e => e.Key, StringComparer.Ordinal).ToList(), (w, e) => w.String(e.Key)
                .List(e.Value.OrderBy(v => v.Key, StringComparer.Ordinal).ToList(), (w2, v) => w2.String(v.Key).I64(Micro(v.Value))))
            .ToArray();

        private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? ReadSeconds(IReadOnlyList<CanonicalExtension> ext, ushort tag = 3)
        {
            foreach (var e in ext)
            {
                if (e.Tag != tag) continue;
                var er = new CanonicalReader(e.Value);
                var entries = er.List(x => (Key: x.String(), Peers: x.List(y => (Id: y.String(), Seconds: FromMicro(y.I64())))));
                er.End();
                var map = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
                foreach (var (key, peers) in entries)
                {
                    var perPeer = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var (id, s) in peers)
                        if (!perPeer.TryAdd(id, s)) throw new CanonicalFormatException($"Peer '{id}' appears twice for skill '{key}' in a placement's timing.");
                    if (!map.TryAdd(key, perPeer)) throw new CanonicalFormatException($"Skill '{key}' appears twice in a placement's timing.");
                }
                return map;
            }
            return null;
        }

        /// <summary>Decodes a placement.</summary>
        public static HivePlacementMessage DecodePlacement(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, PlacementTag);
            var term = r.U64(); var seq = r.U64();
            var entries = r.List(r2 => (Key: r2.String(), Peers: (IReadOnlyList<string>)r2.List(r3 => r3.String())));
            var ext = r.Extensions();
            var staleSeen = ReadStale(ext);
            var seconds = ReadSeconds(ext);
            var ready = ReadSeconds(ext, 4);
            r.End();
            var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var (k, v) in entries)
                if (!map.TryAdd(k, v)) throw new CanonicalFormatException($"Skill '{k}' appears twice in a placement.");
            return new HivePlacementMessage(term, seq, map) { StaleSeen = staleSeen, SecondsPerRequest = seconds, ReadySeconds = ready };
        }

        /// <summary>Encodes an advert request.</summary>
        public static byte[] EncodeAdvertRequest(ulong term) => new CanonicalWriter().Tag(AdvertRequestTag).U64(term).Extensions(null).ToArray();

        /// <summary>Decodes an advert request: the requesting coordinator's term.</summary>
        public static ulong DecodeAdvertRequest(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, AdvertRequestTag);
            var term = r.U64();
            r.Extensions();
            r.End();
            return term;
        }

        private static Guid RequestId(CanonicalReader r) => r.Bytes() is { Length: 16 } id ? new Guid(id) : throw new CanonicalFormatException("A request id has 16 bytes.");

        /// <summary>Encodes a request for a file.</summary>
        public static byte[] EncodeFileAsk(Guid id, Files.HiveFileId file, long from) =>
            new CanonicalWriter().Tag(FileAskTag).Bytes(id.ToByteArray()).String(file.ContentId).I64(file.Size).I64(from).Extensions(null).ToArray();

        /// <summary>Decodes a request for a file. Its values are not checked here.</summary>
        public static (Guid Id, Files.HiveFileId File, long From) DecodeFileAsk(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, FileAskTag);
            var id = RequestId(r); var content = r.String(); var size = r.I64(); var from = r.I64();
            r.Extensions();
            r.End();
            return (id, new Files.HiveFileId(content, size), from);
        }

        /// <summary>Encodes the answer to a request for a file.</summary>
        public static byte[] EncodeFileAnswer(Guid id, HiveFileStatus status) => new CanonicalWriter().Tag(FileAnswerTag).Bytes(id.ToByteArray()).U8((byte)status).Extensions(null).ToArray();

        /// <summary>Decodes the answer to a request for a file. A status this version does not know counts as <see cref="HiveFileStatus.Ended"/>.</summary>
        public static (Guid Id, HiveFileStatus Status) DecodeFileAnswer(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, FileAnswerTag);
            var id = RequestId(r); var status = r.U8();
            r.Extensions();
            r.End();
            return (id, status <= (byte)HiveFileStatus.Ended ? (HiveFileStatus)status : HiveFileStatus.Ended);
        }

        /// <summary>Encodes how far a sender may send.</summary>
        public static byte[] EncodeFileCredit(Guid id, long upTo) => new CanonicalWriter().Tag(FileCreditTag).Bytes(id.ToByteArray()).I64(upTo).Extensions(null).ToArray();

        /// <summary>Decodes how far a sender may send; 0 is stop.</summary>
        public static (Guid Id, long UpTo) DecodeFileCredit(ReadOnlyMemory<byte> data)
        {
            var r = Reader(data, FileCreditTag);
            var id = RequestId(r); var upTo = r.I64();
            r.Extensions();
            r.End();
            return upTo >= 0 ? (id, upTo) : throw new CanonicalFormatException("A negative credit.");
        }
    }
}
