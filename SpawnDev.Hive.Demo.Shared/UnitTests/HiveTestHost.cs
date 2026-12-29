using SpawnDev.Hive.Planning;
using SpawnDev.Hive.Wire;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>The host refused a request for a skill it does not have loaded (SpawnDev.AI's 409 model_not_assigned).</summary>
    public sealed class HiveNotServedException(string skillKey) : Exception($"skill '{skillKey}' is not loaded here");

    /// <summary>
    /// A real but non-ML <see cref="IHiveSkillHost"/> for the M2 gate, modelled on SpawnDev.AI's host as Data described it (PLAN-Hive, M2
    /// design, findings A-C): ONE serving gate per peer across all its skills; models in use hold leases and are never evicted; a request
    /// for a skill that is not loaded is refused; a Load with mayEvict OMITTED may drop idle LRU models itself (and reports them), a Load
    /// with a list may drop only those and otherwise refuses with what it would need. It records the most memory it ever held, so the
    /// gate can assert no budget was exceeded.
    /// </summary>
    public sealed class HiveTestHost : IHiveSkillHost
    {
        private sealed class Model { public long Bytes; public HiveModelState State; public int Leases; public long LastUsed; public bool Pinned; }

        private readonly object _gate = new();
        private readonly Dictionary<string, Model> _resident = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _skillModels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _measured = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _serve = new(1, 1); // one decode gate per peer (Data's finding B)
        private int _queue;
        private readonly TimeSpan _loadTime;

        /// <summary>Creates the host.</summary>
        /// <summary>The SpeedFactor this host advertises (1.0 by default).</summary>
        public double SpeedFactor { get; set; } = 1.0;

        public HiveTestHost(string backend, long budgetBytes, IEnumerable<string> cached, TimeSpan loadTime)
        {
            Backend = backend; BudgetBytes = budgetBytes; Cached = cached.ToList(); _loadTime = loadTime;
        }

        /// <summary>The backend string.</summary>
        public string Backend { get; }
        /// <summary>The budget (changed by SetBudget).</summary>
        public long BudgetBytes { get; private set; }
        /// <summary>The device this host shares (finding F), or null.</summary>
        public string? DeviceId { get; init; }
        /// <summary>The shared device's whole memory (0 = not shared).</summary>
        public long DeviceTotalBytes { get; init; }
        /// <summary>Whether this host applies SetBudget.</summary>
        public bool SupportsSetBudget { get; init; }
        /// <summary>What <see cref="CanServeLocally"/> answers (tests).</summary>
        public bool ServesLocally { get; set; }

        /// <summary>Whether this host would serve the skill for its own requests although unplaced here.</summary>
        public bool CanServeLocally(HiveSkill skill) => ServesLocally;

        /// <summary>Budgets applied by SetBudget, in order.</summary>
        public List<long> BudgetsSet { get; } = new();

        /// <summary>Applies a share of the device as this host's budget (only when <see cref="SupportsSetBudget"/>).</summary>
        public Task<HiveHostResult> SetBudgetAsync(long budgetBytes)
        {
            if (!SupportsSetBudget) return Task.FromResult(new HiveHostResult(HiveAckStatus.Refused, "this host does not apply budgets"));
            lock (_gate) { BudgetBytes = budgetBytes; BudgetsSet.Add(budgetBytes); }
            Changed?.Invoke();
            return Task.FromResult(new HiveHostResult(HiveAckStatus.Ready));
        }
        /// <summary>Models on "disk".</summary>
        public List<string> Cached { get; }
        /// <summary>The most bytes ever resident at once.</summary>
        public long MaxUsedBytes { get; private set; }
        /// <summary>Models this host dropped itself (mayEvict omitted) or as allowed.</summary>
        public List<string> Evictions { get; } = new();
        /// <summary>Requests served, by skill.</summary>
        public Dictionary<string, int> Served { get; } = new(StringComparer.Ordinal);
        /// <summary>Loads carried out, by skill.</summary>
        public List<string> Loads { get; } = new();
        /// <summary>Loads refused for want of room, by skill.</summary>
        public List<string> Refusals { get; } = new();
        /// <summary>Called when a Load arrives, before it is looked at (tests: what happens just before it).</summary>
        public Action<HiveTestHost, string>? LoadArrives { get; set; }

        /// <summary>A request that uses the model for <paramref name="time"/>, beginning now.</summary>
        public void Use(string modelKey, TimeSpan time)
        {
            Model m;
            lock (_gate) { m = _resident[modelKey]; m.Leases++; }
            Changed?.Invoke();
            _ = Task.Run(async () =>
            {
                await Task.Delay(time);
                lock (_gate) { m.Leases--; m.LastUsed = Environment.TickCount64; }
                Changed?.Invoke();
            });
        }

        /// <inheritdoc/>
        public event Action? Changed;

        private long Used => _resident.Values.Sum(m => m.Bytes);
        private void Note() { MaxUsedBytes = Math.Max(MaxUsedBytes, Used); }

        private HiveHostState? _frozen;

        /// <summary>Freezes what this host reports (its adverts keep showing the current state) until <see cref="Unfreeze"/>.</summary>
        public async Task FreezeStateAsync() { _frozen = null; _frozen = await GetStateAsync(); }

        /// <summary>Reports the live state again.</summary>
        public void Unfreeze() { _frozen = null; Changed?.Invoke(); }

        /// <summary>
        /// When true, this host never lists its resident models in its state (as SpawnGen's measured residency does for a tiny model),
        /// though it loads and serves them.
        /// </summary>
        public bool HideResident { get; set; }

        /// <summary>How long this host takes to say what it holds: a device that is busy with something else.</summary>
        public TimeSpan StateDelay { get; set; }

        /// <summary>Drops a model without telling anyone (no Changed): "unloaded behind the coordinator's back".</summary>
        public void UnloadSilently(string modelKey) { lock (_gate) _resident.Remove(modelKey); }

        /// <inheritdoc/>
        public async Task<HiveHostState> GetStateAsync()
        {
            if (StateDelay > TimeSpan.Zero) await Task.Delay(StateDelay);
            if (_frozen is HiveHostState frozen) return frozen;
            lock (_gate)
                return new HiveHostState(Backend, BudgetBytes,
                    _resident.Where(_ => !HideResident).Select(p => new HiveResidentModel(p.Key, p.Value.Bytes, p.Value.State, p.Value.Pinned, p.Value.Leases, p.Value.LastUsed)).ToList(),
                    Cached.ToList(), _queue, new Dictionary<string, double>(_measured), SpeedFactor, true, Array.Empty<string>(),
                    DeviceId, DeviceTotalBytes, -1, SupportsSetBudget);
        }

        /// <inheritdoc/>
        public async Task<HiveHostResult> LoadAsync(HiveSkill skill, IReadOnlyList<string> models, IReadOnlyList<string>? mayEvict, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            List<string> added;
            LoadArrives?.Invoke(this, skill.Key);
            lock (_gate)
            {
                _skillModels[skill.Key] = skill.Models.Select(m => m.Key).ToArray();
                var missing = skill.Models.Where(m => !_resident.ContainsKey(m.Key)).DistinctBy(m => m.Key).ToList();
                var need = missing.Sum(m => m.Bytes) - (BudgetBytes - Used);
                if (need > 0)
                {
                    var idle = _resident.Where(p => p.Value.State == HiveModelState.Ready && p.Value.Leases == 0 && !p.Value.Pinned)
                        .OrderBy(p => p.Value.LastUsed).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
                    var allowed = mayEvict == null ? idle : idle.Where(p => mayEvict.Contains(p.Key)).ToList();
                    var drop = new List<string>();
                    foreach (var p in allowed) { if (need <= 0) break; drop.Add(p.Key); need -= p.Value.Bytes; }
                    if (need > 0)
                    {
                        // Would have to drop more than allowed: name what it would need (the rest of the idle ones), drop nothing.
                        var needs = idle.Where(p => !drop.Contains(p.Key)).Select(p => p.Key).ToList();
                        Refusals.Add(skill.Key);
                        return new HiveHostResult(HiveAckStatus.Refused, "over budget", needs);
                    }
                    foreach (var k in drop) { _resident.Remove(k); Evictions.Add(k); }
                }
                foreach (var m in missing) _resident[m.Key] = new Model { Bytes = m.Bytes, State = HiveModelState.Loading };
                added = missing.Select(m => m.Key).ToList();
                Loads.Add(skill.Key);
                Note();
            }
            Changed?.Invoke();
            progress?.Report(0.5);
            await Task.Delay(_loadTime, cancellationToken);
            lock (_gate) foreach (var k in added) if (_resident.TryGetValue(k, out var m)) m.State = HiveModelState.Ready;
            Changed?.Invoke();
            return new HiveHostResult(HiveAckStatus.Ready);
        }

        /// <inheritdoc/>
        public Task<HiveHostResult> UnloadAsync(string skillKey, IReadOnlyList<string> models)
        {
            lock (_gate)
            {
                foreach (var k in models)
                    if (_resident.TryGetValue(k, out var m) && m.Leases == 0 && m.State == HiveModelState.Ready && !m.Pinned) _resident.Remove(k);
            }
            Changed?.Invoke();
            return Task.FromResult(new HiveHostResult(HiveAckStatus.Ready));
        }

        /// <summary>
        /// Serves one request. A skill that is not assigned here (never loaded, or a model since dropped) is refused, like SpawnDev.AI's 409
        /// model_not_assigned; a skill still LOADING is assigned, so the request waits for the load (a placement names a peer as soon as its
        /// Load is sent). Then it waits its turn at the peer's single gate, holding leases.
        /// </summary>
        public async Task ServeAsync(string skillKey, TimeSpan work)
        {
            string[] keys;
            var waitUntil = Environment.TickCount64 + 30_000;
            while (true)
            {
                lock (_gate)
                {
                    if (!_skillModels.TryGetValue(skillKey, out keys!) || !keys.All(k => _resident.ContainsKey(k))) throw new HiveNotServedException(skillKey);
                    if (keys.All(k => _resident[k].State == HiveModelState.Ready))
                    {
                        foreach (var k in keys) _resident[k].Leases++;
                        _queue++;
                        break;
                    }
                }
                if (Environment.TickCount64 > waitUntil) throw new HiveNotServedException(skillKey);
                await Task.Delay(20);
            }
            Changed?.Invoke();
            try
            {
                await _serve.WaitAsync();
                try { await Task.Delay(work); }
                finally { _serve.Release(); }
            }
            finally
            {
                lock (_gate)
                {
                    foreach (var k in keys) if (_resident.TryGetValue(k, out var m)) { m.Leases--; m.LastUsed = Environment.TickCount64; }
                    _queue--;
                    Served[skillKey] = Served.GetValueOrDefault(skillKey) + 1;
                    var secs = work.TotalSeconds;
                    _measured[skillKey] = _measured.TryGetValue(skillKey, out var old) ? old * 0.7 + secs * 0.3 : secs;
                }
                Changed?.Invoke();
            }
        }
    }
}
