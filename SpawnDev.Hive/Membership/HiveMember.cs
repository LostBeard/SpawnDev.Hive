using SpawnDev.RTC;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Swarm.Coordination;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;

namespace SpawnDev.Hive.Membership
{
    /// <summary>
    /// What a device needs to be a hive member, wherever the app keeps it (a folder on desktop, browser storage): its key, the hive's
    /// pinned root and id, the owner-signed registry (wire bytes) and the tracker the members meet through. Swarm persists nothing
    /// itself. Lifted from SpawnGen (Lore, 769538a).
    /// </summary>
    public sealed record HiveMembership(SwarmKey DeviceKey, byte[] RootPublicKey, byte[] HiveId, byte[] Registry, string TrackerUrl)
    {
        /// <summary>
        /// The device's kept trust state (<see cref="HiveMemberOptions.KeepTrustState"/>, Swarm's <see cref="RegistryVerifier.ExportTrustState"/>),
        /// or null. When set, the verifier is restored from it, so the pin follows an owner takeover, superseded and refused keys stay
        /// refused, and an unresolved conflict stays unresolved. <see cref="RootPublicKey"/> stays the hive's original root.
        /// <para>Keep it from the pairing on (the verifier that <c>PairingGuest.JoinAsync</c> returns has it): a registry signed by a
        /// co-owner cannot be verified from the root alone, so without this a device that a co-owner let in does not start.</para>
        /// </summary>
        public byte[]? TrustState { get; init; }

        /// <summary>
        /// A verifier for this membership: restored from <see cref="TrustState"/> when there is one (then offered <see cref="Registry"/>,
        /// which may be newer), else pinned to <see cref="RootPublicKey"/> holding <see cref="Registry"/>. Throws when the registry does not verify.
        /// </summary>
        public async Task<RegistryVerifier> VerifierAsync(IPortableCrypto crypto)
        {
            if (TrustState is { Length: > 0 })
            {
                var restored = await RegistryVerifier.RestoreAsync(crypto, HiveId, TrustState, RootPublicKey); // the chain must start at the pinned original root
                // NotNewer when the trust state already holds it. The app may have kept a registry and been stopped before the trust state: then it is not
                // known whether this one, from whoever signed it, follows the one in there, so it is not handed in as signed here.
                if (Registry.Length > 0) await restored.AcceptAsync(Registry, Array.Empty<byte[]>());
                if (restored.Current == null) throw new InvalidOperationException("The trust state holds no verified registry.");
                return restored;
            }
            var v = new RegistryVerifier(crypto, HiveId, RootPublicKey);
            var decision = await v.AcceptAsync(Registry);
            if (decision == RegistryDecision.SignerNotAuthorized) throw new InvalidOperationException("The hive registry was refused: a co-owner signed it, and without the trust state (HiveMembership.TrustState) nothing here proves that co-owner.");
            if (decision != RegistryDecision.Accepted) throw new InvalidOperationException($"The hive registry was refused ({decision}).");
            return v;
        }
    }

    /// <summary>Options for <see cref="HiveMember.StartAsync"/>.</summary>
    public sealed class HiveMemberOptions
    {
        /// <summary>The coordinator lease; every member of a hive must use the same. Default the measured 6 s.</summary>
        public TimeSpan LeaseDuration { get; init; } = SwarmCoordinator.DefaultLeaseDuration;

        /// <summary>The Hive node's options, or null for the defaults.</summary>
        public HiveNodeOptions? Node { get; init; }

        /// <summary>
        /// Where the registry is kept for the next start (a folder, browser storage), or null. Called with the one in force after the member
        /// ADOPTS one, from any path (a handshake with a member that has it, or <see cref="HiveMember.AcceptRegistryAsync"/>); several
        /// in a row can end in one call with the last. Its sequence is higher than the last one's, or the same when two owners signed at once
        /// (<see cref="HiveMember.RegistryForked"/>), so write what you are given. Runs off the accepting path, one call at a time; a failure is reported through <see cref="HiveMember.KeepRegistryFailed"/> and never fails a session.
        /// </summary>
        public Func<byte[], Task>? KeepRegistry { get; init; }

