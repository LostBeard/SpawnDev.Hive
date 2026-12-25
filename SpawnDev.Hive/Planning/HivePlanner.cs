namespace SpawnDev.Hive.Planning
{
    /// <summary>
    /// The placement planner (PLAN-Hive, M2 design): a pure, deterministic function from what the coordinator knows (online peers,
    /// their adverts and telemetry, demand, the last placement) to the next placement and the directives that get there. Same input,
    /// same output, whatever order the peers arrive in. Only the member holding the Swarm lease runs it.
    /// </summary>
    public static class HivePlanner
    {
        private const double MinIdleShare = 0.05;

        /// <summary>Plans the next placement.</summary>
        public static HivePlan Plan(HiveSnapshot snapshot, HivePlannerOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            var o = options ?? new HivePlannerOptions();
            var work = snapshot.Peers.GroupBy(p => p.PeerId, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(p => p.PeerId, StringComparer.Ordinal).Select(p => new PeerWork(p)).ToList();
            var byId = work.ToDictionary(w => w.Peer.PeerId, StringComparer.Ordinal);
            AssignDeviceShares(work);
            if (snapshot.PartialView) CapSharesForPartialView(work);
            var unusable = new HashSet<(string, string)>(snapshot.Unusable ?? Array.Empty<(string, string)>());
            var current = snapshot.CurrentPlacement ?? new Dictionary<string, IReadOnlyList<string>>();
            var catalog = new Dictionary<string, HiveSkillDemand>(StringComparer.Ordinal);
            foreach (var d in snapshot.Demand) catalog.TryAdd(d.Skill.Key, d);

            // Skills with demand, busiest first (rule 2); the skill key breaks ties.
            var demand = catalog.Values.Where(d => d.RequestsPerSecond > 0)
                .OrderByDescending(d => d.RequestsPerSecond).ThenBy(d => d.Skill.Key, StringComparer.Ordinal).ToList();
            var placement = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var want = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var d in demand)
            {
                placement[d.Skill.Key] = new List<string>();
                var eligible = work.Count(w => Eligible(w, d.Skill) && !unusable.Contains((w.Peer.PeerId, d.Skill.Key)));
                want[d.Skill.Key] = Math.Min(Want(d, o), eligible);
            }
            var loads = new List<HiveDirective>();

            // What a new coordinator does not know yet stays as it is: neither unloaded nor evicted, and the skill counts as served there.
            foreach (var (id, key) in snapshot.Presumed ?? Array.Empty<(string, string)>())
            {
                if (!placement.TryGetValue(key, out var ids)) placement[key] = ids = new List<string>();
                if (ids.Contains(id)) continue;
                ids.Add(id);
                if (byId.TryGetValue(id, out var w)) w.Needed.UnionWith(catalog.TryGetValue(key, out var d) ? d.Skill.Models.Select(m => m.Key) : new[] { key });
            }

            // Pass 1, stability (rule 5): a peer already placed for a skill keeps it while the skill's models are still resident
            // there, unless it is more than MoveFactor slower than the best alternative. Kept models are reserved first, so a later
            // skill's eviction can never take them.
            foreach (var d in demand)
            {
                var key = d.Skill.Key;
                if (!current.TryGetValue(key, out var was)) continue;
                var kept = was.Where(id => byId.TryGetValue(id, out var w) && Eligible(w, d.Skill) && !unusable.Contains((id, key)) && w.HasAll(d.Skill))
                    .Distinct(StringComparer.Ordinal).Select(id => byId[id])
                    .OrderBy(w => Ect(w, d, o)).ThenBy(w => w.Peer.PeerId, StringComparer.Ordinal).ToList();
                foreach (var w in kept)
                {
                    if (placement[key].Count >= want[key]) break;
                    if (placement[key].Contains(w.Peer.PeerId)) continue;
                    var best = BestCandidate(work, d, o, unusable, exclude: was);
                    if (best != null && Ect(w, d, o) > o.MoveFactor * Ect(best, d, o)) continue; // much slower: let pass 2 move it
                    Reserve(w, d, want[key]);
                    placement[key].Add(w.Peer.PeerId);
                }
            }

            // Pass 2, replicas (rules 3 and 4): one more peer for a skill, best estimated completion time first. False: nowhere it fits.
            bool PlaceOne(HiveSkillDemand d)
            {
                var key = d.Skill.Key;
                var w = BestCandidate(work, d, o, unusable, exclude: placement[key]);
                // Nowhere fits within the device shares: a host on a shared device that applies SetBudget may take the device's
                // unclaimed memory (its share grows to hold the load; the others split the rest). Before this, a skill needing more
                // than an equal part of a shared device's free memory was never placed, though the device had room (SpawnDev.AI
                // M2 dry run 2026-11-30: qwen3 2566 MB vs a 2564 MB share, 5129 MB free).
                var grow = false;
                // Never with a partial view: a member not yet seen may share the device (see HiveSnapshot.PartialView).
                if (w == null && !snapshot.PartialView) { w = BestCandidate(work, d, o, unusable, exclude: placement[key], grow: true); grow = w != null; }
                if (w == null) return false;
                PlaceAt(w, d, grow);
                return true;
            }
            void PlaceAt(PeerWork w, HiveSkillDemand d, bool grow)
            {
                var (missing, mayEvict) = Admit(w, d.Skill, grow);
                Reserve(w, d, want[d.Skill.Key]);
                placement[d.Skill.Key].Add(w.Peer.PeerId);
                if (missing.Count > 0) loads.Add(new HiveDirective(w.Peer.PeerId, HiveDirectiveKind.Load, d.Skill.Key, missing, mayEvict.Count > 0 ? mayEvict : null));
            }

            // Rule 5's limit (with Data, 2026-12-25): a skill keeps its peers, but only its first one is safe from a skill that is asked for and
            // has none. A further copy makes a skill faster, no copy makes it fail. Chosen: a peer that has the models on disk, then one that
            // can change at once, then one that is changing already, then the copies with the least demand per peer.
            var madeRoom = new List<(string PeerId, HiveSkill Skill)>();
            void MakeRoom(HiveSkillDemand d)
            {
                double PerPeer(HiveSkillDemand x) => x.RequestsPerSecond / placement[x.Skill.Key].Count;
                var options = new List<(PeerWork Peer, List<HiveSkillDemand> Go, bool Now, bool Grow)>();
                foreach (var w in work)
                {
                    if (w.WaitsFor != null || !Eligible(w, d.Skill) || unusable.Contains((w.Peer.PeerId, d.Skill.Key))) continue;
                    var here = demand.Where(x => placement[x.Skill.Key].Contains(w.Peer.PeerId)).ToList();
                    var spare = here.Where(x => placement[x.Skill.Key].Count > 1).OrderBy(PerPeer).ThenBy(x => x.Skill.Key, StringComparer.Ordinal).ToList();
                    foreach (var grow in new[] { false, true })
                    {
                        if (grow && (!w.CanGrow || snapshot.PartialView)) continue;
                        if (Yields(w, d.Skill, here, spare, grow) is not var (go, now)) continue;
                        options.Add((w, go, now, grow));
                        break;
                    }
                }
                if (options.Count == 0) return; // only first copies everywhere: the hive is full
                var (peer, gone, atOnce, growing) = options
                    .OrderBy(x => d.Skill.Models.All(m => x.Peer.Resident.ContainsKey(m.Key) || x.Peer.Cached.Contains(m.Key)) ? 0 : 1)
                    .ThenBy(x => x.Now ? 0 : 1).ThenBy(x => x.Go.Count == 0 ? 0 : 1).ThenBy(x => x.Go.Sum(PerPeer))
                    .ThenBy(x => Ect(x.Peer, d, o)).ThenBy(x => x.Peer.Peer.PeerId, StringComparer.Ordinal).First();
                foreach (var x in gone)
                {
                    placement[x.Skill.Key].Remove(peer.Peer.PeerId);
                    Release(peer, x, want[x.Skill.Key], demand.Where(y => placement[y.Skill.Key].Contains(peer.Peer.PeerId)).Select(y => y.Skill));
                }
                madeRoom.Add((peer.Peer.PeerId, d.Skill));
                // Models in use there: the peer finishes what it is answering, nothing else goes there meanwhile, and a later plan loads.
                if (atOnce) PlaceAt(peer, d, growing); else peer.WaitsFor = d.Skill.Key;
            }

            // The first peer of every skill comes before a second one of any: a skill without a peer serves nobody, and its requests fail
            // after PickTimeout. Until 0.3.11 each skill was filled up before the next: after a device was lost, a busy skill took the
            // last two free places and another had none until the demand went down (about 14 s in the M2 gate, 2026-12-25).
            foreach (var d in demand)
                if (placement[d.Skill.Key].Count == 0 && want[d.Skill.Key] > 0 && !PlaceOne(d)) MakeRoom(d);
            // What was given a place not long ago stays there: further copies do not take it back (HiveSnapshot.Held).
            var held = new HashSet<(string, string)>();
            foreach (var (id, skill) in snapshot.Held ?? Array.Empty<(string, HiveSkill)>())
            {
                if (!byId.TryGetValue(id, out var w) || !w.HasAll(skill)) continue;
                held.Add((skill.Key, id));
                foreach (var m in skill.Models) w.Needed.Add(m.Key);
            }
            foreach (var d in demand)
                while (placement[d.Skill.Key].Count < want[d.Skill.Key] && PlaceOne(d)) { }

            // Retiring: (skill, peer) pairs placed or retiring before but not placed now. Idle ones are unloaded now; busy ones stay
            // retiring (routers stop sending, a later plan unloads). Pinned models are left alone. Dead peers are dropped.
            var retiring = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var unloads = new List<HiveDirective>();
            var pairs = new SortedSet<(string Skill, string Peer)>(Comparer<(string, string)>.Create((a, b) =>
            {
                var c = string.CompareOrdinal(a.Item2, b.Item2);
                return c != 0 ? c : string.CompareOrdinal(a.Item1, b.Item1);
            }));
            foreach (var src in new[] { current, snapshot.Retiring ?? new Dictionary<string, IReadOnlyList<string>>() })
                foreach (var (skill, ids) in src)
                    foreach (var id in ids)
                        if (byId.ContainsKey(id) && !(placement.TryGetValue(skill, out var now) && now.Contains(id, StringComparer.Ordinal)))
                            pairs.Add((skill, id));
            foreach (var (skill, id) in pairs)
            {
                var w = byId[id];
                if (held.Contains((skill, id))) // nobody asks for it now, but its models stay a while: not forgotten, unloaded by a later plan
                {
                    (retiring.TryGetValue(skill, out var h) ? h : retiring[skill] = new List<string>()).Add(id);
                    continue;
                }
                var keys = catalog.TryGetValue(skill, out var d) ? d.Skill.Models.Select(m => m.Key) : new[] { skill };
                var models = keys.Distinct(StringComparer.Ordinal).Where(k => w.Resident.ContainsKey(k) && !w.Needed.Contains(k)).ToList();
                if (models.Count == 0) continue;
                if (models.Any(k => w.Resident[k].Leases > 0 || w.Resident[k].State == HiveModelState.Loading))
                {
                    (retiring.TryGetValue(skill, out var l) ? l : retiring[skill] = new List<string>()).Add(id);
                    continue;
                }
                var free = models.Where(k => !w.Resident[k].Pinned).OrderBy(k => k, StringComparer.Ordinal).ToList();
                if (free.Count == 0) continue;
                foreach (var k in free) w.Remove(k);
                unloads.Add(new HiveDirective(id, HiveDirectiveKind.Unload, skill, free, null));
            }

            if (!snapshot.PartialView) GrowDeviceShares(work);

            // Finding F: hosts on a shared device that can apply it get their share as their budget, when it moved enough.
            var budgets = new List<HiveDirective>();
            foreach (var w in work)
            {
                if (w.Share is not long share || !w.Peer.SupportsSetBudget) continue;
                if (Math.Abs(share - w.Peer.BudgetBytes) <= o.BudgetChangeThreshold * w.Peer.DeviceTotalBytes) continue;
                budgets.Add(new HiveDirective(w.Peer.PeerId, HiveDirectiveKind.SetBudget, "", Array.Empty<string>(), null, share));
            }

            // A shrink first, then the loads it makes room for (Data, 2026-12-01). While a host on a device has not applied a smaller
            // share (its advertised budget is still above it), a Load to ANOTHER host on that device could land first, and for that
            // moment the budgets in force would sum above the device. Such loads wait for a later plan, once the shrink is
            // acknowledged (the host re-advertises its new budget); that host is left out of the skill's placement until then, so
            // no router sends it requests before its Load.
            var shrinking = work.Where(w => w.Share is long s && w.Peer.SupportsSetBudget && w.DeviceGroup != null && s < w.Peer.BudgetBytes
                    && budgets.Any(b => b.PeerId == w.Peer.PeerId)).ToList();
            if (shrinking.Count > 0)
            {
                var deferred = loads.Where(l => byId.TryGetValue(l.PeerId, out var lw) && lw.DeviceGroup != null
                    && shrinking.Any(s => !ReferenceEquals(s, lw) && ReferenceEquals(s.DeviceGroup, lw.DeviceGroup))).ToList();
                foreach (var l in deferred)
                {
                    loads.Remove(l);
                    if (placement.TryGetValue(l.SkillKey, out var ids)) ids.Remove(l.PeerId);
                }
            }

            var placed = placement.Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value, StringComparer.Ordinal);
            // The service time each placed pair was planned with, for the routers (rule 3: they pick by it, and show it).
            var seconds = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
            var ready = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal);
            foreach (var (key, ids) in placed)
            {
                if (!catalog.TryGetValue(key, out var d)) continue;
                var perPeer = new Dictionary<string, double>(StringComparer.Ordinal);
                var readyPeer = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var id in ids)
                {
                    if (!byId.TryGetValue(id, out var w)) continue;
                    perPeer[id] = SecondsPerRequest(w, d);
                    // From the peer's advert (w.Peer), not the working state, which already counts this plan's own Loads as resident.
                    readyPeer[id] = ReadySeconds(w.Peer.Resident, w.Peer.Cached, d.Skill, o);
                }
                seconds[key] = perPeer;
                ready[key] = readyPeer;
            }
            return new HivePlan(
                placed,
                retiring.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value, StringComparer.Ordinal),
                budgets.Concat(unloads).Concat(loads).ToList(), snapshot.PartialView, snapshot.UnseenMembers ?? Array.Empty<string>())
            { SecondsPerRequest = seconds, ReadySeconds = ready, MadeRoom = madeRoom };
        }

        // A partial view (HiveSnapshot.PartialView): a share may shrink but never grow above what the host already advertises (its
        // budget in force), or what it holds when that is more. So a coordinator that has not seen every member yet cannot hand a
        // host memory that an unseen host on the same device may be using under its own budget.
        private static void CapSharesForPartialView(List<PeerWork> work)
        {
            foreach (var w in work)
            {
                if (w.Share is not long share) continue;
                var held = w.Resident.Values.Sum(r => r.Bytes);
                w.Share = Math.Min(share, Math.Max(w.Peer.BudgetBytes, held));
            }
        }

        // Finding F (Data): hosts sharing a DeviceId split the device. Each keeps what it holds now; the device's remaining memory is
        // split equally among them. If what they hold already exceeds the device, each share is just what it holds (nothing more fits).
        private static void AssignDeviceShares(List<PeerWork> work)
        {
            foreach (var group in work.Where(w => w.Peer.DeviceId != null && w.Peer.DeviceTotalBytes > 0).GroupBy(w => w.Peer.DeviceId!, StringComparer.Ordinal))
            {
                var hosts = group.OrderBy(w => w.Peer.PeerId, StringComparer.Ordinal).ToList();
                var total = hosts.Max(w => w.Peer.DeviceTotalBytes);
                var held = hosts.Select(w => w.Resident.Values.Sum(r => r.Bytes)).ToList();
                var free = Math.Max(0, total - held.Sum());
                for (int i = 0; i < hosts.Count; i++)
                {
                    hosts[i].Share = held[i] + free / hosts.Count + (i < free % hosts.Count ? 1 : 0);
                    hosts[i].DeviceGroup = hosts;
                    hosts[i].DeviceTotal = total;
                }
            }
        }

        // After placement: when a host's planned holdings outgrew its share (a grow placement), every host on the device gets what it
        // will hold plus an equal part of what is left: the same rule AssignDeviceShares applies once the load is resident, so the
        // shares do not swing back and forth while the load completes (Data, 2026-11-30: 2565 / 3847 MB on consecutive plans). When no
        // host outgrew its share, the shares stay as AssignDeviceShares set them, so ordinary plans are unchanged.
        private static void GrowDeviceShares(List<PeerWork> work)
        {
            foreach (var hosts in work.Where(w => w.DeviceGroup != null).Select(w => w.DeviceGroup!).Distinct())
            {
                var holds = hosts.Select(w => w.Resident.Values.Sum(r => r.Bytes)).ToList();
                if (!hosts.Where((w, i) => w.Share is long s && holds[i] > s).Any()) continue;
                var total = hosts[0].DeviceTotal;
                var rest = Math.Max(0, total - holds.Sum());
                for (int i = 0; i < hosts.Count; i++)
                    hosts[i].Share = holds[i] + rest / hosts.Count + (i < rest % hosts.Count ? 1 : 0);
            }
        }

        // Rule 2: enough peers to keep each at TargetUtilisation, at least one; at least two when hot; at most MaxReplicas.
        private static int Want(HiveSkillDemand d, HivePlannerOptions o)
        {
            var n = (int)Math.Ceiling(d.RequestsPerSecond * d.ExpectedSecondsPerRequest / o.TargetUtilisation);
            n = Math.Clamp(n, 1, Math.Max(1, o.MaxReplicas));
            if (d.RequestsPerSecond >= o.HotRequestsPerSecond) n = Math.Max(n, Math.Min(2, o.MaxReplicas));
            return n;
        }

        private static bool Eligible(PeerWork w, HiveSkill s) => s.RequiredBackend == null || string.Equals(s.RequiredBackend, w.Peer.Backend, StringComparison.Ordinal);

        private static double SecondsPerRequest(PeerWork w, HiveSkillDemand d)
        {
            if (w.Peer.MeasuredSecondsPerRequest?.TryGetValue(d.Skill.Key, out var s) == true && s > 0) return s;
            // No measurement of its own: a host on the SAME device (DeviceId) runs on the same hardware, so its measured time for this
            // skill is the better estimate. Without this an idle, unmeasured host on a loaded GPU looked MoveFactor faster than the
            // measured one beside it, and the planner moved a skill between two hosts of one card for nothing (Data's M2 on Hive 0.2.10
            // under load, 2026-12-01: qwen3 moved P2 -> P1 right after it was re-placed on P2).
            if (w.DeviceGroup != null)
            {
                var shared = w.DeviceGroup.Where(h => !ReferenceEquals(h, w))
                    .Select(h => h.Peer.MeasuredSecondsPerRequest?.TryGetValue(d.Skill.Key, out var hs) == true && hs > 0 ? hs : 0).DefaultIfEmpty(0).Max();
                if (shared > 0) return shared;
            }
            return d.ExpectedSecondsPerRequest / Math.Max(0.01, w.Peer.SpeedFactor);
        }

        /// <summary>
        /// Seconds until a peer holding <paramref name="resident"/> and <paramref name="cached"/> has <paramref name="skill"/>'s models in
        /// memory: 0 for a model resident and Ready, <see cref="HivePlannerOptions.LoadSecondsPerGB"/> for one on disk or still loading,
        /// <see cref="HivePlannerOptions.DownloadSecondsPerGB"/> for one it must download. The router's ready term (rule 3).
        /// </summary>
        public static double ReadySeconds(IReadOnlyList<HiveResidentModel> resident, IReadOnlyCollection<string> cached, HiveSkill skill, HivePlannerOptions o)
        {
            double s = 0;
            foreach (var m in skill.Models)
            {
                var r = resident.FirstOrDefault(x => x.Key == m.Key);
                if (r != null && r.State == HiveModelState.Ready) continue;
                s += m.Bytes / 1e9 * (r != null || cached.Contains(m.Key) ? o.LoadSecondsPerGB : o.DownloadSecondsPerGB);
            }
            return s;
        }

        // Estimated completion time of one more request (rule 3, Data's finding B): the WHOLE peer's queue, inflated by the share of
        // the peer this plan has already given to other skills, plus the time to get the skill's models in memory.
        private static double Ect(PeerWork w, HiveSkillDemand d, HivePlannerOptions o)
        {
            var service = SecondsPerRequest(w, d) * (w.Peer.QueueDepth + 1) / Math.Max(MinIdleShare, 1 - w.PlannedUtilisation);
            // Finding G: a Turns host keeps only what fits. If the Turns skills placed here plus this one need more than the budget,
            // the host will swap, so this skill's models are not counted as resident (they cost a load, or a download if not on disk).
            var swaps = d.Skill.FitMode == HiveFitMode.Turns
                && w.TurnsBytes.Keys.Union(d.Skill.Models.Select(m => m.Key), StringComparer.Ordinal)
                    .Sum(k => w.TurnsBytes.TryGetValue(k, out var b) ? b : d.Skill.Models.First(m => m.Key == k).Bytes) > w.Budget;
            double penalty = 0;
            foreach (var m in d.Skill.Models)
            {
                var resident = w.Resident.ContainsKey(m.Key);
                if (resident && !swaps) continue;
                penalty += m.Bytes / 1e9 * (resident || w.Cached.Contains(m.Key) ? o.LoadSecondsPerGB : o.DownloadSecondsPerGB);
            }
            return service + penalty;
        }

        // The best peer for one more replica: eligible, usable, not excluded, and the skill fits (rule 4). Lowest completion time,
        // then most free budget, then mains power, then the lower peer id.
        private static PeerWork? BestCandidate(List<PeerWork> work, HiveSkillDemand d, HivePlannerOptions o, HashSet<(string, string)> unusable, IEnumerable<string> exclude, bool grow = false)
        {
            var ex = new HashSet<string>(exclude, StringComparer.Ordinal);
            return work.Where(w => !ex.Contains(w.Peer.PeerId) && (w.WaitsFor == null || w.WaitsFor == d.Skill.Key) && Eligible(w, d.Skill) && !unusable.Contains((w.Peer.PeerId, d.Skill.Key)) && (!grow || w.CanGrow) && Fits(w, d.Skill, grow))
                .OrderBy(w => Ect(w, d, o)).ThenByDescending(w => w.FreeBytes).ThenByDescending(w => w.Peer.PluggedIn).ThenBy(w => w.Peer.PeerId, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        private static bool Fits(PeerWork w, HiveSkill s, bool grow = false)
        {
            if (s.Models.Count == 0) return true;
            if (s.FitMode is not (HiveFitMode.Sum or HiveFitMode.Turns)) return false; // a fit mode from a newer peer: not placeable here
            if (s.FitMode == HiveFitMode.Turns) return !grow && s.Models.Max(m => m.Bytes) <= w.Budget;
            var missing = s.Models.Where(m => !w.Resident.ContainsKey(m.Key)).DistinctBy(m => m.Key).Sum(m => m.Bytes);
            return missing <= w.Available(grow) + w.Evictable(s).Sum(r => r.Bytes);
        }

        // Which of the peer's further copies (spare, first the one to go first) have to go so that the skill fits, and whether it can be loaded at
        // once or something in use there has to end first. Null: it does not fit even then.
        private static (List<HiveSkillDemand> Go, bool Now)? Yields(PeerWork w, HiveSkill s, List<HiveSkillDemand> here, List<HiveSkillDemand> spare, bool grow)
        {
            if (s.FitMode != HiveFitMode.Sum) return null; // Turns skills take turns: they never wait for another to go
            var own = s.Models.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            var need = s.Models.Where(m => !w.Resident.ContainsKey(m.Key)).DistinctBy(m => m.Key).Sum(m => m.Bytes) - w.Available(grow);
            var (go, now) = (new List<HiveSkillDemand>(), true);
            void Take(IEnumerable<HiveResidentModel> models)
            {
                foreach (var r in models.Where(r => !r.Pinned && !own.Contains(r.Key)).OrderBy(r => InUse(r) ? 1 : 0).ThenBy(r => r.Key, StringComparer.Ordinal))
                {
                    if (need <= 0) return;
                    need -= r.Bytes;
                    if (InUse(r)) now = false;
                }
            }
            Take(w.Resident.Values.Where(r => !w.Needed.Contains(r.Key)));
            foreach (var x in spare)
            {
                if (need <= 0) break;
                var others = here.Where(y => y != x && !go.Contains(y)).SelectMany(y => y.Skill.Models).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
                var free = x.Skill.Models.Select(m => m.Key).Distinct(StringComparer.Ordinal).Where(k => w.Resident.ContainsKey(k) && !others.Contains(k)).Select(k => w.Resident[k]).ToList();
                if (free.All(r => r.Pinned || own.Contains(r.Key))) continue; // its going would free nothing
                go.Add(x);
                Take(free);
            }
            return need <= 0 ? (go, now) : null;
        }

        private static bool InUse(HiveResidentModel r) => r.Leases > 0 || r.State != HiveModelState.Ready;

        // Takes the skill's missing models onto the peer. For Sum, names the evictions (oldest idle first) only as far as needed.
        private static (List<string> Missing, List<string> MayEvict) Admit(PeerWork w, HiveSkill s, bool grow = false)
        {
            var missingModels = s.Models.Where(m => !w.Resident.ContainsKey(m.Key)).DistinctBy(m => m.Key).ToList();
            var mayEvict = new List<string>();
            if (s.FitMode == HiveFitMode.Sum)
            {
                var need = missingModels.Sum(m => m.Bytes) - w.Available(grow);
                foreach (var r in w.Evictable(s))
                {
                    if (need <= 0) break;
                    mayEvict.Add(r.Key);
                    need -= r.Bytes;
                }
                foreach (var k in mayEvict) w.Remove(k);
                foreach (var m in missingModels) w.Add(new HiveResidentModel(m.Key, m.Bytes, HiveModelState.Loading));
            }
            return (missingModels.Select(m => m.Key).ToList(), mayEvict);
        }

        private static void Reserve(PeerWork w, HiveSkillDemand d, int replicas)
        {
            foreach (var m in d.Skill.Models)
            {
                w.Needed.Add(m.Key);
                if (d.Skill.FitMode == HiveFitMode.Turns) w.TurnsBytes[m.Key] = m.Bytes;
            }
            w.PlannedUtilisation += d.RequestsPerSecond * SecondsPerRequest(w, d) / Math.Max(1, replicas);
        }

        // Undoes Reserve for a copy that gives way; what the skills staying on the peer need stays reserved.
        private static void Release(PeerWork w, HiveSkillDemand d, int replicas, IEnumerable<HiveSkill> staying)
        {
            var stay = staying.SelectMany(s => s.Models).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var m in d.Skill.Models)
            {
                if (stay.Contains(m.Key)) continue;
                w.Needed.Remove(m.Key);
                w.TurnsBytes.Remove(m.Key);
            }
            w.PlannedUtilisation = Math.Max(0, w.PlannedUtilisation - d.RequestsPerSecond * SecondsPerRequest(w, d) / Math.Max(1, replicas));
        }

        // The planner's working view of one peer: what is resident, what this plan needs there, and the load it has been given.
        private sealed class PeerWork
        {
            public HivePeerState Peer { get; }
            public Dictionary<string, HiveResidentModel> Resident { get; } = new(StringComparer.Ordinal);
            public HashSet<string> Cached { get; }
            public HashSet<string> Needed { get; } = new(StringComparer.Ordinal);
            public double PlannedUtilisation { get; set; }
            // The skill a copy gave way for here while models are still in use: nothing else is placed here in this plan.
            public string? WaitsFor { get; set; }
            // Finding F: this host's share of a shared device (null when it is its own device).
            public long? Share { get; set; }
            // The budget the plan works within: the share where the host applies SetBudget, min(advertised, share) where it cannot,
            // the advertised budget otherwise.
            public long Budget => Share is long s ? (Peer.SupportsSetBudget ? s : Math.Min(s, Peer.BudgetBytes)) : Peer.BudgetBytes;
            public long FreeBytes => Budget - Resident.Values.Sum(r => r.Bytes);
            // The hosts sharing this peer's device (finding F), and the device's total; null / 0 when it is its own device.
            public List<PeerWork>? DeviceGroup { get; set; }
            public long DeviceTotal { get; set; }
            // The device memory no host on it holds or has been planned to load.
            public long DeviceRest => DeviceGroup == null ? long.MaxValue : Math.Max(0, DeviceTotal - DeviceGroup.Sum(h => h.Resident.Values.Sum(r => r.Bytes)));
            // A host whose share can grow past an equal part: on a shared device and able to apply SetBudget.
            public bool CanGrow => DeviceGroup != null && Peer.SupportsSetBudget;
            // What a load may use here: the free part of the share (never more than the device has left once other hosts grew), or,
            // for a grow placement, all of the device's unclaimed memory.
            public long Available(bool grow) => grow ? DeviceRest : Math.Min(FreeBytes, DeviceRest);
            // Models of Turns skills this plan placed here, with their bytes (finding G).
            public Dictionary<string, long> TurnsBytes { get; } = new(StringComparer.Ordinal);

            public PeerWork(HivePeerState peer)
            {
                Peer = peer;
                foreach (var r in peer.Resident) Resident.TryAdd(r.Key, r);
                Cached = new HashSet<string>(peer.Cached, StringComparer.Ordinal);
            }

            public bool HasAll(HiveSkill s) => s.Models.All(m => Resident.ContainsKey(m.Key));
            public void Add(HiveResidentModel r) => Resident[r.Key] = r;
            public void Remove(string key) => Resident.Remove(key);

            // Models the planner may name for eviction to load the skill: ready, unpinned, no requests in flight, not needed by this plan
            // here, and not one of the skill's own; least recently used first.
            public IEnumerable<HiveResidentModel> Evictable(HiveSkill loading) => Resident.Values
                .Where(r => r.State == HiveModelState.Ready && !r.Pinned && r.Leases == 0 && !Needed.Contains(r.Key) && loading.Models.All(m => m.Key != r.Key))
                .OrderBy(r => r.LastUsedMs).ThenBy(r => r.Key, StringComparer.Ordinal);
        }
    }
}
