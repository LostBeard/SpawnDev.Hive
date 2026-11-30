# SpawnDev.Hive

A hive of trusted devices - browser tabs and desktop apps joined over WebRTC - where each device loads the models the hive needs and serves them to the others. As devices come and go, or as demand shifts, the hive re-plans which device holds which model.

Status: early (M2). The placement planner, the Hive wire and `HiveNode` work over real [SpawnDev.Swarm](https://github.com/LostBeard/SpawnDev.Swarm) sessions on desktop and in the browser; the real-model gates with SpawnDev.AI and SpawnGen are next. Design and status: [Plans/PLAN-Hive.md](Plans/PLAN-Hive.md).

## How it fits

- **SpawnDev.Swarm** gives each device an identity in an owner-signed registry, authenticated sessions, and a term-and-lease coordinator.
- **SpawnDev.Hive** (this) runs on top: every member advertises what it can hold, the member holding the Swarm lease plans where each skill (a set of models) lives, and each member's router picks the peer for a request.
- **Requests never pass through Hive.** The router hands back a Swarm session; the consumer sends on its own message types (SpawnDev.AI 0x100, SpawnGen 0x200).

## Use

```csharp
// Per member, alongside its SwarmCoordinator:
var node = new HiveNode(swarmCoordinator, deviceKey.PublicKey, myHost); // myHost : IHiveSkillHost; null for a member that only sends requests
// For every session, before session.Start():
swarmCoordinator.Attach(session);
node.Attach(session);
session.Start();
swarmCoordinator.Start();
node.Start();

// Route one request:
var skill = new HiveSkill("chat-qwen3-8b", new[] { new HiveModel("qwen3-8b", 5_000_000_000) });
using var route = await node.PickAsync(skill, expectedSecondsPerRequest: 2.0, requestId: Guid.NewGuid());
// route.Session: send the request on your own message type; null means serve it on this device.
// A "not loaded here" answer: node.ReportStale(route.PeerId, skill.Key) and pick again.
```

A skill is a set of models that must be on one peer: `HiveFitMode.Sum` (resident together, as SpawnDev.AI) or `HiveFitMode.Turns` (each model fits alone, as SpawnGen), with an optional required backend for byte-identical results.

Built on [SpawnDev.Swarm](https://github.com/LostBeard/SpawnDev.Swarm) and [SpawnDev.RTC](https://github.com/LostBeard/SpawnDev.RTC). First consumers: [SpawnDev.AI](https://github.com/LostBeard/SpawnDev.AI) and SpawnGen.

## License

MIT. See [LICENSE.txt](LICENSE.txt).