        /// <summary>
        /// Where the device's trust state is kept for the next start (one blob with its own format byte; put it in
        /// <see cref="HiveMembership.TrustState"/> next time), or null. Called once at start and after every change: a registry, a
        /// root rotation (an owner takeover), a conflict or its resolution. Runs off the accepting path, one call at a time, always
        /// with the latest state; a failure is reported through <see cref="HiveMember.KeepTrustStateFailed"/>.
        /// </summary>
        public Func<byte[], Task>? KeepTrustState { get; init; }

        /// <summary>Called for each authenticated session before it starts, after Swarm and Hive attached (an app attaches its own types here).</summary>
        public Action<SwarmSession>? OnSession { get; init; }

        /// <summary>
        /// Called once with this member's <see cref="HiveNode"/> as soon as it exists: before it starts and before any session,
        /// so no directive can arrive first. For a host that observes the node, such as SpawnDev.AI's worker host announcing Loads
        /// to its SharedWorker (Data, 2026-12-02: a Load that came before the app's own Observe(member.Node) was not announced).
        /// </summary>
        public Action<HiveNode>? OnNode { get; init; }

        /// <summary>
        /// Called once with the member before it starts and before any session: subscribe to its events here. <see cref="HiveMember.RegistryForked"/>,
        /// <see cref="HiveMember.RotationConflicted"/> and <see cref="HiveMember.RemovedFromHive"/> are raised once, and the first session can open
        /// before <see cref="HiveMember.StartAsync"/> returns, so a handler added after it can miss them (Worf, 2026-12-25). Runs before the member
        /// joins the hive, so return quickly; when it throws, <see cref="HiveMember.StartAsync"/> fails with that exception.
        /// </summary>
        public Action<HiveMember>? OnMember { get; init; }

        /// <summary>
        /// The files this device gives to the others of its hive (<see cref="Files.HiveFiles.Offer"/>, which can also be set later). Null gives nothing.
        /// </summary>
        public Func<Files.HiveFileId, CancellationToken, Task<Files.HiveFileReader?>>? OfferFile { get; init; }

        /// <summary>Socket options for the tracker connection (e.g. pinning a self-hosted tracker's certificate), or null.</summary>
        public Action<System.Net.WebSockets.ClientWebSocketOptions>? ConfigureSocket { get; init; }

        /// <summary>The peer connections' configuration, or null for the defaults.</summary>
        public RTCPeerConnectionConfig? RtcConfig { get; init; }

        /// <summary>
        /// Use the tracker's TURN credentials (Swarm's <see cref="SwarmConnector.UseTrackerTurn"/>): asked on this member's own announce
        /// socket, kept fresh, and added to every new connection's ICE servers next to <see cref="RtcConfig"/>'s. A tracker that offers
        /// none calls <see cref="OnTurnWarning"/> and the member connects without TURN.
        /// </summary>
        public bool UseTrackerTurn { get; init; }

        /// <summary>
        /// Called when <see cref="UseTrackerTurn"/> is set but the tracker gave no TURN credentials. An option, not an event on the
        /// member: it happens while <see cref="HiveMember.StartAsync"/> runs, before the caller holds the member.
        /// </summary>
        public Action<string>? OnTurnWarning { get; init; }
    }

    /// <summary>
    /// A running hive membership: the device meets the others through the tracker (<see cref="SwarmConnector"/>), joins the
    /// coordination (<see cref="SwarmCoordinator"/>) and the planner and router (<see cref="HiveNode"/>, with this device's host, or none
    /// for a requester). Lifted from SpawnGen's HiveMember (Lore, 769538a), with the app's own attachments moved to
    /// <see cref="HiveMemberOptions.OnSession"/> and newer registries kept from every path.
    /// </summary>
    public sealed class HiveMember : IAsyncDisposable
    {
        private readonly SwarmConnector _connector;
        private readonly RegistryVerifier _verifier;
        private readonly Func<byte[], Task>? _keep;
        private readonly Func<byte[], Task>? _keepTrust;
        private readonly SemaphoreSlim _keepGate = new(1, 1);
        private readonly SemaphoreSlim _keepTrustGate = new(1, 1);
        private int _trustChanges; // counted up by every change
        private int _trustKept;    // the count at the last successful keep; guarded by _keepTrustGate
        private readonly AsyncLocal<bool> _inKeep = new();
        private readonly HashSet<SwarmSession> _sessions = new();
        private SwarmRegistry? _kept;

