# Changelog

## 0.3.21 (not released)

SpawnDev.Swarm 0.3.28 -> 0.3.29, with SpawnDev.RTC 2.5.32:

- **Devices that started at the same moment often needed 5 s more to find each other,** and now and then up to 18 s.

## 0.3.20 (2026-12-31)

SpawnDev.Swarm 0.3.27 -> 0.3.28, with SpawnDev.RTC 2.5.31:

- **In Safari and on iPhones, devices now and then did not connect,** when several connections were made at the same moment.
- **A device on an iPhone that left could stay in the hive for the others for a while.**

## 0.3.19 (2026-12-31)

SpawnDev.Swarm 0.3.26 -> 0.3.27, with SpawnDev.RTC 2.5.30:

- **A desktop device on a busy PC, as while it loads a model, could be connected to another one and still not see it in the hive.**

## 0.3.18 (2026-12-31)

- **A device that refuses a load because the model it should drop is in use at that moment gets the load again once it is idle.** It was left out for 30 seconds,
  got its old model back, and another device dropped its own instead.
- **`HiveNode.GetRoutesAsync()`**: how each connected device is reached, directly or through a relay, by peer id.
- **Devices of a hive can give each other files,** such as models (`HiveMember.Files`): by content id, from any byte, only what the app offers, only over a direct
  connection. Devices with an older version are not disturbed. Nothing is given unless the app sets `OfferFile`.

## 0.3.17 (2026-12-29)

SpawnDev.Swarm 0.3.24 -> 0.3.25, with SpawnDev.RTC 2.5.28:

- **An iPhone connects without waiting 25 seconds first.** It needed 26 or 51 seconds.
- **Devices find each other again within seconds after the tracker was away,** as at a restart of the hub. It could take two minutes.

## 0.3.16 (2026-12-28)

SpawnDev.Swarm 0.3.23 -> 0.3.24, with SpawnDev.RTC 2.5.27:

- **Security (desktop): a process could end with a stack overflow while it received.** A TURN server that ended its TCP connection, for example at a restart, was
  enough, and so were many empty UDP packets in a row at an open port. All earlier versions are affected; browsers are not.
- Relayed connections of browsers no longer end after nine minutes, once the TURN server runs SpawnDev.RTC.Server 2.5.27.
- `Tools/HiveBulk.cs` measures how fast two computers give each other data.

## 0.3.15 (2026-12-28)

SpawnDev.Swarm 0.3.22 -> 0.3.23, with SpawnDev.RTC 2.5.26:

- **A phone that was locked or in the background is back within seconds.** It took minutes: its line to the tracker was dead without a sign, its first offers
  after the reconnect had no way through a router, and a page that Android had frozen did not notice that it goes on. Measured on a Galaxy S25 and a Pixel 9
  over the internet: 12 of 12 returns within 5 seconds. While it is in the background the phone is still gone: Android takes its network after about 5 seconds.
- **After a reconnect to the tracker the first connections work over the internet,** on every device that uses the tracker's TURN server.
- `Tools/HiveBench.cs` measures how long devices take to see each other and how fast data moves, `Tools/HivePhone.cs` how soon a real phone is back.

## 0.3.14 (2026-12-28)

- **Two devices that lose their connection find each other again within seconds,** not at the tracker's next announce, which is up to 120 s away on
  the hub. And a page that was busy for more than 6 s no longer takes its peers for dead (SpawnDev.Swarm 0.3.21 -> 0.3.22).
- **Security (desktop, SpawnDev.RTC 2.5.25): one malformed acknowledgement from a connected peer could stop a data channel connection for good, with one processor core at full load.**
- Desktop: transfers use the line, many times faster over Wi-Fi.
- **Fix: what changed just before a member was disposed could be lost.** `HiveMember.DisposeAsync` did not wait for `KeepTrustState` and
  `KeepRegistry`, so a conflict a person had just settled could be there again at the next start. Now both have ended when it returns.
- A trust state that could not be kept (`KeepTrustStateFailed`) is tried again when the member is disposed, not only with the next change.

## 0.3.13 (2026-12-27)

- **Fix (desktop): devices on a busy computer lost packets and sometimes their connection** (SpawnDev.Swarm 0.3.18 -> 0.3.21, SpawnDev.RTC 2.5.24).
- With the same update: two devices that offer each other a connection at the same moment no longer miss each other, and a device that stays in the
  hive for hours collects neither connections nor threads of peers that left.

## 0.3.12 (2026-12-25)

- **Fix: a skill could be left without a device while another had two.** The planner gave each skill all the devices it wanted, busiest first,
  before the next got any. After a device was lost, or when the memory of all devices was taken, a skill could wait for as long as the
  demand for the others lasted, and its requests failed after `PickTimeout`. Now every skill gets its first device before one gets a second.
