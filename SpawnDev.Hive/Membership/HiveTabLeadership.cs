using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.Hive.Membership
{
    /// <summary>
    /// Browser only: which tab of this origin holds the device's hive membership. Browser workers cannot hold WebRTC, so ONE tab is the
    /// Swarm member: every tab asks for the Web Lock <see cref="LockName"/>; the tab holding it is the leader (it keeps the lock until it
    /// closes, hands over, or is disposed; then the next waiting tab gets it). The other tabs do not reach the hive through it (no relay:
    /// PLAN-Hive, Lore + Data). "Move it here" (<see cref="AskToLead"/>): a waiting tab posts a word on the BroadcastChannel of the same
    /// name; the leader awaits <see cref="Releasing"/> (stop the membership there), releases the lock and queues for it again, so the
    /// asking tab, already waiting, takes it. Lifted from SpawnGen's HiveLeadership (Lore, 769538a), with the lock name a parameter.
    /// </summary>
    public sealed class HiveTabLeadership : IAsyncDisposable
    {
        private const string TakeMessage = "take";
        private readonly SpawnJSRuntime _js;
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private BroadcastChannel? _channel;
        private bool _started, _disposed, _handingOver;

        /// <summary>Creates the leadership for <paramref name="lockName"/> (one per app, e.g. "spawngen-hive").</summary>
        public HiveTabLeadership(string lockName, SpawnJSRuntime? js = null)
        {
            if (string.IsNullOrWhiteSpace(lockName)) throw new ArgumentException("A lock name is required.", nameof(lockName));
            LockName = lockName;
            _js = js ?? SpawnJSRuntime.Instance;
        }

        /// <summary>The Web Lock and BroadcastChannel name.</summary>
        public string LockName { get; }

        /// <summary>True while this tab holds the lock.</summary>
        public bool IsLeader { get; private set; }

        /// <summary>Raised when this tab becomes, or stops being, the leader.</summary>
        public event Action? Changed;

        /// <summary>Awaited before this tab hands the lock to another: stop the membership here first.</summary>
        public event Func<Task>? Releasing;

        /// <summary>Asks for the lock (once). Returns at once; <see cref="Changed"/> fires when this tab becomes the leader.</summary>
        public void Start()
        {
            if (_started) return;
            _started = true;
            _channel = new BroadcastChannel(LockName);
            _channel.OnMessage += OnMessage;
            RequestLock();
        }

        private void RequestLock()
        {
            using var navigator = _js.Get<Navigator>("navigator");
            using var locks = navigator.Locks;
            _ = locks.Request(LockName, async () =>
            {
                _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                IsLeader = true;
                Changed?.Invoke();
                await _release.Task; // held until this tab goes away, hands over, or is disposed
                IsLeader = false;
                Changed?.Invoke();
                // queued again behind the tab that asked (it was already waiting), so this tab can lead again later
                if (_handingOver && !_disposed) { _handingOver = false; _ = Task.Run(RequestLock); }
            });
        }

        /// <summary>"Move it here": asks the leading tab to hand the membership to this one (does nothing in the leader).</summary>
        public void AskToLead()
        {
            if (!IsLeader) _channel?.PostMessage(TakeMessage);
        }

        private void OnMessage(MessageEvent e)
        {
            using (e)
            {
                if (IsLeader && !_handingOver && e.GetData<string>() == TakeMessage) _ = HandOverAsync();
            }
        }

        private async Task HandOverAsync()
        {
            _handingOver = true;
            try { if (Releasing is { } releasing) await releasing(); }
            catch (Exception ex) { Console.WriteLine("[hive] stopping before the handover: " + ex.Message); }
            _release.TrySetResult();
        }

        /// <summary>Releases the lock (if held) and closes the channel. Safe to call more than once.</summary>
        public ValueTask DisposeAsync()
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            _release.TrySetResult();
            var channel = _channel;
            _channel = null;
            if (channel is not null) { channel.OnMessage -= OnMessage; channel.Close(); channel.Dispose(); }
            return ValueTask.CompletedTask;
        }
    }
}