        private HiveMember(SwarmConnector connector, SwarmCoordinator coordinator, HiveNode node, RegistryVerifier verifier, Func<byte[], Task>? keep, Func<byte[], Task>? keepTrust, string deviceId)
        {
            _connector = connector; Coordinator = coordinator; Node = node; _verifier = verifier; _keep = keep; _keepTrust = keepTrust; DeviceId = deviceId;
            _kept = verifier.Current;
        }

        /// <summary>The coordination this member takes part in.</summary>
        public SwarmCoordinator Coordinator { get; }

        /// <summary>This member's Hive node (router, coordinator role, host agent).</summary>
        public HiveNode Node { get; }

        /// <summary>Gets files from the other devices, and gives them those that this one offers.</summary>
        public Files.HiveFiles Files { get; } = new();

        /// <summary>This device's id in the hive (its public key, lower-case hex).</summary>
        public string DeviceId { get; }

        /// <summary>The registry this member holds now.</summary>
        public SwarmRegistry? Registry => _verifier.Current;

        /// <summary>How many members this device has an open session with.</summary>
        public int Sessions { get { lock (_sessions) return _sessions.Count(s => !s.Closed.IsCompleted); } }

        /// <summary>
        /// Raised AFTER a session is added (it opened) or removed (it closed), with the open count then (the same value
        /// <see cref="Sessions"/> returns). <see cref="HiveMemberOptions.OnSession"/> runs before the session is added, so reading
        /// <see cref="Sessions"/> there still gives the old count; use this for "N connected" displays. Raised off any lock, on the
        /// thread that opened or closed the session.
        /// </summary>
        public event Action<int>? SessionsChanged;

        /// <summary>Raised when <see cref="HiveMemberOptions.KeepRegistry"/> throws (the registry is still adopted in memory).</summary>
        public event Action<Exception>? KeepRegistryFailed;

        /// <summary>Raised when <see cref="HiveMemberOptions.KeepTrustState"/> throws (the state is still held in memory).</summary>
        public event Action<Exception>? KeepTrustStateFailed;

        /// <summary>
        /// Raised when a peer the tracker introduced fails the handshake (its connection is closed). Failure
        /// <see cref="SpawnDev.Swarm.Handshake.HandshakeFailure.LocalVersionTooOld"/> means THIS device needs an update;
        /// <see cref="SpawnDev.Swarm.Handshake.HandshakeFailure.VersionTooOld"/> means the peer does (Lore: the Studio says so).
        /// </summary>
        public event Action<SpawnDev.Swarm.Handshake.SwarmHandshakeResult>? HandshakeFailed
        {
            add => _connector.OnHandshakeFailed += value;
            remove => _connector.OnHandshakeFailed -= value;
        }

        /// <summary>
        /// Raised when two owners changed the hive while they could not reach each other: one line of changes stands, the other was dropped. When
        /// <see cref="RegistryFork.WasCurrent"/> is true, every change this device's owner made above <see cref="RegistryFork.LastCommonSeq"/> is
        /// gone and has to be made again if it is still wanted. That number is null when it is not known: then ask the person. It can come some time after
        /// the registry it is about, also after a restart: the device that brought that one may not know what came before. Told once, so
        /// subscribe in <see cref="HiveMemberOptions.OnMember"/>.
        /// </summary>
        public event Action<RegistryFork>? RegistryForked
        {
            add => _verifier.RegistryForked += value;
            remove => _verifier.RegistryForked -= value;
        }