- **A second copy gives way to a skill that is asked for and has no device.** The device first finishes what it is answering. The skill keeps
  the place for a while after its last request (new: `HiveNodeOptions.KeepPlaceLoads`), so that devices do not load two models in turn.
- **Fix: when the coordinator left, the next one unloaded every model that was not answering at that moment,** on all devices, and loaded them
  again when the demand was reported, up to 5 seconds later. A device that was slow to answer lost its place as well. Now the devices tell a new
  coordinator at once what they need, it waits for all of them (at most `AdvertWait`), and what it does not know after that stays as it is.
- Fix: for a skill of several models, a device too small for all of them could be told to drop one of them to load another.
- New: `HivePlan.MadeRoom`, `HiveSnapshot.Held` and `HiveSnapshot.Presumed`, for apps that call the planner themselves.

## 0.3.11 (2026-12-25)

- **Security, for a hive with more than one owner:** SpawnDev.Swarm 0.3.16 -> 0.3.18. The removal of a device could fail without a word; see its changelog.
- With the same update pairing no longer loses its last message on a busy device, a co-owner can let a new device in, and two
  owners that change the hive while apart end on one registry. With it SpawnDev.RTC 2.5.21: a page that stays open can go on meeting
  devices after 500 connections, and a published browser app is about 10 MB smaller before compression.
- New: `HiveMember.RegistryForked`: which of two owners' changes was dropped, and from which number on, so that an app can make them again.
  It can come some time after the registry it is about, also after a restart: the device that brought that one may not know what came before.
- New: `HiveMemberOptions.OnMember`: the member before it starts. Subscribe to its events there: some are raised once, and the first session can
  open before `StartAsync` returns.
- `HiveMemberOptions.KeepRegistry` gets the registry in force, also when it replaces one with the same sequence. Several changes in a row
  can end in one call.
- `HiveMembership.TrustState` has to be kept from the pairing on: a device that a co-owner let in does not start without it, and now the error
  says so.
- The library can be trimmed and compiled ahead of time: a published app keeps only what it uses of it.
- The package has the SpawnDev icon.

## 0.3.10 (2026-12-17)

- SpawnDev.Swarm 0.3.15 -> 0.3.16 / SpawnDev.RTC 2.5.20: when one packet from a browser was lost, a desktop member threw away nearly
  everything that followed it and the session could stall for seconds to minutes.

## 0.3.9 (2026-12-16)

- SpawnDev.Swarm 0.3.14 -> 0.3.15 / SpawnDev.RTC 2.5.19: `SwarmSession.GetSelectedRouteAsync()` (direct or relayed) on the
  session each member gets in `HiveMemberOptions.OnSession`, and a dropped tracker socket reconnects after 1-5 s (was 20 s to 5.5 min).
- PlaywrightMultiTest: SpawnDev.RTC.Server 2.5.19; a browser lane that does not start now fails the run.

## 0.3.8 (2026-12-14)

- SpawnDev.Swarm 0.3.12 -> 0.3.14, which moves SpawnDev.RTC 2.5.16 -> 2.5.18:
  - RTC 2.5.18 (SpawnDev.SIPSorcery 10.0.21): a desktop data channel's `OnBufferedAmountLow` is raised from the SCTP send loop
    instead of by polling `bufferedAmount` every 20 ms. Swarm waits on it for backpressure; SpawnDev.WebTorrent measured its desktop
    seeder to Chrome going from 2.8 to 17.5-23.1 MB/s with the same change.
  - RTC 2.5.17: `IRTCPeerConnection.GetSelectedRouteAsync()` (direct or relayed), and Swarm's tracker TURN uses RTC's
    `PrepareTurnAsync` / `WithTurn`.
- PlaywrightMultiTest: SpawnDev.RTC.Server 2.5.16 -> 2.5.18.

## 0.3.7 (2026-12-13)

- Security: SpawnDev.Swarm 0.3.11 -> 0.3.12, which moves SpawnDev.RTC 2.5.12 -> 2.5.16. RTC up to 2.5.15 referenced
  `Microsoft.AspNetCore.Components.Web` 10.0.2, whose `Microsoft.Extensions.Validation` 10.0.2 is affected by CVE-2026-136568 /
  GHSA-rqwp-67g9-2w53 (ASP.NET Core denial of service, `>= 10.0.0 < 10.0.16`); every consumer's restore warned NU1903. Also brings
  RTC 2.5.13-2.5.15's signaling-client announce fixes.
- PlaywrightMultiTest: SpawnDev.RTC.Server 2.5.12 -> 2.5.16. Demo: `Microsoft.AspNetCore.Components.WebAssembly` (+ DevServer)
  10.0.2 -> 10.0.16, SpawnDev.SpawnJS 3.0.12 -> 3.0.14.

## 0.3.6 (2026-12-08)

