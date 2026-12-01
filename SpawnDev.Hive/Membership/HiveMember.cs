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
        /// <summary>A verifier pinned to the hive's root, holding this registry; throws when the registry does not verify.</summary>
        public async Task<RegistryVerifier> VerifierAsync(IPortableCrypto crypto)
        {
            var v = new RegistryVerifier(crypto, HiveId, RootPublicKey);
            var decision = await v.AcceptAsync(Registry);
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
        /// Where a newer registry is kept for the next start (a folder, browser storage), or null. Called for every registry the member
        /// ADOPTS that is strictly newer than the last one kept, from any path (a handshake with a member that has it, or
        /// <see cref="HiveMember.AcceptRegistryAsync"/>), never for an equal or older one. Runs off the accepting path, one call at a
        /// time; a failure is reported through <see cref="HiveMember.KeepRegistryFailed"/> and never fails a session.
        /// </summary>
        public Func<byte[], Task>? KeepRegistry { get; init; }

        /// <summary>Called for each authenticated session before it starts, after Swarm and Hive attached (an app attaches its own types here).</summary>
        public Action<SwarmSession>? OnSession { get; init; }

        /// <summary>Socket options for the tracker connection (e.g. pinning a self-hosted tracker's certificate), or null.</summary>
        public Action<System.Net.WebSockets.ClientWebSocketOptions>? ConfigureSocket { get; init; }

        /// <summary>The peer connections' configuration, or null for the defaults.</summary>
        public RTCPeerConnectionConfig? RtcConfig { get; init; }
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
        private readonly SemaphoreSlim _keepGate = new(1, 1);
        private readonly HashSet<SwarmSession> _sessions = new();
        private ulong _keptSeq;

        private HiveMember(SwarmConnector connector, SwarmCoordinator coordinator, HiveNode node, RegistryVerifier verifier, Func<byte[], Task>? keep, string deviceId)
        {
            _connector = connector; Coordinator = coordinator; Node = node; _verifier = verifier; _keep = keep; DeviceId = deviceId;
            _keptSeq = verifier.Current?.Seq ?? 0;
        }

        /// <summary>The coordination this member takes part in.</summary>
        public SwarmCoordinator Coordinator { get; }

        /// <summary>This member's Hive node (router, coordinator role, host agent).</summary>
        public HiveNode Node { get; }

        /// <summary>This device's id in the hive (its public key, lower-case hex).</summary>
        public string DeviceId { get; }

        /// <summary>The registry this member holds now.</summary>
        public SwarmRegistry? Registry => _verifier.Current;

        /// <summary>How many members this device has an open session with.</summary>
        public int Sessions { get { lock (_sessions) return _sessions.Count(s => !s.Closed.IsCompleted); } }

        /// <summary>Raised when <see cref="HiveMemberOptions.KeepRegistry"/> throws (the registry is still adopted in memory).</summary>
        public event Action<Exception>? KeepRegistryFailed;

        /// <summary>Starts a membership: verifies the registry, then joins the coordination, the Hive node and the tracker.</summary>
        public static async Task<HiveMember> StartAsync(IPortableCrypto crypto, HiveMembership membership, IHiveSkillHost? host, HiveMemberOptions? options = null)
        {
            var o = options ?? new HiveMemberOptions();
            var verifier = await membership.VerifierAsync(crypto);
            var coordinator = new SwarmCoordinator(crypto, membership.DeviceKey, verifier, o.LeaseDuration);
            var node = new HiveNode(coordinator, membership.DeviceKey.PublicKey, host, o.Node);
            HiveMember? member = null;
            var connector = new SwarmConnector(crypto, membership.DeviceKey, verifier, membership.TrackerUrl, o.RtcConfig)
            {
                ConfigureSocket = o.ConfigureSocket,
                OnSession = session =>
                {
                    coordinator.Attach(session);
                    node.Attach(session);
                    o.OnSession?.Invoke(session);
                    lock (member!._sessions) member._sessions.Add(session);
                    _ = session.Closed.ContinueWith(_ => { lock (member._sessions) member._sessions.Remove(session); }, TaskScheduler.Default);
                    session.Start();
                    return Task.CompletedTask;
                },
            };
            member = new HiveMember(connector, coordinator, node, verifier, o.KeepRegistry, Convert.ToHexString(membership.DeviceKey.PublicKey).ToLowerInvariant());
            verifier.Accepted += member.OnRegistryAccepted;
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
            if (_keep == null) return;
            var wire = registry.ToWire();
            var seq = registry.Seq;
            _ = Task.Run(async () =>
            {
                await _keepGate.WaitAsync();
                try
                {
                    if (seq <= _keptSeq) return; // an equal or older one: a newer one was kept meanwhile
                    await _keep(wire);
                    _keptSeq = seq;
                }
                catch (Exception ex) { KeepRegistryFailed?.Invoke(ex); }
                finally { _keepGate.Release(); }
            });
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            _verifier.Accepted -= OnRegistryAccepted;
            Node.Dispose();
            Coordinator.Dispose();
            await _connector.DisposeAsync();
        }
    }
}