        /// <summary>
        /// Raised once when a registry this member adopts no longer lists THIS device (an owner removed or revoked it, learned
        /// over an open session within seconds with Swarm 0.3.2's registry push). Its sessions are closed; tell the person "this
        /// device was removed from the hive".
        /// </summary>
        public event Action? RemovedFromHive
        {
            add => _connector.RemovedFromHive += value;
            remove => _connector.RemovedFromHive -= value;
        }



        /// <summary>The root this member trusts now (it moves with an owner takeover).</summary>
        public byte[] PinnedRoot => _verifier.PinnedRoot;

        /// <summary>The unresolved owner-takeover conflict, or null. While set, the member accepts no registry or rotation.</summary>
        public RotationConflict? Conflict => _verifier.Conflict;

        /// <summary>
        /// Two valid takeovers out of the same root reached this member (a stolen root key, or two owners taking over at once). Show
        /// both contenders' <see cref="RootRotation.ComparisonCode"/>s and let the person choose (<see cref="ResolveConflictAsync"/>).
        /// </summary>
        public event Action<RotationConflict>? RotationConflicted
        {
            add => _verifier.RotationConflicted += value;
            remove => _verifier.RotationConflicted -= value;
        }

        /// <summary>A conflict was resolved on this member: the conflict and the chosen rotation.</summary>
        public event Action<RotationConflict, RootRotation>? ConflictResolved
        {
            add => _verifier.ConflictResolved += value;
            remove => _verifier.ConflictResolved -= value;
        }

        /// <summary>The root moved (an owner takeover, or a rotation by the root).</summary>
        public event Action<RootRotation>? RootRotated
        {
            add => _verifier.RootRotated += value;
            remove => _verifier.RootRotated -= value;
        }

        /// <summary>
        /// A root rotation handed to this member directly: the co-owner device applying its own takeover
        /// (<see cref="RootRotation.CreateTakeoverAsync"/>) before signing the next registry as root. Kept like any change.
        /// </summary>
        public Task<RegistryDecision> AcceptRootRotationAsync(byte[] rotation) => _verifier.AcceptRootRotationAsync(rotation);

        /// <summary>Settles the conflict on THIS member, only after the person chose (<see cref="RegistryVerifier.ResolveConflictAsync"/>).</summary>
        public Task ResolveConflictAsync(RootRotation chosen) => _verifier.ResolveConflictAsync(chosen);

        /// <summary>This member's trust state now (what <see cref="HiveMemberOptions.KeepTrustState"/> receives).</summary>
        public byte[] ExportTrustState() => _verifier.ExportTrustState();

        /// <summary>Starts a membership: verifies the registry, then joins the coordination, the Hive node and the tracker.</summary>
        public static async Task<HiveMember> StartAsync(IPortableCrypto crypto, HiveMembership membership, IHiveSkillHost? host, HiveMemberOptions? options = null)
        {
            var o = options ?? new HiveMemberOptions();
            var verifier = await membership.VerifierAsync(crypto);
            var coordinator = new SwarmCoordinator(crypto, membership.DeviceKey, verifier, o.LeaseDuration);
            var node = new HiveNode(coordinator, membership.DeviceKey.PublicKey, host, o.Node);
            o.OnNode?.Invoke(node);
            HiveMember? member = null;
            var connector = new SwarmConnector(crypto, membership.DeviceKey, verifier, membership.TrackerUrl, o.RtcConfig)
            {
                ConfigureSocket = o.ConfigureSocket,
                UseTrackerTurn = o.UseTrackerTurn,
                OnSession = session =>
                {
                    coordinator.Attach(session);
                    node.Attach(session);
                    member!.Files.Attach(session);
                    o.OnSession?.Invoke(session);
                    lock (member!._sessions) member._sessions.Add(session);
                    _ = session.Closed.ContinueWith(_ =>
                    {
                        lock (member._sessions) member._sessions.Remove(session);
                        member.SessionsChanged?.Invoke(member.Sessions);
                    }, TaskScheduler.Default);
                    session.Start();
                    member.SessionsChanged?.Invoke(member.Sessions);
                    return Task.CompletedTask;
                },
            };
            if (o.OnTurnWarning != null) connector.TurnWarning += o.OnTurnWarning;
            member = new HiveMember(connector, coordinator, node, verifier, o.KeepRegistry, o.KeepTrustState, Convert.ToHexString(membership.DeviceKey.PublicKey).ToLowerInvariant());
            member.Files.Offer = o.OfferFile;
            verifier.Accepted += member.OnRegistryAccepted;
            verifier.TrustStateChanged += member.OnTrustStateChanged;
            o.OnMember?.Invoke(member);
            member.OnTrustStateChanged(); // keep the starting state once (a membership kept before trust states existed gets one)
            coordinator.Start();
            node.Start();
            await connector.StartAsync();
            return member;
        }