Prerelease check (Lore, SpawnGen big-clips 9ab9ccf on 0.3.6-local.3 + Swarm 0.3.11-local.1, same code as this release): SpawnGen.Hive.Tests
30/30, ServerHiveTests 4/4, the two-browser Hive drives and a two-machine run (pairing, counts, a slice to the other machine and back).

- The router counts the time until a peer holds the skill's models (Lore's first two-machine run, 2026-12-07: neither peer held
  SD-Turbo, the planner picked the other device anyway, and the request waited behind a cold 650 MB download).
  - `HivePlan.ReadySeconds`: per placed pair, 0 resident, LoadSecondsPerGB on disk or loading, DownloadSecondsPerGB to download,
    from the peer's ADVERT (the plan's working state already counts its own Loads as resident: red-check R4 shows 8 s for a
    peer that must download). Broadcast as placement extension 4, 0 for a pair whose Load the peer has since acknowledged Ready.
  - This device's ready time comes from its own host state. `HiveRouteEstimate.ReadySeconds`; Estimated = ready + (outstanding
    + 1) x seconds per request + transfer.
  - `Router_LocalCapableRequester_IsCandidateWhenUnplaced` restated: a requester with nothing on disk no longer keeps a 50 MB
    request to save 5 s of transfer at the price of a 4 GB download; a 2 GB request (200 s of transfer) still stays local.
  - Tests `Planner_ReadySeconds_FromTheAdvert`, the ready cases in `Router_PerPeerSeconds_PickAndEstimate` and the wire test,
    and the two-member test (A's ready drops to 0 once it holds the model). Red-checked R4-R7. Desktop lane 47/47.

- On SpawnDev.Swarm 0.3.11 (from 0.3.9): with Swarm 0.3.10's close reasons and 0.3.11's expired-invite fix (a joiner
with an expired invite gets TokenExpired at once). Member and connector tests 7/7.

Asked for by Lore (SpawnGen's Hive panel).

- `HiveMember.SessionsChanged(int)`: raised AFTER a session is added or removed, with the open count then (what `Sessions`
  reads). `HiveMemberOptions.OnSession` runs before the add, so a "N connected" display reading `Sessions` there showed the old
  count. Test `Member_TwoMembers_RouteAndKeepNewerRegistries` (raised on open, 0 after the peer leaves), red without the raise.
- Routing by each peer's own speed, and the estimate behind the pick:
  - `HivePlan.SecondsPerRequest`: the service time the planner used for every placed (skill, peer) pair (measured, else a
    same-device host's, else expected / SpeedFactor). The coordinator broadcasts it in the placement as wire extension 3
    (`HivePlacementMessage.SecondsPerRequest`; older members skip it, older coordinators send none).
  - The router weighs each candidate's own seconds per request (remote: the planned time; this device: its measured time, else
    expected / SpeedFactor) instead of the caller's single expected time for every peer. Faster peers now win more often,
    matching the planner's rule 3. Unknown peers fall back to the caller's expected time.
  - `HiveRoute.EstimatedSeconds` and `HiveRoute.Candidates` (`HiveRouteEstimate`: peer, is-self, seconds per request,
    outstanding, transfer seconds, total), for "desktop ~8 s vs ~30 s here" displays.
  - Tests: `Router_PerPeerSeconds_PickAndEstimate`, `Planner_SecondsPerRequest_PerPlacedPair`, placement timing round-trip in
    `Wire_EveryMessage_RoundTrips`, and the two-member test checks B's route shows A's planned 0.025 s (0.1 s / SpeedFactor 4)
    over the wire. Each red-checked.
- PlaywrightMultiTest: `PMT_SKIP_BROWSER=1` runs the desktop lane alone; the static server and its test tracker still start.

## 0.3.5 (2026-12-02)

On SpawnDev.Swarm 0.3.9.

- `HiveMemberOptions.OnNode(HiveNode)`: called once, as soon as the member's node exists, before it starts and before any
  session. A host that observes the node (SpawnDev.AI's SharedWorker host announcing Loads to its worker) can no longer miss a
  directive that arrives before the app gets `member.Node` back from `StartAsync`. Data found this building SpawnDev.AI's
  browser hive member. Test `Member_OnNode_GivenTheNodeBeforeItStarts`, red without the call.
- Swarm 0.3.9: `HiveMember.DisposeAsync` (through `SwarmConnector.DisposeAsync`) now closes its sessions with a goodbye before
  the connections, so its peers see `RemoteClosed` instead of `ChannelClosed`.

## 0.3.4 (2026-12-01)

On SpawnDev.Swarm 0.3.7. The device-share fixes Data's 3-machine M2 found (2026-12-01): no over-commit of a shared device,
whatever the timing.

- **Partial view: no share grows until every member has been seen.**
  - A coordinator that has not seen every registry member since its term began plans with
    `HiveSnapshot.PartialView`: a host's share may shrink, but never grows above what it advertises (or holds), and no
    placement grows a share.
  - A member counts as seen when it advertised, or when it was online `RequesterOnlyAfter` (10 s) without advertising, which
    makes it a requester-only member. This node itself counts as seen at once when it hosts nothing.
  - Before, a coordinator that knew only some of a device's hosts gave them the unclaimed memory, while an unseen host on the
    same device had its own budget in force. In the M2 run, a member that planned alone during a startup split-brain gave its
    host the whole 8488 MB device while another host held 4244 MB.
  - `HiveNodeOptions.PartialViewGrace` (default 3 minutes, longer than a realistic join; an OpenCL peer took 114 s to publish
    its key) ends the partial view even with members missing. `HiveNode.PartialViewExpired` names them, once per term.
  - `HivePlan.PartialView` and `HivePlan.UnseenMembers` expose it to gates.
- **A Load waits for another host's unapplied shrink.** While a host on a device still advertises more than its new, smaller
  share, Loads to the device's other hosts wait for a later plan, once the shrink is acknowledged. Until then that host is left
  out of the skill's placement. Before, the Load could land first, and for that moment the budgets in force summed above the
  device.
- Swarm 0.3.7 also removes the cause of that split-brain: a member that has not met anyone waits for the registry's
  higher-ranked members before claiming the lease.
- Tests:
  - `Planner_PartialView_NeverGrowsAShare`;
  - `Planner_SharedDevice_LoadWaitsForAnotherHostsShrink`;
  - `Node_PartialView_NoGrowUntilEveryMemberSeenOrGraceEnds`, in which a lone coordinator keeps its host at the advertised
    6 GB of a 12 GB device until the grace ends, then PartialViewExpired names the unseen members and the share grows.
- `Planner_SharedDevice_SkillLargerThanEqualShare_PlacedByGrowingShare` now checks the ordering: SetBudgets first, the Load
  once they are applied.

## 0.3.3 (2026-12-01)

No Hive code change. On SpawnDev.Swarm 0.3.5 (from 0.3.2), which brings:

- **0.3.3:** a device paired AFTER an owner takeover connects to members holding the rotation chain. Before, every such
  handshake failed with RotationRejected (SignerNotAuthorized), so the device never received registry pushes or learned it
  was removed. Also, pairing invites carry a role and a co-owner flag: `CreateInvite(validFor, trackerUrl, role, coOwner)`.
- **0.3.4:** SpawnDev.RTC 2.5.11. TURN credentials are re-requested after a tracker reconnect, and ICE diagnostics never
  reset.
- **0.3.5:** SpawnDev.RTC 2.5.12. Fixes the intermittent 20 s "SwarmLink: data channels did not open" between desktop
  peers, an ICE responder race.

The test runner's tracker moves to SpawnDev.RTC.Server 2.5.12 (from 2.5.3).

## 0.3.2 (2026-12-01)

On SpawnDev.Swarm 0.3.2 (registry push, handshake 4; 0.3.0/0.3.1 members still connect).

- Members learn a registry change (a device added, a co-owner, a revocation, a takeover) over open sessions within seconds,
  not at their next reconnect. A revoked or removed member's sessions close.
- `HiveMember.RemovedFromHive`: raised once when an adopted registry no longer lists this device; its sessions are closed
  (Lore: SpawnGen shows "this device was removed from the hive"). Test `Member_RemovedWhileConnected_RaisesRemovedFromHive`
  (both lanes).

## 0.3.1 (2026-12-01)

On SpawnDev.Swarm 0.3.1 (SpawnDev.RTC 2.5.10). Wire-compatible with 0.3.0.

- `HiveMemberOptions.UseTrackerTurn`: the member's connector asks the tracker for TURN credentials on its own announce socket
  and adds them to every new connection next to `RtcConfig`'s ICE servers (Swarm's `SwarmConnector.UseTrackerTurn`).
  `HiveMemberOptions.OnTurnWarning` is called when the tracker gives none (an option, because it happens during `StartAsync`); the member then connects without TURN (Lore).
- `HiveMember.HandshakeFailed`: a peer the tracker introduced failed the handshake. `LocalVersionTooOld` means THIS device
  needs an update, `VersionTooOld` the peer does (Lore: the Studio says so).

## 0.3.0 (2026-12-01)

On SpawnDev.Swarm 0.3.0. **BREAKING:** Swarm handshake version 3 refuses 0.2 members, so every member of a hive upgrades together.

Owner takeover (co-owner recovery) through a member (Swarm PLAN "Owner takeover"; Lore, Data):
- `HiveMembership.TrustState`: the device's kept trust state. When set, `VerifierAsync` restores from it (re-verified, with the
  chain checked to start at `RootPublicKey`), so the pin follows a takeover and an unresolved conflict stays unresolved; the
  membership's `Registry` is then offered on top (it may be newer).
- `HiveMemberOptions.KeepTrustState`: called once at start and after every change (a registry, a rotation, a conflict or its
  resolution), off the accepting path, one at a time, always with the latest state; failures raise `KeepTrustStateFailed`.
- `HiveMember`: `PinnedRoot`, `Conflict`, `RotationConflicted`, `ConflictResolved`, `RootRotated`, `AcceptRootRotationAsync`
  (the co-owner device applying its own takeover), `ResolveConflictAsync` (only after the person chose), `ExportTrustState`.
- Test `Member_Takeover_KeepsTrustState_RestartFollowsPin_ConflictKept` (both lanes): kept at start and after the takeover; a
  restart from it follows the new root and takes its registry; a rival is surfaced, kept, still conflicted after a restart, and
  resolved on the member. Red-checked: restore ignoring the trust state, no keep on change, no keep at start.

## 0.2.11 (2026-12-01)

No API or wire change. On SpawnDev.Swarm 0.2.12 (RTC 2.5.4, SpawnJS.Cryptography 2.2.1).

- **Planner, shared devices:** a host with no measurement of its own for a skill now takes the measured seconds-per-request of a host
  on the SAME DeviceId (same card) instead of the demand's default estimate. Data's hive-m2-test on 0.2.10 under load (another job
  on Yoda): qwen3, just re-placed on P2, moved to P1 on the same card, because P2's measured (loaded) time was more than MoveFactor
  (2x) the idle P1's optimistic default. Moving between hosts of one card cannot help. Test
  `Planner_SharedDevice_UnmeasuredHostBorrowsTheDevicesMeasuredSpeed_NoMove`, red without the borrowing (unload from a, load on b).
  SpawnGen ServerHiveTests on a local build: 4/4.

## 0.2.10 (2026-12-01)

No API or wire change.

- **Fix, regression since 0.2.6** (Lore's bisect: SpawnGen's server hive tests 4/4 on 0.2.3 to 0.2.5, 2/4 on 0.2.6 to 0.2.9:
  "no peer is placed for skill ... within 60 s"). The coordinator placed a skill on ITSELF; its host loaded and served it but never
  listed the model as resident (SpawnGen's measured residency skips a 1000-byte test model). Every plan saw the model missing and
  sent the Load again (970 plans in 90 s, measured with an instrumented build), and 0.2.6's routable filter left the peer out of
  every broadcast because each re-sent Load was unacknowledged when the placement went out. A Ready-acked Load now counts as
  ASSIGNED: the coordinator plans the skill's models as resident on that peer and keeps it routable, until a stale report of the
  pair, a real unload (an advert that had listed the models no longer does), the pair leaving the plan, or a new term.
- Test `Node_HostThatNeverAdvertisesItsModel_IsLoadedOnceAndRouted` (HiveTestHost.HideResident; the coordinator hosts the skill):
  served, and at most 2 Loads over several plans. Red without the assignment record: "no peer is placed for skill 'tiny' within
  25 s", Lore's error. SpawnGen's ServerHiveTests on a local build of this fix: 4/4 in 19 s.

## 0.2.9 (2026-12-01)

Additive. On SpawnDev.Swarm 0.2.11 (was 0.2.7).

Membership pieces lifted from SpawnGen (Lore, 769538a), where they are tested in real tabs (drive-hive-leader.js,
drive-hive-persist.js), so SpawnDev.AI's browser and other apps can reuse them. Storage policy (folder files, browser storage) stays
in the apps; there is no relay between tabs (PLAN-Hive).

- `SpawnDev.Hive.Membership.HiveMembership(DeviceKey, RootPublicKey, HiveId, Registry, TrackerUrl)` with `VerifierAsync`.
- `HiveMember.StartAsync(crypto, membership, host, HiveMemberOptions)`: SwarmConnector + SwarmCoordinator (DefaultLeaseDuration)
  + HiveNode; `OnSession` for the app's own attachments; `ConfigureSocket` / `RtcConfig`; `Sessions`, `Registry`, `DeviceId`,
  `AcceptRegistryAsync`. **`KeepRegistry` now fires for every registry the member adopts that is newer than the last kept, from
  any path** (a handshake with a member that has it, or AcceptRegistryAsync; Swarm 0.2.11's `RegistryVerifier.Accepted`), off the
  accepting path, one at a time; failures go to `KeepRegistryFailed`. In SpawnGen it fired only for registries handed to it, so a
  member restarted with an older registry (Lore).
- `HiveTabLeadership(lockName)`: browser only. The Web Locks election per origin and the "move it here" handover over a
  BroadcastChannel. `DisposeAsync` is safe to call twice (the original threw on a second call).
- Tests: `Membership_Verifier_AcceptsItsHive_RefusesAnother`; `Member_TwoMembers_RouteAndKeepNewerRegistries` (through the
  tracker, both lanes: B keeps registry 2 learned in the handshake, A keeps only the 3 handed to it); `TabLeadership_ElectHandOverAndTakeBack`
  (browser: two leaderships share the origin's LockManager and BroadcastChannel). Red-checked: no handover message, handover
  without awaiting Releasing, the old leader not queued again, KeepRegistry not wired.

## 0.2.8 (2026-12-01)

Additive; wire-compatible with 0.2.x (0.2.7 members read the stale pairs as before and skip the ids).

- **A new refusal of a pair reported before was ignored** (Data, SpawnDev.AI M2 (3b): 6 of 8 runs on 0.2.7). (3b) refused the SAME
  (peer, skill) that (3a) had reported a second earlier. That report was resolved (the peer had acked the Load) but kept, and
  echoed, until RetryAfter; the coordinator skipped the new report because the pair was known, so it re-planned the peer as resident,
  and the old echo cleared the router's NEW mark: the request went back for another refusal (or, with the echo fixed, waited for the
  old report to expire).
  - `HiveStalePair.ReportId`: every refusal is a new report with a random id (wire extension 2, one u64 per pair, beside
    extension 1's pairs). A report with a new id re-opens a known pair, resolved or not. A router clears its mark only when a
    placement echoes THAT report id (an echo without ids, from a 0.2.7 coordinator, answers by pair as before).
  - Tests: `Node_StaleReport_ReplansAsNotResident_SecondSendServed` now unloads the same pair a second time within RetryAfter and
    requires 1 refusal and under 3 s (red without the re-open: 5.5 to 5.9 s, waiting for the old report to expire); the clearing
    rule with ids, tested directly (red when matched by pair only); wire round trips, including a 0.2.7 report decoding with id 0.

## 0.2.7 (2026-11-30)

Additive; wire-compatible with 0.2.x (a new extension older members skip).

- **The stale re-plan race** (Data, SpawnDev.AI M2 (3a)/(3b), about 1 run in 5 on 0.2.6). After a refusal, the router's urgent
  report reached the coordinator at once, but the refusing peer's fresh advert went out only on its next tick. The coordinator
  re-planned from the STALE advert: the new placement still named that peer (no Load), the newer placement cleared the router's
  stale mark, and the request went back for a second refusal. The report did not say which (peer, skill) refused.
  - `HiveDemandReport.Stale`: the router's current stale (peer, skill) pairs, in every demand report (wire extension 1).
  - The coordinator plans a reported pair's models as NOT resident on that peer until the peer acknowledges a Load of the skill
    (Ready), or `RetryAfter` passes; it does not wait for the peer's advert, whose order against the report is not guaranteed.
  - Test `Node_StaleReport_ReplansAsNotResident_SecondSendServed` (B unloads behind the coordinator's back with its advert frozen
    at "resident": served on the second send), red-checked twice (coordinator ignores the pairs; router does not send them: 8
    refusals), plus the wire round trip (red when the extension is dropped).
  - **The router keeps its stale mark until the coordinator has planned with the report.** The first 0.2.7 release gate failed
    once (2 refusals): a placement planned BEFORE the coordinator saw the report, broadcast after it, cleared the router's mark
    ("any newer placement supersedes local marks") and sent the request back. Each placement now echoes the stale reports it was
    planned with (`HivePlacementMessage.StaleSeen`, extension 1); a router clears a mark only when echoed, when the placement comes
    from an older coordinator (no StaleSeen), or after RetryAfter. Measured standalone: the old rule failed 1 of 20 runs. Test
    `Node_PlacementOrdering_AcrossCoordinators` checks the rule (`HiveNode.ClearsStaleMark`) directly, deterministic, red with
    the old rule.

## 0.2.6 (2026-11-30)

No API change; wire-compatible with 0.2.x. Two coordinator findings from Data's SpawnDev.AI M2 dry run on Yoda.

- **Placement before Load (race).** The coordinator's own router saw a new placement the moment it was made, while the Load
  directive to the placed peer was still on the wire (a request at +136 ms, the Load at +137 ms in 5 of 6 runs): the peer had no
  assignment yet and answered 409, costing a stale report, a re-plan and a resend. Now a peer acknowledges a Load the moment it
  arrives (a Progress ack at 0), and the coordinator leaves a placed peer out of the broadcast placement while its Load is
  unacknowledged, re-broadcasting at once when the ack comes. A peer on 0.2.5 or older is routable after its first progress or its
  final ack. Test `Node_PlacedPeer_NotRoutableBeforeItReceivesItsLoad` (B's control channel held 2 s so the directive is still
  queued), red 3 of 3 without the filter, green 3 of 3.
- **SetBudget oscillation.** 0.2.5's grow rule gave a grown host exactly its holdings (2565 MB), and the next plan, with the load
  resident, gave it holdings plus an equal part of the rest (3847 MB): the share swung each time. A grown device now uses the same
  rule as a resident one. Checked by the second plan in `Planner_SharedDevice_SkillLargerThanEqualShare_PlacedByGrowingShare`
  (red with the 0.2.5 rule: a SetBudget is sent again).

## 0.2.5 (2026-11-30)

No API or wire change; interoperates with 0.2.x.

- **Planner fix, shared devices (finding F).** Shares were fixed before placement (held bytes plus an equal part of the device's
  free memory), and a skill was placed only within a share. So a skill needing more than an equal part of the free memory was
  never placed, though the device had room. Found by Seven's one-machine dry run of SpawnDev.AI's multi-machine M2 gate: after a
  stale report, qwen3:1.7b (2566 MB) needed a 2564 MB share of 5129 MB free, so it stayed unplaced and the request was lost.
  Now, when nothing fits within the shares, a host on a shared device that applies SetBudget takes the device's unclaimed memory;
  after placement its share becomes what it will hold and the other hosts split the rest. When no host outgrows its share, plans
  are exactly as before (the squeeze still keeps one model per even share).
- Test `Planner_SharedDevice_SkillLargerThanEqualShare_PlacedByGrowingShare`, red-checked (fallback off: not placed, as in the
  dry run; post-placement shares off: the loader's budget does not cover the load).

## 0.2.4 (2026-11-30)

On SpawnDev.Swarm 0.2.7 (SpawnDev.RTC 2.5.3, SpawnDev.SIPSorcery 10.0.14). No API or wire change; interoperates with 0.2.x.

- Desktop hive sessions no longer stall ~30 ms per packet: the fork's DTLS receive polled with a 25 ms sleep. Adverts, directives,
  requests and failover detection all answer faster (SpawnDev.AI's hive suites ran 7-12x faster on it).

## 0.2.3 (2026-11-30)

- **`IHiveSkillHost.CanServeLocally(skill)`** (default false; Lore). The router only chose among the placement's peers, so when the
  planner placed a skill elsewhere, a requester that could have run it itself never got the zero-transfer advantage. A host that
  returns true makes this device a router candidate for its OWN requests (zero transfer), even where the skill is not placed.
  - SpawnGen's Turns host: true when the slice's models are cached and each fits.
  - SpawnDev.AI: false, since an unplaced model is not loaded.
  - The planner still owns placement for everyone else's requests.
  - Test `Router_LocalCapableRequester_IsCandidateWhenUnplaced` (live sessions). A 50 MB request stays on the capable requester,
    while a request with no transfer goes to the placed peer. Red check: without the local candidate, the 50 MB case fails.

## 0.2.2 (2026-11-30)

- **The router weighs transfer** (Lore's offload rule 3: remote completion plus transfer must beat local).
  `PickAsync(skill, seconds, requestId, transferBytes, exclude, ct)` scores each placed peer as (this router's outstanding requests
  there + 1) x seconds, plus transferBytes over the measured link speed. This device costs no transfer.
  `HiveNode.ReportTransfer(peerId, bytes, elapsed)` feeds the link speed (EWMA). Before any report a peer is assumed at
  `HiveNodeOptions.DefaultBytesPerSecond` (10 MB/s). The old overload behaves as before. Test
  `Router_TransferBytes_WeighedAgainstLinkSpeed` (red check: with the transfer term dropped, the local-versus-remote case fails).

## 0.2.1 (2026-11-30)

Wire-compatible with 0.2.0: everything new rides on wire version 2's extension list and feature list, which is what they are for.

- **Per-device budgets (Data's finding F).** Two hosts on one GPU (say SpawnDev.AI and SpawnGen in separate processes) each
  believed they had the whole card.
  - A host now reports `DeviceId`, `DeviceTotalBytes` and, where the backend can, `DeviceFreeBytes`. They travel as advert
    extensions 1-3.
  - The planner splits each shared device: every host keeps what it holds and the remaining memory is split equally. It plans
    within those shares.
  - It sends `SetBudget` (a new directive kind; the budget is in directive extension 1) to hosts that list the `set-budget`
    feature. A host that cannot apply budgets is planned within min(advertised, share) and gets none.
  - `IHiveSkillHost.SetBudgetAsync` has a default implementation that refuses, so existing hosts compile unchanged.
  - An applied SetBudget updates the coordinator's view of that host at once. Without this the next plan, made before the host's
    new advert arrived, sent the same SetBudget again (found by the live test).
- **Turns swap state (Data's finding G).** A Turns host keeps only what fits. If the Turns skills placed on a peer would need more
  than its budget, a skill's models there are not counted as resident (they cost a load), so a peer that need not swap wins.
- Tests:
  - `Planner_SharedDevice_NotOversubscribed_SetBudgetSent`
  - `Planner_SharedDevice_NoSetBudgetWhenUnsupported`
  - `Planner_TurnsSwap_ResidentIsNotFreeWhenItCannotStay`
  - `Node_SharedDevice_SetBudgetApplied` (live sessions)

  Six mutations each fail a test. The ack-update mutation fails the live test in 1 of 3 runs, because that bug is a race.

## 0.2.0 (2026-11-30)

**BREAKING: does not interoperate with 0.1.x. The whole hive upgrades together**, together with SpawnDev.AI's 0x100 and
SpawnGen's 0x200 wire changes. On SpawnDev.Swarm 0.2.5.

Hive wire version 2 makes this the LAST such break. In 0.1.x a new field, enum value or message type closed the session in a
mixed-version hive (a decoder throw closes it, and so does an unregistered type):
- Every Hive message ends with a Swarm extension list. Unknown tags are skipped. Domain tags are now `/v2`.
- Enum values a newer peer may add decode as their raw value instead of throwing:
  - an unknown directive kind is answered `Refused("unsupported directive kind N")`;
  - an unknown ack status counts as failed (that peer and skill are not used for a while);
  - an unknown model state is treated as loading (never evicted);
  - an unknown fit mode is not placeable.
- The advert carries `WireVersion` (2) and `Features`, so a coordinator can send a feature's messages (such as the coming
  SetBudget) only to peers that list it.
- `HiveNode.Attach` reserves 0x400-0x4FF on the session (`SwarmSession.ReserveRange`), so an unknown Hive message type is dropped
  and counted, never a session close.

Tests `Wire_V2_UnknownExtensionsAndValues_Tolerated` and `Node_UnknownDirectiveKindAndType_SessionStaysUp` (live sessions: a
kind-9 directive is refused, and an unknown 0x4F7 is ignored, with both sessions still up). Red checks: range-checked enums,
the range not reserved, unknown kinds run as known, and extensions not read each fail them.

## 0.1.2 (2026-11-30)

Wire-compatible with 0.1.0 and 0.1.1.

- **Placements from a different coordinator in the same term now win.** Two members can both coordinate one term (each claims
  the lease while alone; it then converges on the higher rank WITHOUT a new term). A member compared placements by plan
  sequence only, so it rejected the real coordinator's placements until that sequence passed its own. A placement is still
  accepted only from the lease holder this member's own SwarmCoordinator names (Data checked that this cannot flip-flop).
  Test `Node_PlacementOrdering_AcrossCoordinators` (red check: the old rule fails it).
- **New test `Hive_OverSwarmConnector_RoutesAndFailsOver`**: three members meet through the tracker with SwarmConnector and
  attach in OnSession (the production wiring), requests cross sessions, and a member's death fails over. Its first version
  passed with `HiveNode.Attach` broken: requests started before the mesh formed, so every member had placed everything on
  itself. It now waits for the full mesh and requires requests to cross a session. Red check: with Attach broken it fails on
  both lanes.

## 0.1.1 (2026-11-30)

- **A member may have no host** (`new HiveNode(coordinator, key, host: null)`): it only sends requests (Lore's SpawnGen
  requester). It never advertises, so the planner never places on it, but it routes, reports demand, and can hold the Swarm
  lease and plan. A directive that reaches it anyway is refused. Test `Hive_RequesterOnlyMember_RoutesButIsNeverPlaced`
  (red check: a host-less member that advertises is placed on).

## 0.1.0 (2026-11-30)

First release, early (PLAN-Hive milestone M2). On SpawnDev.Swarm 0.2.4.

- **`HivePlanner`**: a pure, deterministic placement planner. A skill is a set of models placed on ONE peer, with a fit mode
  (`Sum`: resident together; `Turns`: each model fits alone) and an optional required backend. Candidates are scored by
  estimated completion time over the peer's WHOLE queue and the load this plan already gave it, plus a load or download
  penalty. Placements are stable unless more than MoveFactor slower. Hot skills get redundancy. Evictions are named in the
  Load (`mayEvict`) and only ever idle, unpinned, unleased models, oldest first. Unplaced skills retire, and are unloaded
  once idle. 14 rule tests, each red-checked.
- **The Hive wire (Swarm types 0x400-0x4FF)**: advert with live telemetry, demand, directive, directive ack, placement,
  advert request; canonical encoding with domain tags. Malformed input is refused.
- **`HiveNode`**: one hive member. Peer agent (adverts, directives through `IHiveSkillHost`), router (`PickAsync`,
  `ReportStale`), and, on the member holding the Swarm lease, the coordinator that plans.
- **M2 in-process gate**: four members over real Swarm sessions (desktop and in Chrome). A peer joins as a skill turns hot,
  a peer is killed mid-traffic, and the coordinator is killed. No request is lost and no budget is exceeded. Red-checked.
