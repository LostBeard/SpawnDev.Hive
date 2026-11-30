# Changelog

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