        /// <summary>
        /// A newer registry handed to this member directly (the owner just paired a device): adopted when it verifies and is newer, and
        /// then kept (<see cref="HiveMemberOptions.KeepRegistry"/>) like one learned from another member.
        /// </summary>
        public Task<RegistryDecision> AcceptRegistryAsync(byte[] registry) => _verifier.AcceptAsync(registry);

        // RegistryVerifier.Accepted: runs on the accepting path (a handshake), so the keep runs elsewhere, one at a time, newest only.
        private void OnRegistryAccepted(SwarmRegistry registry)
        {
            if (_keep != null) _ = Task.Run(KeepRegistryAsync);
        }

        private async Task KeepRegistryAsync()
        {
            if (_keep == null) return;
            await _keepGate.WaitAsync();
            try
            {
                var now = _verifier.Current; // the latest, not the one this was raised for
                if (now == null || ReferenceEquals(now, _kept)) return;
                _inKeep.Value = true;
                await _keep(now.ToWire());
                _kept = now;
            }
            catch (Exception ex) { KeepRegistryFailed?.Invoke(ex); }
            finally { _keepGate.Release(); }
        }

        // RegistryVerifier.TrustStateChanged: like OnRegistryAccepted, off the accepting path and one at a time. Changes that arrive
        // while a keep runs collapse into one more keep, which exports the state as it is THEN (always the latest).
        private void OnTrustStateChanged()
        {
            Interlocked.Increment(ref _trustChanges);
            if (_keepTrust != null) _ = Task.Run(KeepTrustAsync);
        }

        private async Task KeepTrustAsync()
        {
            if (_keepTrust == null) return;
            await _keepTrustGate.WaitAsync();
            try
            {
                var changes = Volatile.Read(ref _trustChanges); // before the export: a change after it needs another keep
                if (changes == _trustKept) return;
                _inKeep.Value = true;
                await _keepTrust(_verifier.ExportTrustState());
                _trustKept = changes; // only now: what could not be kept is tried again with the next change, or at the end
            }
            catch (Exception ex) { KeepTrustStateFailed?.Invoke(ex); }
            finally { _keepTrustGate.Release(); }
        }

        /// <summary>
        /// Leaves the hive. Returns after the last registry and trust state were kept (<see cref="HiveMemberOptions.KeepRegistry"/>,
        /// <see cref="HiveMemberOptions.KeepTrustState"/>), so what changed just before, e.g. by <see cref="ResolveConflictAsync"/>, is
        /// there at the next start. Called from inside one of the two, it does not wait for them.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            Node.Dispose();
            Coordinator.Dispose();
            try { await _connector.DisposeAsync(); }
            finally
            {
                // After the sessions: until they are closed a peer can still bring a newer registry.
                _verifier.Accepted -= OnRegistryAccepted;
                _verifier.TrustStateChanged -= OnTrustStateChanged;
                var kept = Task.WhenAll(KeepRegistryAsync(), KeepTrustAsync());
                if (!_inKeep.Value) await kept; // from inside a keep this would wait for itself
            }
        }
    }
}
