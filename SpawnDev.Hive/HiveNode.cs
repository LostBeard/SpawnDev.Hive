using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Coordination;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.Hive
{
    /// <summary>Timing and tuning for a <see cref="HiveNode"/>.</summary>
    public sealed class HiveNodeOptions
    {
        /// <summary>How often a peer re-sends its advert to the coordinator (also sent at once on a change).</summary>
        public TimeSpan AdvertInterval { get; init; } = TimeSpan.FromSeconds(5);
        /// <summary>How often a router sends its demand report (an unplaced skill's report goes at once).</summary>
        public TimeSpan DemandInterval { get; init; } = TimeSpan.FromSeconds(5);
        /// <summary>The window demand rates are measured over.</summary>
        public TimeSpan DemandWindow { get; init; } = TimeSpan.FromSeconds(30);
        /// <summary>How often the coordinator re-plans without a trigger.</summary>
        public TimeSpan PlanInterval { get; init; } = TimeSpan.FromSeconds(5);
        /// <summary>After taking a term, the longest the coordinator waits for the members online to say what they hold before it plans (Data's finding E).</summary>
        public TimeSpan AdvertWait { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How long after its term begins a coordinator plans with a PARTIAL view while a registry member has not been seen (see
        /// <see cref="Planning.HiveSnapshot.PartialView"/>: shares may shrink but not grow). After it, shares may grow even with
        /// members unseen, and <see cref="HiveNode.PartialViewExpired"/> reports them. Default 3 minutes: longer than a realistic join
        /// (Data's 3-machine M2, 2026-12-01: a peer on OpenCL took 114 s to publish its key).
        /// </summary>
        public TimeSpan PartialViewGrace { get; init; } = TimeSpan.FromMinutes(3);

        /// <summary>
        /// A member online this long without advertising counts as seen: it is a requester-only member (no host), so it shares no
        /// device. Default 10 s, two advert intervals.
        /// </summary>
        public TimeSpan RequesterOnlyAfter { get; init; } = TimeSpan.FromSeconds(10);
        /// <summary>How long a refused or failed (peer, skill) pair is not used.</summary>
        public TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(30);
        /// <summary>An unanswered directive is re-sent after this.</summary>
        public TimeSpan DirectiveResendAfter { get; init; } = TimeSpan.FromSeconds(10);
        /// <summary>How long <c>HiveNode.PickAsync</c> waits for a placement that includes the skill.</summary>
        public TimeSpan PickTimeout { get; init; } = TimeSpan.FromSeconds(30);
        /// <summary>The link speed the router assumes for a peer before <see cref="HiveNode.ReportTransfer"/> has measured it.</summary>
        public double DefaultBytesPerSecond { get; init; } = 10_000_000;
        /// <summary>The node's loop period.</summary>
        public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(100);
        /// <summary>
        /// When a skill without a peer was given the place of another's further copy, it keeps it for this many times its load from disk
        /// (<see cref="HivePlannerOptions.LoadSecondsPerGB"/>) after the demand for it has ended. So a skill that is asked for now and then does
        /// not make a device load the two in turn.
        /// </summary>
        public double KeepPlaceLoads { get; init; } = 5;
        /// <summary>Planner tuning.</summary>
        public HivePlannerOptions Planner { get; init; } = new();
    }

    /// <summary>A routed request's peer. Dispose it when the request is done, so the router's per-peer count drops.</summary>
    public sealed class HiveRoute : IDisposable
    {
        private Action? _done;
        internal HiveRoute(string peerId, SwarmSession? session, Action done, IReadOnlyList<HiveRouteEstimate> candidates)
        {
            PeerId = peerId; Session = session; _done = done; Candidates = candidates;
            EstimatedSeconds = candidates.FirstOrDefault(c => c.PeerId == peerId)?.EstimatedSeconds ?? 0;
        }
        /// <summary>The chosen peer's id.</summary>
        public string PeerId { get; }
        /// <summary>The chosen peer's estimated seconds to finish this request (see <see cref="HiveRouteEstimate.EstimatedSeconds"/>).</summary>
        public double EstimatedSeconds { get; }
        /// <summary>
        /// Every peer the router weighed, in placement order (this device last when it was added as a local option), with the estimate
        /// behind the pick: the chosen one has the lowest <see cref="HiveRouteEstimate.EstimatedSeconds"/>. For "desktop ~8 s vs ~30 s
        /// here" displays.
        /// </summary>
        public IReadOnlyList<HiveRouteEstimate> Candidates { get; }
        /// <summary>The session to send the request on, or null when the chosen peer is this one (serve it locally).</summary>
        public SwarmSession? Session { get; }
        /// <summary>Marks the request done.</summary>
        public void Dispose() => Interlocked.Exchange(ref _done, null)?.Invoke();
    }

    /// <summary>One peer the router weighed for a request, and its estimate.</summary>
    /// <param name="PeerId">The peer's id.</param>
    /// <param name="IsSelf">The peer is this device (no transfer).</param>
    /// <param name="SecondsPerRequest">Its service time: for a remote peer what the coordinator planned it with
    /// (<see cref="HivePlacementMessage.SecondsPerRequest"/>), for this device its own measured time or the expected time over its
    /// SpeedFactor; the caller's expected seconds when neither is known.</param>
    /// <param name="Outstanding">Requests this router already has outstanding there.</param>
    /// <param name="TransferSeconds">The request's bytes over the measured link speed (0 for this device).</param>
    /// <param name="EstimatedSeconds">ReadySeconds + (Outstanding + 1) x SecondsPerRequest + TransferSeconds.</param>
    /// <param name="ReadySeconds">Time until the peer holds the skill's models in memory (a load, or a download first): for a remote
    /// peer the coordinator's (<see cref="HivePlacementMessage.ReadySeconds"/>), for this device from its own resident and cached models.</param>
    public sealed record HiveRouteEstimate(string PeerId, bool IsSelf, double SecondsPerRequest, int Outstanding, double TransferSeconds, double EstimatedSeconds, double ReadySeconds = 0);

    /// <summary>
    /// One hive member (PLAN-Hive, M2 design): its peer agent (advertises, carries out directives through its <see cref="IHiveSkillHost"/>),
    /// its router (<c>PickAsync</c>) and, while it holds the Swarm lease, the coordinator that plans with <see cref="HivePlanner"/>.
    /// Attach every session before starting it, as with <see cref="SwarmCoordinator"/>. Requests never pass through here: the route names a
    /// session and the consumer sends on its own message types.
    /// </summary>
    public sealed class HiveNode : IDisposable
    {
        private readonly SwarmCoordinator _coordinator;
        private readonly IHiveSkillHost? _host;
        private readonly HiveNodeOptions _o;
        private readonly object _gate = new();
        private readonly Dictionary<string, SwarmSession> _sessions = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new();
        private Task? _loop;
        private static long Now => Environment.TickCount64;

        /// <summary>
        /// Creates the node for this device. Pass a null <paramref name="host"/> for a member that only sends requests (Lore's note,
        /// 2026-11-30): it never advertises, so the planner never places a skill on it, but it routes, reports demand and can still hold
        /// the Swarm lease and plan.
        /// </summary>
        public HiveNode(SwarmCoordinator coordinator, byte[] selfDevicePublicKey, IHiveSkillHost? host, HiveNodeOptions? options = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _host = host;
            _o = options ?? new HiveNodeOptions();
            SelfId = Id(selfDevicePublicKey ?? throw new ArgumentNullException(nameof(selfDevicePublicKey)));
            if (_host != null) _host.Changed += () => Volatile.Write(ref _advertDirty, true);
            _coordinator.OnChanged += _ => Volatile.Write(ref _advertDirty, true);
        }

        /// <summary>This member's peer id (its device key, lowercase hex).</summary>
        public string SelfId { get; }

        /// <summary>The newest placement this member has received.</summary>
        public HivePlacementMessage? Placement { get { lock (_gate) return _placement; } }

        /// <summary>Raised on the coordinator after each plan.</summary>
        public event Action<HivePlan>? Planned;

        /// <summary>Raised when this member receives a directive it accepted (before carrying it out).</summary>
        public event Action<HiveDirectiveMessage>? DirectiveReceived;

        /// <summary>Tests: raised after this member answers a directive.</summary>
        internal event Action<HiveDirectiveMessage, HiveDirectiveAck>? AckSent;

        /// <summary>Raised when a placement newer than the last one arrives.</summary>
        public event Action<HivePlacementMessage>? PlacementChanged;

        /// <summary>The advert feature a host lists when it applies SetBudget directives (finding F).</summary>
        public const string SetBudgetFeature = "set-budget";

        private static string Id(byte[] key) => Convert.ToHexString(key).ToLowerInvariant();
        private string? CoordinatorId { get { var c = _coordinator.Coordinator; return c == null ? null : Id(c); } }

        /// <summary>Registers the Hive message types on a session. Call before <see cref="SwarmSession.Start"/>.</summary>
        public void Attach(SwarmSession session)
        {
            var peer = Id(session.PeerDevicePublicKey);
            session.Register(HiveWireTypes.Advert, SwarmRole.Worker, m => Handle(() => OnAdvert(peer, HiveWire.DecodeAdvert(m.Payload))));
            session.Register(HiveWireTypes.Demand, SwarmRole.Worker, m => Handle(() => OnDemand(peer, HiveWire.DecodeDemand(m.Payload))));
            session.Register(HiveWireTypes.DirectiveAck, SwarmRole.Worker, m => Handle(() => OnAck(peer, HiveWire.DecodeAck(m.Payload))));
            session.Register(HiveWireTypes.Directive, SwarmRole.Coordinator, m => Handle(() => OnDirective(peer, HiveWire.DecodeDirective(m.Payload))));
            session.Register(HiveWireTypes.Placement, SwarmRole.Coordinator, m => Handle(() => OnPlacement(peer, HiveWire.DecodePlacement(m.Payload))));
            session.Register(HiveWireTypes.AdvertRequest, SwarmRole.Coordinator, m => Handle(() => OnAdvertRequest(peer, HiveWire.DecodeAdvertRequest(m.Payload))));
            // Hive's whole range: a Hive message type from a newer peer is dropped and counted, never a session close (wire version 2).
            session.ReserveRange(0x400, 0x4FF);
            lock (_gate) _sessions[peer] = session;
            _ = session.Closed.ContinueWith(_ =>
            {
                lock (_gate) { if (_sessions.TryGetValue(peer, out var s) && ReferenceEquals(s, session)) _sessions.Remove(peer); _planDirty = true; }
            }, TaskScheduler.Default);
            Volatile.Write(ref _advertDirty, true);
        }

        // A malformed message throws CanonicalFormatException out of the handler, which closes that session (Swarm's rule for a bad frame).
        private static Task Handle(Action a) { a(); return Task.CompletedTask; }

        /// <summary>Starts the node's loop.</summary>
        public void Start()
        {
            if (_loop != null) return;
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try { await Task.Delay(_o.Tick, _stop.Token); } catch (OperationCanceledException) { return; }
                try { await TickAsync(); } catch (Exception) when (!_stop.IsCancellationRequested) { /* retried next tick */ }
            }
        }

        private async Task TickAsync()
        {
            var now = Now;
            var coord = CoordinatorId;
            // Peer agent: advert to the coordinator, on a change or on the interval.
            if (coord != null && (Volatile.Read(ref _advertDirty) || now >= _nextAdvert || coord != _advertedTo))
            {
                Volatile.Write(ref _advertDirty, false);
                _nextAdvert = now + (long)_o.AdvertInterval.TotalMilliseconds;
                if (coord != _advertedTo)
                {
                    lock (_gate) _formerCoordinator = _advertedTo;
                    _advertedTo = coord;
                    await SendDemandAsync(coord);
                }
                await SendAdvertAsync(coord, 0);
            }
            // Router: demand report on the interval.
            if (coord != null && now >= _nextDemand)
            {
                _nextDemand = now + (long)_o.DemandInterval.TotalMilliseconds;
                var report = DemandReport(urgent: false);
                if (report.Skills.Count > 0) await SendToAsync(coord, HiveWireTypes.Demand, HiveWire.Encode(report));
            }
            // Coordinator.
            if (_coordinator.IsCoordinator) await CoordinatorTickAsync(now);
        }

        // ---------------------------------------------------------------- sending

        private async Task SendToAsync(string peer, ushort type, byte[] payload)
        {
            if (peer == SelfId) { DispatchLocal(type, payload); return; }
            SwarmSession? s;
            lock (_gate) _sessions.TryGetValue(peer, out s);
            if (s == null || s.Closed.IsCompleted) return;
            try { await s.SendAsync(type, payload); } catch (InvalidOperationException) { } // closed meanwhile (ObjectDisposedException included)
        }

        private void DispatchLocal(ushort type, byte[] payload)
        {
            switch (type)
            {
                case HiveWireTypes.Advert: OnAdvert(SelfId, HiveWire.DecodeAdvert(payload)); break;
                case HiveWireTypes.Demand: OnDemand(SelfId, HiveWire.DecodeDemand(payload)); break;
                case HiveWireTypes.DirectiveAck: OnAck(SelfId, HiveWire.DecodeAck(payload)); break;
                case HiveWireTypes.Directive: OnDirective(SelfId, HiveWire.DecodeDirective(payload)); break;
                case HiveWireTypes.Placement: OnPlacement(SelfId, HiveWire.DecodePlacement(payload)); break;
                case HiveWireTypes.AdvertRequest: OnAdvertRequest(SelfId, HiveWire.DecodeAdvertRequest(payload)); break;
            }
        }

        private List<string> OnlinePeers()
        {
            lock (_gate) return _sessions.Where(p => !p.Value.Closed.IsCompleted).Select(p => p.Key).Append(SelfId).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// How the data of each connected device travels, by peer id: <see cref="SpawnDev.RTC.RTCSelectedRoute.IsRelayed"/> says whether it goes through a
        /// TURN relay. The value is null for a device whose connection has no route (it is just ending). A route can change while a connection is open: ask
        /// again to show the present one.
        /// </summary>
        public async Task<IReadOnlyDictionary<string, SpawnDev.RTC.RTCSelectedRoute?>> GetRoutesAsync()
        {
            KeyValuePair<string, SwarmSession>[] open;
            lock (_gate) open = _sessions.Where(p => !p.Value.Closed.IsCompleted).ToArray();
            var routes = await Task.WhenAll(open.Select(async p =>
            {
                try { return await p.Value.GetSelectedRouteAsync(); }
                catch { return null; } // closed meanwhile
            }));
            return open.Zip(routes).ToDictionary(x => x.First.Key, x => x.Second, StringComparer.Ordinal);
        }

        // ---------------------------------------------------------------- peer agent

        private bool _advertDirty = true;
        private long _nextAdvert;
        private string? _advertedTo;
        private string? _formerCoordinator; // whose lease ran out: a new coordinator does not wait for its answer
        private ulong _highestDirectiveTerm;
        private readonly Dictionary<string, HiveDirectiveAck?> _directivesSeen = new(StringComparer.Ordinal);
        private HivePlacementMessage? _placement;
        private TaskCompletionSource _placementSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // To a new coordinator, always before the advert and also when nothing is asked for: whoever has told it what it holds has then told it
        // what it needs too. Until 0.3.11 the demand came with the next interval (5 s), and until then the new coordinator took every skill for
        // one nobody asks for and unloaded it, in the whole hive.
        private Task SendDemandAsync(string to) => SendToAsync(to, HiveWireTypes.Demand, HiveWire.Encode(DemandReport(urgent: false)));

        private async Task SendAdvertAsync(string to, ulong term)
        {
            if (_host == null) return; // a requester-only member offers nothing to place on
            var st = await _host.GetStateAsync();
            lock (_gate) _selfState = st;
            var advert = new HiveAdvert(term, st.Backend, st.BudgetBytes, st.Resident, st.Cached, st.QueueDepth, st.MeasuredSecondsPerRequest, st.SpeedFactor, st.PluggedIn, st.FailedSkills,
                Features: st.SupportsSetBudget ? new[] { SetBudgetFeature } : Array.Empty<string>(),
                DeviceId: st.DeviceId, DeviceTotalBytes: st.DeviceTotalBytes, DeviceFreeBytes: st.DeviceFreeBytes);
            await SendToAsync(to, HiveWireTypes.Advert, HiveWire.Encode(advert));
        }

        private void OnAdvertRequest(string from, ulong term)
        {
            if (from != CoordinatorId) return; // only the lease holder asks
            _ = AnswerAsync(from, term);
        }

        private async Task AnswerAsync(string to, ulong term)
        {
            await SendDemandAsync(to);
            await SendAdvertAsync(to, term);
        }

        private void OnDirective(string from, HiveDirectiveMessage m)
        {
            if (from != CoordinatorId) return; // strict: only the current lease holder directs; a directive racing the lease is re-sent later
            var key = Convert.ToHexString(m.DirectiveId);
            HiveDirectiveAck? done;
            lock (_gate)
            {
                if (m.Term < _highestDirectiveTerm) return;
                _highestDirectiveTerm = m.Term;
                if (_directivesSeen.TryGetValue(key, out done))
                {
                    // A re-send: answer with the final ack if there is one; otherwise it is still running.
                    if (done != null) _ = SendToAsync(from, HiveWireTypes.DirectiveAck, HiveWire.Encode(done));
                    return;
                }
                _directivesSeen[key] = null;
                if (_directivesSeen.Count > 4096) _directivesSeen.Remove(_directivesSeen.Keys.First());
            }
            DirectiveReceived?.Invoke(m);
            _ = Task.Run(async () =>
            {
                HiveHostResult r;
                try
                {
                    if (m.Kind is not (HiveDirectiveKind.Load or HiveDirectiveKind.Unload or HiveDirectiveKind.SetBudget)) r = new HiveHostResult(HiveAckStatus.Refused, $"unsupported directive kind {(int)m.Kind}");
                    else if (_host == null) r = new HiveHostResult(HiveAckStatus.Refused, "this member hosts nothing");
                    else if (m.Kind == HiveDirectiveKind.SetBudget) r = m.BudgetBytes > 0 ? await _host.SetBudgetAsync(m.BudgetBytes) : new HiveHostResult(HiveAckStatus.Failed, "a SetBudget without a budget");
                    else if (m.Kind == HiveDirectiveKind.Load)
                    {
                        if (m.Skill == null) r = new HiveHostResult(HiveAckStatus.Failed, "a Load without its skill definition");
                        else
                        {
                            // Received: the coordinator makes this peer routable for the skill only once it knows the Load arrived, so a
                            // request never reaches a peer that has no assignment yet (Data's M2 dry run: request +136 ms, Load +137 ms).
                            await SendToAsync(from, HiveWireTypes.DirectiveAck, HiveWire.Encode(new HiveDirectiveAck(m.DirectiveId, HiveAckStatus.Progress, 0, "", Array.Empty<string>())));
                            long lastSent = 0;
                            var progress = new Progress<double>(p =>
                            {
                                if (Now - Interlocked.Read(ref lastSent) < 500) return;
                                Interlocked.Exchange(ref lastSent, Now);
                                _ = SendToAsync(from, HiveWireTypes.DirectiveAck, HiveWire.Encode(new HiveDirectiveAck(m.DirectiveId, HiveAckStatus.Progress, Math.Clamp(p, 0, 1), "", Array.Empty<string>())));
                            });
                            r = await _host.LoadAsync(m.Skill, m.Models, m.MayEvict, progress, _stop.Token);
                        }
                    }
                    else r = await _host.UnloadAsync(m.SkillKey, m.Models);
                }
                catch (Exception ex) { r = new HiveHostResult(HiveAckStatus.Failed, ex.Message); }
                var ack = new HiveDirectiveAck(m.DirectiveId, r.Status is HiveAckStatus.Progress ? HiveAckStatus.Failed : r.Status, 1, r.Reason, r.Needs ?? Array.Empty<string>());
                lock (_gate) _directivesSeen[key] = ack;
                Volatile.Write(ref _advertDirty, true);
                await SendToAsync(from, HiveWireTypes.DirectiveAck, HiveWire.Encode(ack));
                AckSent?.Invoke(m, ack);
            });
        }

        private string? _placementFrom;

        /// <summary>
        /// Whether a newer placement clears a router's stale mark for (peer, skill) (pure, for tests): only when it echoes that report
        /// (<see cref="HivePlacementMessage.StaleSeen"/>), when it comes from a coordinator older than 0.2.7 (no StaleSeen), or when the
        /// mark is older than RetryAfter.
        /// </summary>
        internal static bool ClearsStaleMark(HivePlacementMessage newer, string peer, string skill, ulong reportId, long markedAt, long now, long retryAfterMs) =>
            newer.StaleSeen == null || now - markedAt > retryAfterMs
            // The echo must answer THIS report (0.2.8 ids); an echo without ids (a 0.2.7 coordinator) answers by pair, as 0.2.7 did.
            || newer.StaleSeen.Any(s => s.PeerId == peer && s.SkillKey == skill && (s.ReportId == reportId || s.ReportId == 0));

        private static ulong NewReportId()
        {
            Span<byte> b = stackalloc byte[8];
            System.Security.Cryptography.RandomNumberGenerator.Fill(b);
            var id = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(b);
            return id == 0 ? 1 : id;
        }

        /// <summary>
        /// Whether a placement from <paramref name="from"/> (already checked to be the current lease holder) replaces the one held. Within
        /// one coordinator, newer means a higher (term, plan sequence). From a DIFFERENT coordinator, a placement of the same or a higher
        /// term replaces it: two members can both coordinate in one term (each claims while alone; the lease then converges on the higher
        /// rank WITHOUT a new term), and their plan sequences are unrelated, so comparing them would keep a former coordinator's stale
        /// placement until the new one's sequence caught up. Only an older term is refused.
        /// </summary>
        internal static bool SupersedesPlacement(HivePlacementMessage? held, string? heldFrom, HivePlacementMessage incoming, string from)
        {
            if (held == null) return true;
            if (incoming.Term != held.Term) return incoming.Term > held.Term;
            if (!string.Equals(from, heldFrom, StringComparison.Ordinal)) return true;
            return incoming.PlanSeq > held.PlanSeq;
        }

        private void OnPlacement(string from, HivePlacementMessage p)
        {
            if (from != CoordinatorId) return;
            TaskCompletionSource signal;
            lock (_gate)
            {
                if (!SupersedesPlacement(_placement, _placementFrom, p, from)) return;
                _placement = p;
                _placementFrom = from;
                // A newer placement clears a staleness mark only once the coordinator has planned with that report (it echoes it in
                // StaleSeen); a placement from an older coordinator (no StaleSeen) clears every mark, as before 0.2.7. A mark older than
                // RetryAfter goes too, so a report the coordinator never saw cannot exclude a peer for good.
                var now = Now;
                foreach (var (k, v) in _stale.ToList())
                    if (ClearsStaleMark(p, k.Peer, k.Skill, v.ReportId, v.At, now, (long)_o.RetryAfter.TotalMilliseconds)) _stale.Remove(k);
                signal = _placementSignal;
                _placementSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            signal.TrySetResult();
            PlacementChanged?.Invoke(p);
        }

        // ---------------------------------------------------------------- router

        private long _nextDemand;
        private readonly Dictionary<string, (HiveSkill Skill, double Seconds, Queue<long> Picks)> _demand = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _countedRequests = new();
        private readonly Queue<Guid> _countedOrder = new();
        private readonly Dictionary<string, int> _outstanding = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Peer, string Skill), (long At, ulong ReportId)> _stale = new();

        /// <summary>
        /// Chooses the peer for one request of <paramref name="skill"/>: among the placement's peers for it (minus <paramref name="exclude"/>,
        /// minus peers marked stale, and only peers with an open session or this one), the one with the fewest requests this router has
        /// outstanding there. The request counts once toward demand, by <paramref name="requestId"/>, however often it fails over (Data's
        /// finding D). With no placement yet, it sends an urgent demand report and waits up to <see cref="HiveNodeOptions.PickTimeout"/>.
        /// </summary>
        public Task<HiveRoute> PickAsync(HiveSkill skill, double expectedSecondsPerRequest, Guid requestId, IReadOnlyCollection<string>? exclude = null, CancellationToken cancellationToken = default)
            => PickAsync(skill, expectedSecondsPerRequest, requestId, 0, exclude, cancellationToken);

        /// <summary>
        /// As <see cref="PickAsync(HiveSkill, double, Guid, IReadOnlyCollection{string}?, CancellationToken)"/>, also weighing the request's
        /// <paramref name="transferBytes"/> (its data in and out) against this node's measured link speed to each placed peer, with this device
        /// costing no transfer (Lore's offload rule 3: remote completion plus transfer must beat local). Report measured transfers with
        /// <see cref="ReportTransfer"/>; until then a peer is assumed at <see cref="HiveNodeOptions.DefaultBytesPerSecond"/>.
        /// <para><paramref name="expectedSecondsPerRequest"/> is in REFERENCE-device seconds (a device with SpeedFactor 1.0): a peer
        /// without a measured time for the skill is estimated at expected / its SpeedFactor, by the planner and by this router alike.
        /// Nothing divides by the requester's own factor, so a device that measured its own time passes measured x its SpeedFactor.
        /// A peer's measured time for the skill (<see cref="HiveHostState.MeasuredSecondsPerRequest"/>) always wins over the factor.</para>
        /// </summary>
        public async Task<HiveRoute> PickAsync(HiveSkill skill, double expectedSecondsPerRequest, Guid requestId, long transferBytes, IReadOnlyCollection<string>? exclude = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(skill);
            lock (_gate)
            {
                if (_countedRequests.Add(requestId))
                {
                    _countedOrder.Enqueue(requestId);
                    if (_countedOrder.Count > 65536) _countedRequests.Remove(_countedOrder.Dequeue());
                    if (!_demand.TryGetValue(skill.Key, out var d)) _demand[skill.Key] = d = (skill, expectedSecondsPerRequest, new Queue<long>());
                    d.Picks.Enqueue(Now);
                    _demand[skill.Key] = (skill, expectedSecondsPerRequest, d.Picks);
                }
            }
            var deadline = Now + (long)_o.PickTimeout.TotalMilliseconds;
            var urgentSent = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task waitFor;
                lock (_gate)
                {
                    var (choice, estimates) = Choose(skill, exclude, expectedSecondsPerRequest, transferBytes);
                    if (choice != null)
                    {
                        _outstanding[choice] = _outstanding.GetValueOrDefault(choice) + 1;
                        var session = choice == SelfId ? null : _sessions[choice];
                        var chosen = choice;
                        return new HiveRoute(choice, session, () => { lock (_gate) _outstanding[chosen] = Math.Max(0, _outstanding.GetValueOrDefault(chosen) - 1); }, estimates);
                    }
                    waitFor = _placementSignal.Task;
                }
                if (!urgentSent && CoordinatorId is string coord)
                {
                    urgentSent = true;
                    await SendToAsync(coord, HiveWireTypes.Demand, HiveWire.Encode(DemandReport(urgent: true)));
                }
                var left = deadline - Now;
                if (left <= 0) throw new TimeoutException($"Hive: no peer is placed for skill '{skill.Key}' within {_o.PickTimeout.TotalSeconds:0} s.");
                // Wake on a new placement, or re-check soon (the coordinator may not be known yet, or sessions may open).
                await Task.WhenAny(waitFor, Task.Delay((int)Math.Min(left, 250), cancellationToken));
                if (CoordinatorId == null) urgentSent = false; // no coordinator yet: send the urgent report once one is known
            }
        }

        /// <summary>
        /// The peer answered that it does not serve <paramref name="skillKey"/> (SpawnDev.AI's 409 model_not_assigned): the placement is
        /// stale there. This router stops choosing that peer for the skill until a newer placement arrives, and tells the coordinator.
        /// </summary>
        public void ReportStale(string peerId, string skillKey)
        {
            // Every refusal is a new report (a new id), even for a pair reported before: the coordinator re-opens it.
            lock (_gate) _stale[(peerId, skillKey)] = (Now, NewReportId());
            Volatile.Write(ref _planDirtyRemote, true);
            if (CoordinatorId is string coord) _ = SendToAsync(coord, HiveWireTypes.Demand, HiveWire.Encode(DemandReport(urgent: true)));
        }

        private bool _planDirtyRemote;

        // Called under _gate.
        private (string? Choice, IReadOnlyList<HiveRouteEstimate> Estimates) Choose(HiveSkill skill, IReadOnlyCollection<string>? exclude, double expectedSeconds, long transferBytes)
        {
            var skillKey = skill.Key;
            var candidates = new List<RouteCandidate>();
            // This device, when its host can serve the skill for its own requests although it is not placed here (zero transfer).
            var local = _host != null && exclude?.Contains(SelfId) != true && !_stale.ContainsKey((SelfId, skillKey)) && _host.CanServeLocally(skill);
            if (_placement == null || !_placement.Placement.TryGetValue(skillKey, out var peers))
            {
                if (!local) return (null, Array.Empty<HiveRouteEstimate>());
                peers = Array.Empty<string>();
            }
            foreach (var p in peers)
            {
                if (exclude?.Contains(p) == true || _stale.ContainsKey((p, skillKey))) continue;
                if (p != SelfId && (!_sessions.TryGetValue(p, out var s) || s.Closed.IsCompleted)) continue;
                candidates.Add(new RouteCandidate(p, p == SelfId, _outstanding.GetValueOrDefault(p), _linkBytesPerSecond.TryGetValue(p, out var bps) ? bps : _o.DefaultBytesPerSecond,
                    ServiceSeconds(skillKey, p, expectedSeconds), ReadySecondsFor(skill, p)));
            }
            if (local && !candidates.Any(c => c.IsSelf)) candidates.Add(new RouteCandidate(SelfId, true, _outstanding.GetValueOrDefault(SelfId), 0, ServiceSeconds(skillKey, SelfId, expectedSeconds), ReadySecondsFor(skill, SelfId)));
            var estimates = EstimateRoutes(candidates, expectedSeconds, transferBytes);
            return (Best(estimates), estimates);
        }

        // Called under _gate. A peer's seconds per request for the skill: this device's own measured time (else the expected time over
        // its SpeedFactor) from its last host state; a remote peer's from the placement (what the coordinator planned it with); else 0,
        // meaning "use the caller's expected seconds".
        private double ServiceSeconds(string skillKey, string peerId, double expectedSeconds)
        {
            if (peerId == SelfId && _selfState is { } st)
            {
                if (st.MeasuredSecondsPerRequest.TryGetValue(skillKey, out var m) && m > 0) return m;
                if (st.SpeedFactor > 0) return expectedSeconds / Math.Max(0.01, st.SpeedFactor);
            }
            if (_placement?.SecondsPerRequest is { } map && map.TryGetValue(skillKey, out var perPeer) && perPeer.TryGetValue(peerId, out var s) && s > 0) return s;
            return 0;
        }

        // Called under _gate. Seconds until the peer holds the skill's models: this device from its own last host state; a remote peer
        // from the placement (the coordinator's view, 0 once it acknowledged the Load Ready); 0 when unknown.
        private double ReadySecondsFor(HiveSkill skill, string peerId)
        {
            if (peerId == SelfId && _selfState is { } st) return HivePlanner.ReadySeconds(st.Resident, st.Cached, skill, _o.Planner);
            if (_placement?.ReadySeconds is { } map && map.TryGetValue(skill.Key, out var perPeer) && perPeer.TryGetValue(peerId, out var s) && s > 0) return s;
            return 0;
        }

        // This device's last host state (SendAdvertAsync), for ServiceSeconds and ReadySecondsFor. Under _gate.
        private HiveHostState? _selfState;

        internal readonly record struct RouteCandidate(string PeerId, bool IsSelf, int Outstanding, double BytesPerSecond, double SecondsPerRequest = 0, double ReadySeconds = 0);

        /// <summary>
        /// The router's choice (pure, for tests): the lowest (requests this router has outstanding there + 1) x seconds per request, plus
        /// transferBytes over the link speed (zero for this device); ties keep the placement's order. With no transfer it is the fewest
        /// outstanding, as before.
        /// </summary>
        internal static string? ChooseRoute(IReadOnlyList<RouteCandidate> candidates, double expectedSeconds, long transferBytes)
            => Best(EstimateRoutes(candidates, expectedSeconds, transferBytes));

        /// <summary>Each candidate's estimate (pure, for tests): its seconds until ready, plus (outstanding + 1) x its seconds per request
        /// (the caller's expected seconds when it has none), plus transferBytes over its link speed (zero for this device).</summary>
        internal static IReadOnlyList<HiveRouteEstimate> EstimateRoutes(IReadOnlyList<RouteCandidate> candidates, double expectedSeconds, long transferBytes)
        {
            var list = new HiveRouteEstimate[candidates.Count];
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var service = Math.Max(c.SecondsPerRequest > 0 ? c.SecondsPerRequest : expectedSeconds, 0.001);
                var transfer = c.IsSelf ? 0 : transferBytes / Math.Max(1.0, c.BytesPerSecond);
                var ready = Math.Max(0, c.ReadySeconds);
                list[i] = new HiveRouteEstimate(c.PeerId, c.IsSelf, service, c.Outstanding, transfer, ready + (c.Outstanding + 1) * service + transfer, ready);
            }
            return list;
        }

        // The lowest estimate; ties keep the first (placement order).
        private static string? Best(IReadOnlyList<HiveRouteEstimate> estimates)
        {
            string? best = null; var bestScore = double.MaxValue;
            foreach (var e in estimates)
                if (e.EstimatedSeconds < bestScore) { best = e.PeerId; bestScore = e.EstimatedSeconds; }
            return best;
        }

        private readonly Dictionary<string, double> _linkBytesPerSecond = new(StringComparer.Ordinal);

        /// <summary>
        /// Reports a measured transfer to or from <paramref name="peerId"/> (bytes over the time it took), which the router uses to weigh
        /// <c>transferBytes</c>. Kept as an average (EWMA, weight 0.3 on the newest).
        /// </summary>
        public void ReportTransfer(string peerId, long bytes, TimeSpan elapsed)
        {
            if (bytes <= 0 || elapsed <= TimeSpan.Zero) return;
            var bps = bytes / elapsed.TotalSeconds;
            lock (_gate) _linkBytesPerSecond[peerId] = _linkBytesPerSecond.TryGetValue(peerId, out var old) ? old * 0.7 + bps * 0.3 : bps;
        }

        private HiveDemandReport DemandReport(bool urgent)
        {
            var cutoff = Now - (long)_o.DemandWindow.TotalMilliseconds;
            var window = Math.Max(1, _o.DemandWindow.TotalSeconds);
            var list = new List<HiveSkillDemand>();
            lock (_gate)
            {
                foreach (var (key, d) in _demand.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    while (d.Picks.Count > 0 && d.Picks.Peek() < cutoff) d.Picks.Dequeue();
                    // A skill picked at all in the window has demand: at least one request per window.
                    if (d.Picks.Count > 0) list.Add(new HiveSkillDemand(d.Skill, d.Picks.Count / window, d.Seconds));
                }
            }
            List<HiveStalePair> stale;
            lock (_gate) stale = _stale.OrderBy(k => k.Key.Peer, StringComparer.Ordinal).ThenBy(k => k.Key.Skill, StringComparer.Ordinal)
                .Select(k => new HiveStalePair(k.Key.Peer, k.Key.Skill, k.Value.ReportId)).ToList();
            return new HiveDemandReport(list, urgent) { Stale = stale };
        }

        // ---------------------------------------------------------------- coordinator

        private ulong _term;
        private ulong _planSeq;
        private bool _termReady;
        private long _termStarted;
        // Partial view (HiveSnapshot.PartialView): when each member was first online this term, and whether this term's grace ran out
        // with members unseen (reported once per term).
        private readonly Dictionary<string, long> _onlineSince = new(StringComparer.Ordinal);
        private bool _partialViewExpiredRaised;

        /// <summary>
        /// Raised once per term when <see cref="HiveNodeOptions.PartialViewGrace"/> ran out with registry members still unseen: from
        /// now on shares may grow without them. The argument lists them (device public keys, lowercase hex).
        /// </summary>
        public event Action<IReadOnlyList<string>>? PartialViewExpired;
        private long _nextPlan;
        private bool _planDirty;
        private readonly Dictionary<string, HiveAdvert> _adverts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (HiveDemandReport Report, long At)> _reports = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Peer, string Skill), long> _unusable = new();
        private readonly Dictionary<(string Peer, string Skill, HiveDirectiveKind Kind), (byte[] Id, long SentAt, long Budget, IReadOnlyList<string>? MayEvict)> _pending = new();
        // (peer, skill) pairs whose Load was refused though the plan had named models to drop for it: a request came to one of them after the
        // advert the plan was made from. Those models count as in use until the peer's next advert, so the place is kept for the skill and the
        // Load is sent again once they are idle. After RoomRefusals in a row the pair is unusable for RetryAfter, like any other refusal.
        private readonly Dictionary<(string Peer, string Skill), (int Times, bool Waiting, IReadOnlyList<string> Models)> _roomRefused = new();
        private const int RoomRefusals = 3;
        // (peer, skill) pairs whose pending Load the peer has acknowledged receiving (a Progress ack). A placed pair with a pending Load
        // NOT in this set is left out of the broadcast placement until it is.
        private readonly HashSet<(string Peer, string Skill)> _loadReceived = new();
        // (peer, skill) pairs whose Load the peer acknowledged Ready: the skill is assigned there. Planned as resident (with whether the
        // peer's advert has listed its models since), so a host that does not advertise a model it serves (SpawnGen's measured
        // residency skips a 1000-byte test model) is not sent the same Load every plan and stays routable (Lore's bisect, 2026-12-01: 0.2.6
        // withheld it forever). Dropped on a stale report of the pair, when an advert that HAD listed its models no longer does (a real
        // unload), when the pair leaves the plan, and on a new term.
        private readonly Dictionary<(string Peer, string Skill), bool> _assigned = new();
        // (peer, skill) pairs a router reported stale, with when: planned as NOT resident on that peer (whatever its last advert says,
        // since the advert may predate the refusal) until the peer acknowledges a Load of that skill, or RetryAfter passes.
        private readonly Dictionary<(string Peer, string Skill), (long At, bool Resolved, ulong ReportId)> _staleReported = new();
        // Set when a Load is acknowledged: the next tick re-broadcasts the placement so routers see the peer at once.
        private bool _broadcastDirty;
        private IReadOnlyDictionary<string, IReadOnlyList<string>> _currentPlacement = new Dictionary<string, IReadOnlyList<string>>();
        // The current plan's seconds per request per placed pair (HivePlan.SecondsPerRequest), broadcast with the placement.
        private IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? _currentSeconds;
        // The current plan's seconds until ready per placed pair (HivePlan.ReadySeconds); broadcast through ReadyNow.
        private IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? _currentReady;

        // Called under _gate: the plan's ready seconds with 0 for every pair whose Load the peer has acknowledged Ready since the plan.
        private Dictionary<string, IReadOnlyDictionary<string, double>>? ReadyNow(IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? planned)
        {
            if (planned == null) return null;
            var map = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
            foreach (var (skill, peers) in planned)
                map[skill] = peers.ToDictionary(p => p.Key, p => _assigned.ContainsKey((p.Key, skill)) ? 0 : p.Value, StringComparer.Ordinal);
            return map;
        }
        private IReadOnlyDictionary<string, IReadOnlyList<string>> _retiring = new Dictionary<string, IReadOnlyList<string>>();
        // Skills that were given another's place (HivePlan.MadeRoom), and when they were last asked for (HiveNodeOptions.KeepPlaceLoads).
        private readonly Dictionary<(string Peer, string Skill), (HiveSkill Skill, long Asked)> _madeRoom = new();

        /// <summary>The coordinator's last plan (null on a member that has not planned in its current term).</summary>
        public HivePlan? LastPlan { get; private set; }

        private void OnAdvert(string from, HiveAdvert a)
        {
            lock (_gate)
            {
                if (!_coordinator.IsCoordinator) return;
                _adverts[from] = a;
                foreach (var k in _roomRefused.Keys.Where(k => k.Peer == from).ToList()) _roomRefused[k] = _roomRefused[k] with { Waiting = false };
                _planDirty = true;
            }
        }

        private void OnDemand(string from, HiveDemandReport d)
        {
            lock (_gate)
            {
                if (!_coordinator.IsCoordinator) return;
                _reports[from] = (d, Now);
                if (d.Urgent) _planDirty = true;
                foreach (var p in d.Stale)
                {
                    // New, or a NEW report (another id) of a pair already known, even one since resolved: (re-)open it (Data, 2026-12-01:
                    // the (3b) refusal of a pair (3a) had reported a second earlier was skipped, and its old echo cleared the new mark).
                    // A report without an id (0.2.7) is only taken when the pair is unknown, as in 0.2.7.
                    var known = _staleReported.TryGetValue((p.PeerId, p.SkillKey), out var had);
                    if (!known || (p.ReportId != 0 && p.ReportId != had.ReportId))
                    {
                        _staleReported[(p.PeerId, p.SkillKey)] = (Now, false, p.ReportId);
                        _assigned.Remove((p.PeerId, p.SkillKey)); // the peer refused it: not assigned there after all
                        _planDirty = true;
                    }
                }
            }
        }

        private void OnAck(string from, HiveDirectiveAck a)
        {
            lock (_gate)
            {
                if (!_coordinator.IsCoordinator) return;
                if (a.Status == HiveAckStatus.Progress)
                {
                    // Any word from the peer about a pending Load means it has the directive: it may be routed to now.
                    foreach (var (k, v) in _pending)
                        if (k.Peer == from && k.Kind == HiveDirectiveKind.Load && v.Id.AsSpan().SequenceEqual(a.DirectiveId) && _loadReceived.Add((k.Peer, k.Skill)))
                            _broadcastDirty = true;
                    return;
                }
                foreach (var (k, v) in _pending.ToList())
                {
                    if (k.Peer != from || !v.Id.AsSpan().SequenceEqual(a.DirectiveId)) continue;
                    _pending.Remove(k);
                    if (k.Kind == HiveDirectiveKind.Load)
                    {
                        _loadReceived.Remove((k.Peer, k.Skill));
                        if (a.Status == HiveAckStatus.Ready) _assigned[(k.Peer, k.Skill)] = false;
                        else _assigned.Remove((k.Peer, k.Skill));
                        // Loaded again: planned as resident from now on, but still echoed (StaleSeen) until it expires, so a router
                        // that has not seen the echo yet clears its mark.
                        if (a.Status == HiveAckStatus.Ready && _staleReported.TryGetValue((k.Peer, k.Skill), out var sr)) _staleReported[(k.Peer, k.Skill)] = sr with { Resolved = true };
                    }
                    var refusals = _roomRefused.TryGetValue((from, k.Skill), out var rr) ? rr.Times + 1 : 1;
                    if (k.Kind == HiveDirectiveKind.Load) _roomRefused.Remove((from, k.Skill));
                    // Refused because the models to drop are in use: until 0.3.17 this made the pair unusable too, so the place was given back
                    // and another device dropped its model for the skill, though this one was free a moment later.
                    if (a.Status == HiveAckStatus.Refused && k.Kind == HiveDirectiveKind.Load && v.MayEvict is { Count: > 0 } && refusals < RoomRefusals)
                        _roomRefused[(from, k.Skill)] = (refusals, true, v.MayEvict);
                    // Failed, Refused, or a status from a newer peer this member does not know: do not use that pair for a while.
                    else if (a.Status != HiveAckStatus.Ready) _unusable[(from, k.Skill)] = Now + (long)_o.RetryAfter.TotalMilliseconds;
                    // An applied SetBudget changes the host's budget now; its next advert may arrive after the next plan, which would
                    // otherwise see the old budget and send the same SetBudget again.
                    else if (k.Kind == HiveDirectiveKind.SetBudget && _adverts.TryGetValue(from, out var adv)) _adverts[from] = adv with { BudgetBytes = v.Budget };
                    _planDirty = true;
                }
            }
        }

        private async Task CoordinatorTickAsync(long now)
        {
            var term = _coordinator.Term;
            List<string> online = OnlinePeers();
            if (term != _term)
            {
                // A new term: plan from fresh adverts only (the predecessor's view is not trusted), keeping the last broadcast placement
                // for stability, and ask every member for an advert now.
                lock (_gate)
                {
                    _term = term; _planSeq = 0; _termReady = false; _termStarted = now;
                    _onlineSince.Clear(); _partialViewExpiredRaised = false;
                    _adverts.Clear(); _pending.Clear(); _loadReceived.Clear(); _staleReported.Clear(); _assigned.Clear(); _roomRefused.Clear(); _broadcastDirty = false;
                    _currentPlacement = _placement?.Placement ?? new Dictionary<string, IReadOnlyList<string>>();
                    _currentSeconds = _placement?.SecondsPerRequest;
                    _currentReady = _placement?.ReadySeconds;
                    _retiring = new Dictionary<string, IReadOnlyList<string>>();
                    _madeRoom.Clear();
                    LastPlan = null;
                }
                var req = HiveWire.EncodeAdvertRequest(term);
                foreach (var p in online) await SendToAsync(p, HiveWireTypes.AdvertRequest, req);
                return;
            }
            bool plan;
            lock (_gate)
            {
                foreach (var p in online) _onlineSince.TryAdd(p, now);
                if (!_termReady)
                {
                    // Data's finding E: plan once every member online has answered this term's request, or on the timeout, so a slow peer is
                    // not planned as empty and then evicted. (Until 0.3.11 half of them was enough, and it was.)
                    bool Answered(string p) => p == _formerCoordinator || (p == SelfId && _host == null) || (_adverts.TryGetValue(p, out var a) && a.Term == term);
                    if (!online.All(Answered) && now - _termStarted < (long)_o.AdvertWait.TotalMilliseconds) return;
                    _termReady = true;
                    _planDirty = true;
                }
                if (Volatile.Read(ref _planDirtyRemote)) { _planDirty = true; Volatile.Write(ref _planDirtyRemote, false); }
                plan = _planDirty || now >= _nextPlan;
            }
            if (plan) await PlanAsync(now, term, online);
            else await BroadcastRoutableAsync(term, online);
        }

        // Called under _gate. The placement routers may use: a peer placed for a skill is left out while its Load for that skill has been
        // sent but not acknowledged at all (it would answer a request "not assigned"); it is added once the peer acknowledges receipt.
        private Dictionary<string, IReadOnlyList<string>> Routable(IReadOnlyDictionary<string, IReadOnlyList<string>> placement)
        {
            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var (skill, peers) in placement)
            {
                var ready = peers.Where(p => !_pending.ContainsKey((p, skill, HiveDirectiveKind.Load)) || _loadReceived.Contains((p, skill)) || _assigned.ContainsKey((p, skill))).ToList();
                if (ready.Count > 0) result[skill] = ready;
            }
            return result;
        }

        // Called under _gate: the stale reports the current plan accounts for, echoed in each placement.
        private List<HiveStalePair> StaleSeen() => _staleReported.OrderBy(k => k.Key.Peer, StringComparer.Ordinal).ThenBy(k => k.Key.Skill, StringComparer.Ordinal)
            .Select(k => new HiveStalePair(k.Key.Peer, k.Key.Skill, k.Value.ReportId)).ToList();

        // Re-broadcasts the current plan's routable placement (a newer plan sequence) after a Load was acknowledged.
        private async Task BroadcastRoutableAsync(ulong term, List<string> online)
        {
            byte[] bytes;
            lock (_gate)
            {
                if (!_broadcastDirty) return;
                _broadcastDirty = false;
                _planSeq++;
                bytes = HiveWire.Encode(new HivePlacementMessage(term, _planSeq, Routable(_currentPlacement)) { StaleSeen = StaleSeen(), SecondsPerRequest = _currentSeconds, ReadySeconds = ReadyNow(_currentReady) });
            }
            foreach (var p in online) await SendToAsync(p, HiveWireTypes.Placement, bytes);
        }

        private async Task PlanAsync(long now, ulong term, List<string> online)
        {
            HivePlan result;
            List<(string Peer, HiveDirectiveMessage Msg)> sends = new();
            HivePlacementMessage placement;
            lock (_gate)
            {
                _planDirty = false;
                _nextPlan = now + (long)_o.PlanInterval.TotalMilliseconds;
                foreach (var k in _unusable.Where(u => u.Value <= now).Select(u => u.Key).ToList()) _unusable.Remove(k);
                foreach (var k in _pending.Where(p => now - p.Value.SentAt > (long)_o.DirectiveResendAfter.TotalMilliseconds).Select(p => p.Key).ToList()) _pending.Remove(k);
                foreach (var k in _roomRefused.Keys.Where(k => !online.Contains(k.Peer)).ToList()) _roomRefused.Remove(k);
                var cutoff = now - (long)_o.DemandWindow.TotalMilliseconds;
                foreach (var k in _reports.Where(r => r.Value.At < cutoff || !online.Contains(r.Key)).Select(r => r.Key).ToList()) _reports.Remove(k);

                foreach (var k in _staleReported.Where(s => now - s.Value.At > (long)_o.RetryAfter.TotalMilliseconds || !online.Contains(s.Key.Peer)).Select(s => s.Key).ToList()) _staleReported.Remove(k);
                var modelsOf = _reports.Values.SelectMany(r => r.Report.Skills).GroupBy(d => d.Skill.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().Skill.Models.Select(m => m.Key).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
                var skillOf = _reports.Values.SelectMany(r => r.Report.Skills).GroupBy(d => d.Skill.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().Skill, StringComparer.Ordinal);
                var peers = new List<HivePeerState>();
                foreach (var id in online)
                {
                    if (!_adverts.TryGetValue(id, out var a)) continue; // no advert yet: not planned on
                    var resident = a.Resident;
                    var staleModels = _staleReported.Where(s => s.Key.Peer == id && !s.Value.Resolved).Select(s => s.Key).SelectMany(k => modelsOf.TryGetValue(k.Skill, out var ms) ? ms : new HashSet<string> { k.Skill }).ToHashSet(StringComparer.Ordinal);
                    if (staleModels.Count > 0) resident = resident.Where(r => !staleModels.Contains(r.Key)).ToList();
                    var inUse = _roomRefused.Where(r => r.Key.Peer == id && r.Value.Waiting).SelectMany(r => r.Value.Models).ToHashSet(StringComparer.Ordinal);
                    if (inUse.Count > 0) resident = resident.Select(r => inUse.Contains(r.Key) && r.Leases == 0 ? r with { Leases = 1 } : r).ToList();
                    foreach (var pair in _assigned.Keys.Where(k => k.Peer == id).ToList())
                    {
                        if (!skillOf.TryGetValue(pair.Skill, out var sk)) continue; // no demand for it now: the plan may retire it
                        var listed = sk.Models.All(m => a.Resident.Any(r => r.Key == m.Key));
                        if (listed) { _assigned[pair] = true; continue; }
                        if (_assigned[pair]) { _assigned.Remove(pair); continue; } // listed before, gone now: unloaded
                        // Assigned (acked Ready) but never advertised: plan it as resident, so it is not re-loaded every plan.
                        var r2 = resident.ToList();
                        foreach (var m in sk.Models) if (!r2.Any(r => r.Key == m.Key)) r2.Add(new HiveResidentModel(m.Key, m.Bytes, HiveModelState.Ready));
                        resident = r2;
                    }
                    peers.Add(new HivePeerState(id, a.Backend, a.BudgetBytes, resident, a.Cached, a.QueueDepth, a.MeasuredSecondsPerRequest, a.SpeedFactor, a.PluggedIn,
                        a.DeviceId, a.DeviceTotalBytes, a.Features?.Contains(SetBudgetFeature) == true));
                    foreach (var f in a.FailedSkills) _unusable[(id, f)] = Math.Max(_unusable.GetValueOrDefault((id, f)), now + (long)_o.RetryAfter.TotalMilliseconds);
                }
                // Demand: every router's report summed per skill.
                var demand = _reports.Values.SelectMany(r => r.Report.Skills).GroupBy(d => d.Skill.Key, StringComparer.Ordinal)
                    .Select(g => new HiveSkillDemand(g.First().Skill, g.Sum(d => d.RequestsPerSecond), g.Max(d => d.ExpectedSecondsPerRequest))).ToList();
                // Partial view: a registry member is unseen this term when it has not advertised and has not been online long enough to
                // be a requester-only member. This node itself is seen once it advertised, or at once when it hosts nothing.
                var unseen = new List<string>();
                if (_coordinator.Registry is { } registry)
                    foreach (var m in registry.Members)
                    {
                        if (!registry.HasRole(m.DevicePublicKey, SwarmRole.Worker)) continue;
                        var id = Id(m.DevicePublicKey);
                        if (_adverts.ContainsKey(id)) continue;
                        if (id == SelfId ? _host == null
                            : _onlineSince.TryGetValue(id, out var since) && now - since >= (long)_o.RequesterOnlyAfter.TotalMilliseconds) continue;
                        unseen.Add(id);
                    }
                unseen.Sort(StringComparer.Ordinal);
                var partial = unseen.Count > 0 && now - _termStarted < (long)_o.PartialViewGrace.TotalMilliseconds;
                if (unseen.Count > 0 && !partial && !_partialViewExpiredRaised)
                {
                    _partialViewExpiredRaised = true;
                    var missing = unseen.ToArray();
                    _ = Task.Run(() => { try { PartialViewExpired?.Invoke(missing); } catch { } });
                }
                foreach (var (pair, m) in _madeRoom.ToList())
                {
                    if (demand.Any(d => d.Skill.Key == pair.Skill)) _madeRoom[pair] = (m.Skill, now);
                    else if (!online.Contains(pair.Peer) || now - m.Asked > 1000 * _o.KeepPlaceLoads * _o.Planner.LoadSecondsPerGB * m.Skill.Models.Sum(x => x.Bytes) / 1e9) _madeRoom.Remove(pair);
                }
                var snapshot = new HiveSnapshot(peers, demand, _currentPlacement, _retiring, _unusable.Keys.Select(k => (k.Peer, k.Skill)).ToList(), partial, unseen)
                    { Held = _madeRoom.Select(p => (p.Key.Peer, p.Value.Skill)).ToList(), Presumed = Presumed(now, online, demand) };
                result = HivePlanner.Plan(snapshot, _o.Planner);
                _planSeq++;
                var skills = demand.ToDictionary(d => d.Skill.Key, d => d.Skill, StringComparer.Ordinal);
                foreach (var d in result.Directives)
                {
                    var key = (d.PeerId, d.SkillKey, d.Kind);
                    if (_pending.ContainsKey(key)) continue; // already sent and not answered: wait
                    var id = Guid.NewGuid().ToByteArray();
                    var loadSkill = d.Kind == HiveDirectiveKind.Load && skills.TryGetValue(d.SkillKey, out var s) ? s : null;
                    _pending[key] = (id, now, d.BudgetBytes, d.MayEvict);
                    sends.Add((d.PeerId, new HiveDirectiveMessage(term, _planSeq, id, d.Kind, d.SkillKey, d.Models, loadSkill, d.MayEvict, d.BudgetBytes)));
                }
                _currentPlacement = result.Placement;
                _currentSeconds = result.SecondsPerRequest;
                _currentReady = result.ReadySeconds;
                _retiring = result.Retiring;
                foreach (var (peer, skill) in result.MadeRoom) _madeRoom[(peer, skill.Key)] = (skill, now);
                foreach (var k in _assigned.Keys.Where(k => !(result.Placement.TryGetValue(k.Skill, out var ps) && ps.Contains(k.Peer, StringComparer.Ordinal))).ToList()) _assigned.Remove(k);
                LastPlan = result;
                _broadcastDirty = false;
                placement = new HivePlacementMessage(term, _planSeq, Routable(result.Placement)) { StaleSeen = StaleSeen(), SecondsPerRequest = result.SecondsPerRequest, ReadySeconds = ReadyNow(result.ReadySeconds) };
            }
            foreach (var (peer, msg) in sends) await SendToAsync(peer, HiveWireTypes.Directive, HiveWire.Encode(msg));
            var bytes = HiveWire.Encode(placement);
            foreach (var p in online) await SendToAsync(p, HiveWireTypes.Placement, bytes);
            Planned?.Invoke(result);
        }

        // Called under _gate: the pairs of the last placement a plan may not judge yet (HiveSnapshot.Presumed). A member is waited for as long as
        // one without an advert may still turn out to have a host (RequesterOnlyAfter); one that left is not online, and not waited for.
        private List<(string PeerId, string SkillKey)> Presumed(long now, List<string> online, List<HiveSkillDemand> demand)
        {
            var awaited = online.Where(p => p != _formerCoordinator && now - _onlineSince.GetValueOrDefault(p, now) < (long)_o.RequesterOnlyAfter.TotalMilliseconds).ToList();
            var demandOpen = awaited.Any(p => !_reports.TryGetValue(p, out var r) || r.At < _termStarted);
            var asked = demand.Select(d => d.Skill.Key).ToHashSet(StringComparer.Ordinal);
            return _currentPlacement.SelectMany(p => p.Value.Select(id => (PeerId: id, SkillKey: p.Key)))
                .Where(p => _adverts.ContainsKey(p.PeerId) ? demandOpen && !asked.Contains(p.SkillKey) && online.Contains(p.PeerId) : awaited.Contains(p.PeerId)).ToList();
        }

        /// <summary>Diagnostics for tests: what this node believes.</summary>
        internal string DebugState()
        {
            lock (_gate)
            {
                string Short(string id) => id.Length > 8 ? id[..8] : id;
                return $"[{Short(SelfId)} coordinator={_coordinator.IsCoordinator} leaseTerm={_coordinator.Term} lease={(CoordinatorId is string c ? Short(c) : "none")} " +
                    $"hiveTerm={_term} ready={_termReady} sessions={string.Join(",", _sessions.Where(p => !p.Value.Closed.IsCompleted).Select(p => Short(p.Key)))} " +
                    $"adverts={string.Join(",", _adverts.Select(a => $"{Short(a.Key)}@t{a.Value.Term}"))} reports={string.Join(",", _reports.Select(r => $"{Short(r.Key)}:{r.Value.Report.Skills.Count}"))} " +
                    $"demandLocal={string.Join(",", _demand.Select(d => $"{d.Key}:{d.Value.Picks.Count}"))} pending={_pending.Count} unusable={_unusable.Count} " +
                    $"lastPlan={(LastPlan == null ? "none" : string.Join(";", LastPlan.Placement.Select(e => $"{e.Key}={string.Join(",", e.Value.Select(Short))}")) + $" dirs={LastPlan.Directives.Count}")} " +
                    $"placement={(_placement == null ? "none" : $"t{_placement.Term}/{_placement.PlanSeq} " + string.Join(";", _placement.Placement.Select(e => $"{e.Key}={string.Join(",", e.Value.Select(Short))}")))}]";
            }
        }

        /// <summary>Stops the node's loop.</summary>
        public void Dispose()
        {
            _stop.Cancel();
        }
    }
}
