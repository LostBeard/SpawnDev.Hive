using SpawnDev.Hive.Membership;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Pairing;
using SpawnDev.Swarm.Registry;
using SpawnDev.UnitTesting;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>
    /// Two owners change the hive while they are apart (Worf, 2026-12-25, five devices in BrainSpawn), with everything an app uses: a real pairing,
    /// members that stop and start again from what they kept, and meetings through the tracker.
    /// </summary>
    public abstract partial class HiveTestBase
    {
        /// <summary>A device as an app runs it: it keeps what the member gives it, and starts from that.</summary>
        private sealed class KeptDevice : IAsyncDisposable
        {
            private readonly HiveTestBase _test;
            private readonly List<RegistryFork> _told = new();
            private HiveMembership _kept;
            private volatile bool _removed;

            public KeptDevice(HiveTestBase test, string name, HiveMembership membership) { _test = test; Name = name; _kept = membership; }

            public string Name { get; }
            public SwarmKey Key => _kept.DeviceKey;
            public HiveMember? Member { get; private set; }
            public bool Removed => _removed;
            public RegistryFork[] Told { get { lock (_told) return _told.ToArray(); } }

            public async Task StartAsync()
            {
                HiveMembership from; lock (_told) from = _kept;
                Member = await HiveMember.StartAsync(_test.Crypto, from, null, new HiveMemberOptions
                {
                    ConfigureSocket = _test.TrackerSocketOptions,
                    KeepRegistry = w => { lock (_told) _kept = _kept with { Registry = w }; return Task.CompletedTask; },
                    KeepTrustState = t => { lock (_told) _kept = _kept with { TrustState = t }; return Task.CompletedTask; },
                    OnMember = m =>
                    {
                        m.RegistryForked += f => { lock (_told) _told.Add(f); };
                        m.RemovedFromHive += () => _removed = true;
                    },
                });
            }

            /// <summary>Stops it once it has kept what it holds: what it starts from next time comes from the two callbacks and nowhere else.</summary>
            public async Task StopAsync()
            {
                await UntilAsync(m =>
                {
                    lock (_told) return _kept.Registry.AsSpan().SequenceEqual(m.Registry!.ToWire()) && _kept.TrustState.AsSpan().SequenceEqual(m.ExportTrustState());
                }, "keeping its registry and trust state", 10);
                await Member!.DisposeAsync();
                Member = null;
            }

            /// <summary>Signs the next registry with only these members, as an owner's app does.</summary>
            public async Task<byte[]> SignAsync(Func<SwarmMember, bool> stays)
            {
                var now = Member!.Registry!;
                var next = (await SwarmRegistry.CreateSignedAsync(Key, now.HiveId, now.Seq + 1, now.Members.Where(stays).ToArray(), now.Owners, now.Revocations)).ToWire();
                var decision = await Member.AcceptRegistryAsync(next);
                Expect(decision == RegistryDecision.Accepted, $"{Name}: its own change was answered with {decision}");
                return next;
            }

            /// <summary>Lets a new device in through the tracker.</summary>
            public async Task<KeptDevice> LetInAsync(string name)
            {
                HiveMembership mine; lock (_told) mine = _kept;
                var list = await (mine with { Registry = Member!.Registry!.ToWire(), TrustState = Member.ExportTrustState() }).VerifierAsync(_test.Crypto);
                var host = new PairingHost(_test.Crypto, Key, list);
                var invite = host.CreateInvite(TimeSpan.FromSeconds(60), _test.TrackerUrl, SwarmRole.Coordinator);
                var key = await SwarmKey.GenerateAsync(_test.Crypto);
                var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var listen = host.ListenAsync(invite, async p => p.ShortCode == await code.Task, configureSocket: _test.TrackerSocketOptions);
                var (joined, verifier) = await PairingGuest.JoinViaTrackerAsync(_test.Crypto, invite, key, name, c => code.TrySetResult(c), configureSocket: _test.TrackerSocketOptions, timeout: TimeSpan.FromSeconds(60));
                Expect(joined.Succeeded && verifier?.Current != null, $"{name}: pairing ended with {joined.Outcome} ({joined.Detail})");
                var listened = await listen;
                Expect(listened.Succeeded, $"{Name}: letting {name} in ended with {listened.Outcome} ({listened.Detail})");
                var decision = await Member.AcceptRegistryAsync(list.Current!.ToWire());
                Expect(decision == RegistryDecision.Accepted, $"{Name}: the registry with {name} was answered with {decision}");
                return new KeptDevice(_test, name, new HiveMembership(key, verifier!.PinnedRoot, verifier.HiveId, verifier.Current!.ToWire(), _test.TrackerUrl) { TrustState = verifier.ExportTrustState() });
            }

            public async Task UntilAsync(Func<HiveMember, bool> done, string what, int seconds = 30)
            {
                var by = DateTime.UtcNow.AddSeconds(seconds);
                while (!done(Member!))
                {
                    if (DateTime.UtcNow > by) throw new Exception($"{Name}: {what} did not happen within {seconds} s (registry {Member!.Registry?.Seq} with {string.Join(", ", Member.Registry?.Members.Select(m => m.Label) ?? [])}; {Member.Sessions} sessions; told {Told.Length} times)");
                    await Task.Delay(50);
                }
            }

            public ValueTask DisposeAsync() => Member?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        /// <summary>
        /// The PC (the root) removes the tablet while the laptop, a co-owner, removes the phone and lets a watch in: the laptop's line is longer and stands.
        /// Whoever the PC meets first when it is back, it is told once that its change was dropped and since when, makes it again, and then all hold the
        /// same registry without the tablet and the phone, which learn that they are out.
        /// </summary>
        private async Task TwoOwnersApartAsync(bool newcomerFirst)
        {
            var root = await SwarmKey.GenerateAsync(Crypto);
            var hiveId = await SwarmKey.HiveIdAsync(Crypto, root.PublicKey);
            var names = new[] { "PC", "laptop", "tablet", "phone" };
            var keys = new[] { root, await SwarmKey.GenerateAsync(Crypto), await SwarmKey.GenerateAsync(Crypto), await SwarmKey.GenerateAsync(Crypto) };
            var first = (await SwarmRegistry.CreateSignedAsync(root, hiveId, 1, names.Select((n, i) => new SwarmMember(keys[i].PublicKey, SwarmRole.Coordinator, 10, n, 1)).ToArray(),
                new[] { new SwarmOwner(root.PublicKey, "PC", 1), new SwarmOwner(keys[1].PublicKey, "laptop", 1) }, Array.Empty<SwarmRevocation>())).ToWire();
            KeptDevice Device(int i) => new(this, names[i], new HiveMembership(keys[i], root.PublicKey, hiveId, first, TrackerUrl));
            static bool Lists(HiveMember m, params string[] labels) => m.Registry!.Members.Select(x => x.Label).Order(StringComparer.Ordinal).SequenceEqual(labels.Order(StringComparer.Ordinal));

            await using var pc = Device(0);
            await using var laptop = Device(1);
            await using var tablet = Device(2);
            await using var phone = Device(3);

            await pc.StartAsync();
            var dropped = await pc.SignAsync(m => m.Label != "tablet");
            await pc.StopAsync();
            await laptop.StartAsync();
            await laptop.SignAsync(m => m.Label != "phone");
            await using var watch = await laptop.LetInAsync("watch");
            var stands = laptop.Member!.Registry!.ToWire();

            if (newcomerFirst)
            {
                await laptop.StopAsync();
                await watch.StartAsync();
                await pc.StartAsync();
                await pc.UntilAsync(m => m.Sessions > 0 && m.Registry!.ToWire().AsSpan().SequenceEqual(stands), "taking the registry that stands from the watch");
                Expect(pc.Told.Length == 0, "the PC was told of a dropped change by the watch, which cannot know of one");
                await laptop.StartAsync();
            }
            else await pc.StartAsync();
            await pc.UntilAsync(_ => pc.Told.Length > 0, "being told that its change was dropped");
            if (!newcomerFirst) await watch.StartAsync();

            var fork = pc.Told[0];
            Expect(fork.WasCurrent && fork.LastCommonSeq == 1 && fork.Dropped.ToWire().AsSpan().SequenceEqual(dropped) && fork.Kept.ToWire().AsSpan().SequenceEqual(stands),
                $"the PC was told that {fork.Dropped.Seq} was dropped for {fork.Kept.Seq}, the last common one is {fork.LastCommonSeq?.ToString() ?? "unknown"}, was current: {fork.WasCurrent}; expected its own 2 for the laptop's 3, last common 1, was current");
            Expect(Lists(pc.Member!, "PC", "laptop", "tablet", "watch"), "the PC does not hold the laptop's list");

            var again = await pc.SignAsync(m => m.Label != "tablet");
            foreach (var device in new[] { pc, laptop, watch })
                await device.UntilAsync(m => m.Registry!.ToWire().AsSpan().SequenceEqual(again) && m.Sessions == 2 && Lists(m, "PC", "laptop", "watch"), "holding the registry with both changes, connected to the other two");
            Expect(pc.Told.Length == 1, $"the PC was told {pc.Told.Length} times, expected once");
            foreach (var device in new[] { laptop, watch }) Expect(!device.Told.Any(f => f.WasCurrent), $"the {device.Name} was told that a change of its own line was dropped");

            foreach (var device in new[] { tablet, phone }) await device.StartAsync();
            foreach (var device in new[] { tablet, phone }) await device.UntilAsync(_ => device.Removed, "learning that it was removed");
        }

        /// <summary>The PC meets the watch first, which knows only the registry it was let in with, and the laptop a moment later.</summary>
        [TestMethod(Timeout = 120_000)]
        public Task Members_TwoOwnersApart_NewcomerMetFirst() => TwoOwnersApartAsync(newcomerFirst: true);

        /// <summary>The PC meets the laptop first, which knows both lines' common past.</summary>
        [TestMethod(Timeout = 120_000)]
        public Task Members_TwoOwnersApart_OtherOwnerMetFirst() => TwoOwnersApartAsync(newcomerFirst: false);
    }
}
