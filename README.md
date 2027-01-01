# SpawnDev.Hive

A hive of trusted devices (browser tabs and desktop apps joined over WebRTC) where each device loads the models the hive needs and serves them to the others. As devices come and go, or demand shifts, the hive re-plans which device holds which model.

[![NuGet](https://img.shields.io/nuget/v/SpawnDev.Hive.svg)](https://www.nuget.org/packages/SpawnDev.Hive)

**Status:** released and in use (0.3.9 on nuget.org, 2026-12-16, on SpawnDev.Swarm 0.3.15). Milestone M2, the planner with real models, is proven across three machines: two CUDA GPUs and one OpenCL GPU, with mid-stream failover and no over-commit of a shared device (2026-12-01). Consumers in production:
- **SpawnDev.AI:** desktop and browser hive members; the browser member's compute runs in a SharedWorker.
- **SpawnGen:** desktop app and browser Studio.

Every release passes the full PlaywrightMultiTest gate in both lanes (94 tests as of 0.3.9), and SpawnGen's hive tests against a prerelease. Design, milestones and status: [Plans/PLAN-Hive.md](Plans/PLAN-Hive.md). Release history: [CHANGELOG.md](CHANGELOG.md).

## How it fits

- **SpawnDev.Swarm** gives each device an identity in an owner-signed registry, authenticated sessions, and a term-and-lease coordinator.
- **SpawnDev.Hive** (this) runs on top:
  - every member advertises what it can hold (`IHiveSkillHost`);
  - the member holding the Swarm lease plans where each skill (a set of models) lives (`HivePlanner`, a pure function of a snapshot);
  - each member's router picks the peer for a request (`HiveNode.PickAsync`).
- **Requests never pass through Hive.** The router hands back a Swarm session, and the consumer sends on its own message types (SpawnDev.AI 0x100, SpawnGen 0x200).

## Use

The usual entry point is `HiveMember`: one call starts the connector, the coordinator and the node from a membership (device key, root, hive id, registry, tracker).

```csharp
var member = await HiveMember.StartAsync(crypto, membership, myHost, new HiveMemberOptions
{
    KeepRegistry = wire => SaveAsync("registry", wire),   // persist newer registries (and KeepTrustState for takeovers)
    OnMember = m => { /* optional: subscribe to its events here (RegistryForked, RemovedFromHive, ...): before any session */ },
    OnNode = node => { /* optional: the node before it starts, e.g. to watch its directives */ },
    OnSession = session => { /* register your own message types */ },
});
// Route one request:
var skill = new HiveSkill("chat-qwen3-8b", new[] { new HiveModel("qwen3-8b", 5_000_000_000) });
using var route = await member.Node.PickAsync(skill, expectedSecondsPerRequest: 2.0, requestId: Guid.NewGuid());
// route.Session: send the request on your own message type; null means serve it on this device.
// A "not loaded here" answer: member.Node.ReportStale(route.PeerId, skill.Key) and pick again.
```

- A skill is a set of models that must be on one peer: `HiveFitMode.Sum` (resident together, as SpawnDev.AI) or `HiveFitMode.Turns` (each model fits alone, as SpawnGen). It can require a backend, for byte-identical results.
- Hosts that share one GPU advertise the same `DeviceId`: the planner splits the device between them with SetBudget directives. A coordinator that has not yet seen every member never grows a share (`HiveSnapshot.PartialView`), and a Load waits for another host's shrink to apply.
- In the browser, `HiveTabLeadership` elects one tab per origin as the hive member (Web Locks), with handover when it closes.
- Lower-level use (your own connector and coordinator): `new HiveNode(coordinator, deviceKey.PublicKey, host)`, then `Attach(session)` per session and `Start()`.

Built on [SpawnDev.Swarm](https://github.com/LostBeard/SpawnDev.Swarm) and [SpawnDev.RTC](https://github.com/LostBeard/SpawnDev.RTC).

## License

MIT. See [LICENSE.txt](LICENSE.txt).

Desktop programs also get a fork of SIPSorcery through SpawnDev.RTC. Its license has an additional restriction (region, non-commercial use): see the [license of SpawnDev.RTC](https://github.com/LostBeard/SpawnDev.RTC/blob/master/LICENSE.txt). Browsers do not use it, and we are replacing it with our own MIT code.
