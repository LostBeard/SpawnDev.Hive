# Plan: SpawnDev.Hive - a model-level hive of trusted devices

**Authors:** TJ (Captain) + Seven
**Date:** 2026-11-29
**Status (2026-12-08, Seven):** RELEASED, **0.3.6 on nuget.org** (on SpawnDev.Swarm 0.3.11). Gate 94/0, both lanes.
- **Milestones:**
  - M0: Swarm is built and released. The P2P re-point did not happen: SpawnDev.ILGPU.P2P was deprecated on nuget.org instead (Data, 2026-11-30); re-pointing it is Data's call.
  - M1 (two-peer chat, Data's SpawnDev.AI) is done.
  - M2 (planner) is done in process and across three machines with real models (green 28/28 on Hive 0.3.4, 2026-12-01; see "Milestones and gates").
  - M4's list (SpawnGen remote slices, Lore) is done.
  - Not started: M3 (phone specialist), M5 (collective ops) and M6 (weight seeding). Each needs library work from other editors first (see "Library changes the hive needs").
- **Consumers:** SpawnDev.AI has a desktop host, plus a browser member whose compute is in a SharedWorker (SpawnDevAiWorkerHiveHost, BrowserHiveMember, Data). SpawnGen has its desktop app and browser Studio (HiveSliceMember, Lore).

**Where to pick up (fresh session):**
- **0.3.7 (2026-12-13):** security, on Swarm 0.3.12 / SpawnDev.RTC 2.5.16 (CVE-2026-136568) and RTC.Server 2.5.16 in PlaywrightMultiTest, so SpawnGen can drop its direct RTC 2.5.15 reference.
- Nothing of Seven's is blocked in Hive. The next milestones (M3, M5, M6) wait on others' library work: ML (Tuvok) and WebTorrent private swarms (Tuvok).
- Before ANY Hive release, run SpawnGen's hive tests (ServerHiveTests and SpawnGen.Hive.Tests) on a local prerelease: a scratch clone of SpawnGen pointed at a scratch feed with `-p:Version=X-dbgN`. 0.2.6 once broke SpawnGen for four releases while Hive's own gate stayed green.
- **The 3-machine M2 harness is Data's:** SpawnDev.AI.Hive.Gate (`hive-peer`, `hive-m2-remote`; README-multi-machine.md).
  - Machines: GATEGAMER (Seven) hosts the tracker (RTC.ServerApp, port 5590) and one peer. Yoda (Data) runs a peer and the coordinator. NV1080 (Lore, RX 590: `--backend opencl`) runs the third peer.
  - Enrolment share: `\\YODA\TData\users\tj\Projects\_DevComms\hive-m2\<run folder>` (GATEGAMER sees it as S:).
  - Start the coordinator BEFORE the peers on each run, or a peer joins the previous run from its leftover files.
- Recent, in CHANGELOG.md: 0.3.4 no over-commit of a shared device (partial view, a Load waits for an unapplied shrink); 0.3.5 `HiveMemberOptions.OnNode`.
**Inputs:** TJ's idea (2026-11-29), Gemini's DoE/MoA brainstorm (`SpawnDev.ILGPU.ML/ml-p2p-mixture-of-agents.md`), Lore's SpawnGen executor notes (2026-11-29), the existing `SpawnDev.ILGPU.P2P` code.

---

## Goal

Browser tabs and desktop apps join one hive over WebRTC. Each device loads whatever models the hive needs and serves them to the other devices. As devices come and go, or as demand shifts, the hive re-plans which device holds which model.

Example: a phone joins the SpawnDev.AI demo hive and is assigned a small chat model with a topic LoRA. A second desktop joins SpawnGen and takes the text encoder and VAE, so the first desktop's VRAM stays on the DiT.

## Decisions (TJ, 2026-11-29)

| # | Decision |
|---|---|
| 1 | The name is **SpawnDev.Hive**. |
| 2 | **Trusted devices only for now.** Every device is enrolled by the owner, so prompts never reach a stranger and no privacy warning is needed. Volunteer swarms and transactional P2P come later and get their own design. The wire format reserves room for them (see Trust). |
| 3 | The library covers workers, placement and routing. Agent orchestration (tool loops, debate, judge prompts) lives in SpawnDev.AI, on top of the hive. |
| 4 | Gemini's input is reconciled below. |

## Granularity: whole models, never sharded layers

`SpawnDev.ILGPU.P2P` distributes **kernels**: it serializes an ILGPU kernel and its buffers and runs them on a peer. That is the wrong unit for ML over WebRTC, because per-layer or per-kernel round trips put data-channel latency and bandwidth inside every token. Gemini reached the same conclusion independently.

The hive's unit of work is a **whole model task**: prompt in, tokens streamed out; CONDITIONING in, LATENT out; audio in, transcript out. Each peer holds complete models. Only small payloads cross the network (text, JSON, latents, conditioning: kilobytes to a few MB), and no weights move once a model is placed.

## Layering

```
SpawnDev.RTC (data channels, tracker signaling)      SpawnDev.WebTorrent (on RTC; weight seeding)
        |                                                    |
SpawnDev.Swarm   <- extracted from ILGPU.P2P: identity, roles, policy, election, scoring, framed transport
        |
SpawnDev.Hive    <- skills, capability adverts, telemetry, placement planner, router, collective ops
        |
SpawnDev.Hive.ML <- skill hosts backed by SpawnDev.ILGPU.ML pipelines, IModelSource over hive peers
        |
Consumers: SpawnDev.AI (IAiServerTransport over a hive channel), SpawnGen (remote node executor),
           SpawnDev.ILGPU.P2P (becomes the kernel workload on SpawnDev.Swarm)
```

- **SpawnDev.Swarm** has no ILGPU or ML reference. Both P2P and Hive depend on it, and neither depends on the other.
- **SpawnDev.Hive** has no ML reference either. Skills are typed contracts, and hosts plug them in. That keeps the planner and router testable with real peers running fast skills, and lets non-ML work use the hive later.
- **SpawnDev.Hive.ML** is the ML adapter layer. Whether it lives in the Hive repo or in ML is an open question (see the end).

### What SpawnDev.Swarm takes from P2P (Data's code review, 2026-11-29)

**Lift these leaves:**
- `SwarmIdentity.cs` (with `KeyRegistry` and `RoleAssignment`). It depends on SpawnJS.Cryptography plus one `HardwareKeyProvider` link.
- `SwarmPolicy`, minus `MaxTflops`, which is a compute field.
- `PeerMessageQueue` (`P2PTransport.cs:682-749`), a generic `Channel<T>`.
- `P2PBufferTransfer`'s chunking logic. Fix `ReceiveChunk` first: a later chunk with a larger `TotalChunks` throws `IndexOutOfRange` (`P2PBufferTransfer.cs:90-102`). Its API is `byte[]`-based, which breaks Rule 4, so Swarm's version takes `TypedArray` / pooled buffers and has no `byte[]` path.
- `P2PBinaryFrame`. It uses `P2PMessageType`, which mixes generic messages with `KernelDispatch` / `Result` (`P2PProtocol.cs:158-213`). Split it: generic types in Swarm, kernel types in P2P.
- `PeerCapabilities`, after splitting out a generic core. The GPU fields (backends, IlgpuVersion, F64 modes) become a P2P extension.

**Rewrite rather than move:**
- `P2PSwarmCoordinator` (711 lines) holds `WebTorrentClient` / `Torrent` and the accelerator, and its election and transfer read the dispatcher's pending kernels.
- `P2PTransport` (759 lines) holds `WebTorrentClient`, the coordinator, the dispatcher and the worker.
- `P2PDispatcher.ScorePeer` (335-396) ranks on self-reported TFLOPS. Per-skill measured telemetry replaces it.

**Do not carry over: the security layer is broken today.** The 16 SecurityTests pass, so they do not cover any of these:
- **a) Identity is self-claimed.** `PeerCapabilities.PublicKey` / `Fingerprint` come from the peer's own unsigned `CapabilityResponse`, which is exempt from the registered-peer gate (`P2PTransport.cs:174`). InviteOnly/KnownOnly and election use it (coordinator 291-316, 581). There is no proof of possession, so anyone can claim an enrolled key.
- **b) No replay protection.** The signed envelope has no nonce or timestamp and no seen-id set. Signatures cover JSON-serialized anonymous objects, so they depend on serializer field order.
- **c) Registry trust is broken.** It accepts any registry when it has none, skips verification if no Owner key is found, verifies only the first owner, and `UpdateRegistry` accepts any higher sequence without verifying it. `HasRole` never checks `OwnerSignature` (`P2PTransport.cs:533-560, 677`).
- **d) Handlers skip authorization.**
  - The RoleAssign handler does not check the granter's rank (517-531), though `AssignRoleAsync` at 630 does.
  - `UnblockPeer` has no auth (470).
  - Block has no handler, and ElectionRequest is never handled.
  - `HandleKick` trusts a `CoordinatorAnnounce` that is not role-checked.
  - `HandleCoordinatorTransfer` accepts state unchecked (568).
  - The worker accepts dispatch from anyone when there is no registry, and `CoordinatorPublicKey` is whatever the sender states (`P2PWorker.cs:109-146`).
- **e) Election is not real.** It is deterministic and local, runs on self-reported capabilities, and is never triggered (`ElectCoordinator` has no callers). It has no quorum, no term and no split-brain handling. "State survives via BEP 46" and "registry published via BEP 46" exist only as comments.
- **f) No backpressure.** The inbound channel is unbounded and broadcasts are unthrottled, with only an 8-chunk outbound window.

**Swarm's security, built new, each part with a red-checked test:**
- **Handshake.** Challenge-response over a fresh nonce, bound to the DTLS fingerprint of that RTC connection, proving possession of an enrolled key before any other message is accepted.
- **Messages.** Signatures over canonical bytes, never serializer output. A nonce and timestamp in every signed envelope, plus a seen-id window.
- **Registry.** The owner key is pinned at pairing. Every registry update and every owner signature is always verified, and `HasRole` reads only a verified registry.
- **Handlers.** Every handler checks the sender's authenticated role, and no message type is exempt.
- **Coordination.** A **term number plus a heartbeat lease**. Ranking uses owner-assigned priority among **authenticated** members, and on merge the higher term wins. This is enough for trusted devices.
- **Flow control.** Bounded queues, plus flow control based on `bufferedAmount` on ordered, reliable RTC channels.

Kernel serialization, `P2PKernelLauncher`, `P2PWorker`, `P2PAccelerator`, `P2PMemoryBuffer` and `SdComputeExtension` stay in P2P. Data re-points P2P at Swarm.

P2P currently reaches peers through SpawnDev.WebTorrent's BEP 10 `sd_compute` extension. SpawnDev.Swarm runs directly on SpawnDev.RTC data channels instead, since WebTorrent is itself built on RTC. A hive should not need a torrent to exist. WebTorrent stays the weight-distribution path.

## Core concepts

### Skill
A skill is a model task a peer can serve, identified by a **ModelRef** plus a task kind:

```
Skill   = { Kind, ModelRef }
Kind    = chat | embed | stt | tts | text-encode | sample | vae-decode | vae-encode | upscale | ...
ModelRef= { Repo, File, Adapters[] }     Adapter = { Repo, File, Strength }
```

ModelRef identifies the **resolved** weights: repo, file, and revision or content hash. It never uses a consumer's local alias, such as a ComfyUI file name that two peers could map to different files. For SpawnDev.AI's base-model-plus-LoRA chat, the ModelRef is the whole skill.

For SpawnGen it is not. A MODEL handle also carries delegate-based patches, UNet options, sampling overrides and merges that cannot be serialized (Lore, 2026-11-29). So a SpawnGen request carries a **subgraph**, and its ModelRefs serve only as **placement hints** (see SpawnGen below). The planner places by the ModelRefs a request needs, whichever kind of request it is.

### Capability advert and telemetry
Each peer publishes a capability advert:
- backend and device name
- VRAM and memory budget, free and total
- which models it has cached (OPFS or disk) and which are resident
- battery state, thermal state, and whether it is plugged in
- link quality to the coordinator

It then sends live **telemetry** in heartbeats, **per resident skill**: an EWMA of prefill tok/s, decode tok/s (or steps/s, or calls/s), queue depth, and time to first token.

Peers are scored by **estimated time to completion for this request** (prompt length, expected output), never by backend label or raw TFLOPS. Gemini's point holds in both directions: a WebGPU M-series tab can beat a busy CUDA desktop, and a 4090 can beat a phone. Only the measurement tells you which.

Telemetry comes from ML, not from timing calls from outside, since that would include the caller's awaits (Tuvok, 2026-11-29). Today ML has `GgufGenerator.GenerateFirstTokenIdsAsync` (TTFT), `GgufBatchDecoder.DecodeTimings` and capture step splits, but no per-call public throughput. **Add to ML:** a `GenerationStats` (prefill tokens and ms, decode tokens and ms, TTFT) on `GenerationResult`, and steps/s on the diffusion pipelines' progress callbacks. The EWMA belongs in Hive.

### Directives
The planner sends `Load(skill)`, `Unload(skill)`, `Pin(skill)`, `Unpin(skill)` and `Drain` (finish queued work, then leave). Each peer acknowledges with progress, then `Ready` or `Failed(reason)`. A peer may refuse a directive that would exceed its budget, and the refusal goes back into the planner.

**A peer carries out directives with ML's `ModelResidency`; Hive does not rebuild it** (Tuvok; design and measurements in `_DevComms/2026-11-25-tuvok-DESIGN-ml-model-residency.md`).
- **Leases.** There is one `ModelResidency` per accelerator, owned by the app. `AcquireAsync<T>(key, load, expectedBytes, tag)` returns a lease, and a leased model is never evicted. So `Pin` means holding a lease, and `Unload` means `ReleaseAsync(tag)`.
- **Budget and eviction.** `BudgetBytes` also sets ILGPU's `DeviceMemoryBudgetBytes`. Idle models are evicted LRU, raising `Evicted` with a `ModelEviction(Key, Bytes, Reason, ForKey)`, which the peer reports back to the planner.
- **The advert's resident list** is `Resident` (Key, Bytes, Leases, LastUsed).
- **Free VRAM** comes from `Accelerator.TryGetFreeMemory`, which returns false on browsers. Where it does, the advert reports `AllocatedDeviceBytes` / `ReclaimableDeviceBytes` against the budget.
- **The advert's cached list** comes from `OpfsModelCache` (browser) and `FileModelStore.ListAsync` (desktop).

**Add to ML:** a "would this fit" query before loading, using expected bytes per model from manifests, and a `ListAsync` on `OpfsModelCache` matching `FileModelStore`'s, if it lacks one.

### Placement planner (the "hive mind")
The planner runs on the coordinator that holds Swarm's term lease. P2P's election does not work today (see above), so this depends on the new term-and-lease design. When the lease lapses, the next-ranked authenticated member takes the next term and rebuilds the plan from fresh adverts. Its inputs are demand (queued and recent requests per skill) and supply (adverts and telemetry). It re-plans when:
- a peer joins or leaves
- demand shifts
- telemetry drifts (thermal throttling, a backgrounded tab)

Placement rules:
- Prefer peers that already have the model cached.
- Respect each peer's budget.
- Keep redundancy for hot skills.
- Give constrained, short-output roles (critic, verifier, voter) to slow or battery-bound peers, and long generation to fast plugged-in peers.

### Router
The router sends each request to the best peer serving its skill. Results stream back. A per-request cancel frame maps to `IAiServerTransport.Aborted`, so the GPU is freed. If a peer drops mid-stream, the router fails the request over to another peer, resending the prompt and any partial output the skill can resume from. Nothing supports resume today: stream events carry no ids or sequence numbers, and `Aborted` ends generation. So this is a new protocol, with sequence-numbered events and "continue from this output" requests. A resumed result matches an uninterrupted one only for greedy or seeded decoding.

### Collective ops (built on the router)
| Op | Behavior |
|---|---|
| `Route` | One request goes to the best peer for one skill. |
| `Classify -> Route` | A small router model picks the specialist skill, then the specialist answers. |
| `FanOut / Gather` | Broadcast to N peers and proceed when K of N have answered plus a grace window. Stragglers are cancelled when the gather closes. |
| `Draft -> Aggregate` | Several peers draft, and one fast peer synthesizes. |
| `Generate -> Verify` | A fast peer generates and slower peers check it with short PASS/correction outputs. |
| `Pipeline` | Chained skills on different peers (STT on the phone -> LLM on the desktop -> TTS on the phone; SpawnGen: text encode -> sample -> VAE decode). |

The hive provides these as mechanics. The prompts that drive debate, judging and verification belong to SpawnDev.AI.

## Wire protocol (sketch)

Messages travel as framed messages on a Swarm channel. Control messages are small JSON; bulk payloads are binary frames.

`Advert`, `Telemetry`, `Directive`, `DirectiveAck`, `Request`, `StreamEvent`, `Result`, `Cancel`, `Error`, plus Swarm's own join, role and election messages.

**Zero-copy is part of the API shape, not a call-site fix (Rule 4).** Bulk payloads (latents, conditioning, images, audio) cross as JS typed arrays in the browser and as pooled buffers on desktop. They go GPU -> `CopyToHostUint8ArrayAsync` -> data channel, and on the receiver data channel -> GPU upload. A payload never becomes `float[]` on the .NET heap. The send API takes `TypedArray` / `ArrayView1D` / pooled-buffer overloads that share one upload helper, so a `byte[]` path does not exist.

Data-channel rules (Tuvok, 2026-11-29):
- **Chunking.** Chrome caps an `RTCDataChannel` message at 256 KiB (SCTP), so bulk payloads are chunked, with backpressure through `bufferedAmountLowThreshold`.
- **Channels.** Tensors go on an ordered reliable channel, and control messages on a separate channel so a large tensor never delays a cancel.
- **Wasm.** Wasm-backend buffers live in a `SharedArrayBuffer`, and `send()` rejects a view on shared memory. That path takes **one** copy into a non-shared `ArrayBuffer`, on the JS side, never through .NET. It is the only copy on the wire path, and the code that makes it says so in a comment on that line.
- **WebGPU.** Readback is `mapAsync`, at least one queue round trip. A source buffer is never disposed before the flush (ML CLAUDE.md batching rule). Upload on receipt is `writeBuffer` from the received `Uint8Array`.

**Message-type allocation (Seven, 2026-11-30).** Swarm reserves types below 256 (16-255 are its services: Lease, Relay, RegistrySync). Application ranges, so two consumers on one session never collide:
- 0x100-0x1FF: SpawnDev.AI (`HiveSwarmWire`: 0x100 Request, 0x101 Frame, 0x102 Cancel, 0x103 Window reserved).
- 0x200-0x2FF: SpawnGen remote slices (M4; Lore's schema, proposed 0x200 SliceRequest, 0x201 SliceResult, 0x202 Cancel, 0x203 SliceError).
- 0x400-0x4FF: Hive core (adverts, telemetry, demand, directives, placement; see the M2 design).
- 0x300-0x3FF: Swarm benches and demos only (`/bench-hidden` uses 0x300-0x303); never in a product hive.
- 0x500-0x5FF: BrainSpawn, files that one device makes for another (Worf, 2026-12-24: 0x500 which file the next piece belongs to, 0x501 the piece; both on swarm-bulk).
- 0x600 and up: free. The short list is in `SwarmSession.ReserveRange`; add new ranges in both places.

**Two-machine tracker (Seven, 2026-11-30):** self-host `SpawnDev.RTC.ServerApp` on one hive machine; do not use a public tracker. A public tracker is an outside dependency in a gate, and it sees every SDP: LAN addresses and DTLS fingerprints. Swarm's handshake stops it impersonating a peer, but not from collecting those. Start it with `dotnet run -c Release --no-launch-profile` (or set `ASPNETCORE_URLS=http://0.0.0.0:5590`): a plain `dotnet run` takes launchSettings' `http://localhost:5590` and is unreachable from the other machine. Allow inbound TCP 5590 on that machine's firewall. Desktop peers use `ws://<host-LAN-IP>:5590/announce`. Browser peers on an https page need `wss://` (TLS via `ASPNETCORE_URLS` with a certificate, or a reverse proxy). Peers on one LAN connect over host candidates with no STUN; across networks, ServerApp's built-in STUN/TURN (`RTC:StunTurn`) is there.

M4 rides `SwarmSession.Register` / `SendAsync` directly, not `AiWireFrame`: tensors stay binary on `swarm-bulk` (Rule 4). Known gap: in the browser, Swarm hands payloads to .NET as `byte[]`, so a received tensor takes one host copy before the GPU upload; a JS-backed payload would be an RTC/Swarm library change (Seven), taken if the copy shows up.

SpawnGen note: `PromptExecutor` copies with `ToHostAsync` before nodes that are not marked `[DeviceTensors]`. A remote node must be a device-tensor boundary, so that host copy never happens on the way out.

## Trust

**Now (trusted devices):**
- The owner identity is Swarm's `SwarmIdentity` plus `KeyRegistry`.
- The owner enrolls each device's Ed25519 key, for example by scanning a pairing QR code signed by the owner key.
- Join policy is `KnownOnly` or `InviteOnly`.
- Peer channels are authenticated at the handshake against the registry. All traffic already rides DTLS.
- Only enrolled devices ever receive a prompt, so no privacy warning is needed.

**Reserved for later (volunteer or transactional):**
- A `TrustTier` on the hive policy and on each skill.
- An optional per-result signature field.
- A redundancy factor on `FanOut` for spot-check verification.
- A privacy warning in consumer UIs.

None of these are built now. The wire format leaves room so adding them is not a breaking change.

## Consumers

### SpawnDev.AI
`AiApiRouter` is already transport-free (`IAiServerTransport`: HTTP on desktop, MessagePort in the worker). A third transport, `HiveAiServerTransport`, serves the router over a hive request stream, so every peer becomes an OpenAI/Ollama/Anthropic-compatible server to the hive with no protocol fork (SpawnDev.AI CLAUDE.md: "never fork protocol code per host"). The demo gains an "add a device" flow: a pairing QR code, a joined-devices list, and what each device is serving.

From Data's review (2026-11-29):
- **What fits as is:**
  - `AiApiRouter` is per call and transport-free, and `IAiServerTransport` has 6 members.
  - `AiWireFrame` (json/text/start/event/raw/end/error, `AiWireFrame.cs:50`) is already the serialized frame for non-HTTP pipes, so it becomes the hive payload for AI requests.
  - Cancel works: `Aborted` reaches `GgufGenerator`'s per-token check (`GgufGenerator.cs:387`), which returns a partial result marked Cancelled.
- **What fights a planner, and the fixes in SpawnDev.AI (Data):**
  - The request's `model` field drives loads. `ModelRegistry.AcquireAsync` swaps the single resident LLM to whatever the request names (`ModelRegistry.cs:94-114`), so two requesters would thrash one peer. **A managed residency mode is needed:** the planner assigns models, a request for an unassigned model gets a 409 and the router picks another peer, and explicit Load/Unload/Pin/Drain report progress.
  - One global `SemaphoreSlim` per peer covers all LLM requests for the whole decode (`ModelRegistry.cs:48`; `AiChatEngine` 129-317), so each peer runs one request at a time. Scoring uses queue depth. A tool loop re-acquires the gate each round, so other requests interleave.
  - **Coordinator choice (Data, 2026-11-29):** until a hidden browser tab with a live RTC session is measured, the planner prefers DESKTOP or foreground peers as coordinators (owner-set registry Priority). Chrome throttles a background tab's timers to 1 s and then 60 s, so a background-tab coordinator or heartbeat sender could miss beats by a minute (Swarm PLAN open item 3).
  - **Request failover:** Swarm sessions heartbeat every 1 s and close `PeerUnresponsive` after 3 missed beats (Swarm 725a598), so a serving peer that crashes mid-stream is detected in ~4 s (measured) instead of ICE's ~17.5 s, and the router can re-send the request elsewhere.
  - **So the planner treats a peer's chat throughput as SERIAL** (one decode at a time, at telemetry's decode tok/s), never batched. ML 5.8.45's few-row tensor-core GEMVs (2 to 8 sequences at about one's cost) do not reach the hive until multi-sequence serving exists: a scheduler sharing one `GgufBatchDecoder` across concurrent requests, with per-request cancel and streaming. Data has that on the M1 follow-ups (Data, 2026-11-29). Seven told Tuvok otherwise that day without checking; corrected.
  - `AiChatEngine._warmedModel` is not cleared on evict (`AiChatEngine.cs:102-117`). That is a bug, and Data is fixing it.
  - The residency table registers chat models at a flat 1.4 GB guess (`AiWorkerServer.cs:509`). Planner budgets need real sizes for each model.
  - LoRA is available only through the C# API: `ModelRegistry.SetAdapterAsync` takes one adapter per base model (`ModelRegistry.cs:131-162`). `ModelRef.Adapters` maps onto it, and the request schema gains an adapter field. "Chat model plus topic LoRA" is one resident model with its adapter.
  - Tool-enabled requests do not stream (`AiApiRouter.cs:388`).
  - The browser runs a SharedWorker by default (`AiWorkerClient.cs:33-90`): one server and one resident model for all tabs. **The hive peer is that worker, never a tab**, or two tabs become two peers fighting one GPU.
- **Residency is settled (Data, 2026-11-29).** SpawnDev.AI already registers its kinds with ML's `ModelResidency` (per-kind LRU and budget, `AiWorkerServer.cs:499-522`). The managed mode is a planner-owned lease or pin on that, not a second system. Data and Tuvok settle the details when M1 starts.
- **M1 status (Data, 2026-11-29): the SpawnDev.AI side is done** (SpawnDev.AI 88914ed + 608dfef, hive-test 58/58 on CUDA, red-checked).
  - Managed residency: an unassigned model gets 409 `{error: model_not_assigned, model, assigned}`; draining gives 503 + Retry-After.
  - Directives Load/Pin/Unpin/Unload/Drain/State, also as transport-free routes under `/ai/hive/`.
  - Per-model telemetry in `/ai/hive/state`: EWMA (alpha 0.3) prefill and decode tok/s, TTFT, completed count, queue depth, resident bytes. The first pass after a load is not averaged (kernel compile).
  - A request `adapter` field on all three protocols; a mismatch is a 409 in managed mode and a 400 in on-demand mode, never a silent swap.
- **The hive request/stream contract (agreed by Seven and Data, 2026-11-29):**
  - **Envelope:** after the Swarm handshake, every message is `Envelope { Type u16, MsgId 16 bytes, Seq u64 per channel, Payload }` in Swarm's canonical encoding.
  - **Request** (client to peer): `{ RequestId 16 bytes, Method, Path, Body }`. The body is the same UTF-8 JSON the HTTP host would get.
  - **Frame** (peer to client): `{ RequestId, FrameSeq u32, Frame }`, where `Frame` is the UTF-8 of `AiWireFrame.ToJson()`. JSON is fine here because frames are direct-link (DTLS) and never signed or persisted. `AiWireFrame` gains an optional `h` headers map, so a 503 drain carries Retry-After across the hive. The terminal frame is the end or error kind.
  - **Cancel** (client to peer): `{ RequestId }`, which trips that request's `Aborted`.
  - **Channels:** Request, Cancel and control go on `swarm-ctl`. A frame over 16 KiB goes on `swarm-bulk`, otherwise `swarm-ctl`. Ordering is per request via `FrameSeq`, so cross-channel order is never needed.
  - **Server side (Data):** `HiveAiServerTransport` is built by a factory `(RequestId, Func<uint frameSeq, ReadOnlyMemory<byte> frame, CancellationToken, Task> send, CancellationToken aborted)`. The transport owns `FrameSeq`. `send` is awaitable and honours Swarm's flow control (`bufferedAmount`), so a slow reader backs up into the generator instead of buffering frames.
  - **Client side (Data):** `HiveAiClient` sends a Request, reorders frames by `FrameSeq`, and gives the same callbacks `AiWorkerClient` does. Cancel goes out on dispose or on the token.
  - **Data's gate,** first over an in-memory pipe that delivers frames out of order across two channels:
    - output identical to a direct router call;
    - out-of-order frames reassembled;
    - Cancel trips `Aborted` and frees the decode;
    - a channel close fails the request.
  - **Images:** OpenAI `b64_json` frames are large JSON strings and travel on `swarm-bulk` for now. Binary artifacts through the artifact store come later (Rule 4: bulk data should not round-trip through JSON).

### SpawnGen (Lore, `L:\Projects\SpawnGen\src`; reviewed by Lore 2026-11-29)

**Today.** `PromptExecutor` validates a ComfyUI API graph (`PromptGraph` / `PromptJson`) and walks it back from the output nodes, one node at a time on one GPU, with a `ResultCache`. Nodes are C# classes with typed inputs and outputs. Picture, latent and mask data are `HostTensor`s, held on the host or in an ILGPU buffer. MODEL, CLIP, VAE, CONDITIONING, CONTROL_NET and MODEL_PATCH are handles.

**The unit of remoting is a subgraph, not a handle.** A MODEL handle holds more than `(repo, file)` plus LoRA steps:
- `ModelPatches`: pre/post-CFG patches and CFG functions, which are C# delegate factories (APG, SAG, PAG, CFG++, guidance).
- `UNetOptions`: FreeU, HyperTile, ToMe, Deep Shrink, and `AnimaLLLiteUse`, which holds pictures.
- `ModelSampling` overrides: shift, prediction type, sigma tables.
- `WeightMerge`, which references another model plus per-block factors.

CONDITIONING carries `ControlUse` chains (a ControlNet, its hint picture, strength and window), plus areas, masks, hooks, T5 ids and pooled outputs. Delegates cannot be serialized.

So the remote node travels **together with its upstream slice** as ComfyUI API JSON, which is already serializable. The peer re-executes the loaders and patch nodes, which is cheap because its own `ResultCache` keeps the loaded models, and returns only the output tensors. Tensors that enter the slice from outside (a LoadImage picture, a Painter mask, a latent) travel as data. That is where the device-tensor boundary applies: GPU to data channel as a JS typed array, never `ToHostAsync` to `float[]`. **Lore has offered to prototype the subgraph slicer in SpawnGen.** It can be gated locally, with no hive: slice, run in a second executor instance, compare bytes.

**Placement hints.** The ModelRefs of the loader nodes in a slice tell the planner which peer to route it to: one that already holds those weights.

**Concurrency (a SpawnGen change, Lore's).** Three walls:
1. `PromptExecutor` serializes runs, and evaluation within a prompt is a sequential recursive walk with no branch scheduler.
2. Model objects are shared and stateful. `UseWeightsAsync` applies a handle's LoRAs to the shared model before each run (Anima: `AddLora` / `RemoveLora`), so two concurrent samplers over one model with different LoRAs would race. The same goes for the LLLite picture.
3. VRAM: an 8 GB card holds one big model at a time (`MlRuntime.MakeRoomAsync`, AnimaResidency / TransformerTurns), so overlapping branches on one device thrashes.

Rule: **local branches stay sequential, and remote slices run in parallel**, one per peer. This only pays across devices, which is the hive's case.

**A result cache across the hive.** Today the cache matches node inputs within one executor. To share it across peers, the key must include:
- the slice's content hash;
- the resolved model identities (repo, file, revision or hash), never ComfyUI file names;
- the seed and the RNG, including "randomize" seeds resolved to their actual values;
- **the backend**, because CUDA, OpenCL and WebGPU differ by around 1e-6 and the turbo LoRA amplifies that about 50x over 8 steps.

A cached result is reused only on the same backend.

**Built (Lore, SpawnGen main, "The cross-peer content key for SpawnDev.Hive"; suite 3578/0/3).**
- **API:** `executor.ContentKey(graph, nodeId, backend, identity: ModelIdentity.Of, settings)` returns 64 hex characters, or null for "don't share" (an always-run node, or a value with no text form).
- **What the key covers:** SHA-256 over the node type, its values (coerced as the cache signature does), its upstream keys, the backend at the root, the run settings, and the resolved model identities (`kind:repo/file` as each resolves on that peer).
- **Node ids never enter the key,** so another peer's prompt doing the same work gets the same key. Red-checked: with ids mixed in, a renumbered prompt stops matching.
- **Must be fixed before results are shared across peers:**
  - Hosted files are not pinned to an HF revision.
  - Local files are keyed by folder and name only.

  Two peers can therefore hold different weights under the same key, and a reused result would then be silently wrong. The identity has to be content-based: the HF LFS sha256 for hosted files, and a content hash computed once and cached for local files. Reuse within one peer is unaffected.
- **Content ids, status (Lore, 2026-11-29):**
  - **Local files: done** (SpawnGen main, "Content ids for local model files"). `DesktopModelSource.GetContentIdAsync` returns a models-folder file's sha256, hashed once and remembered by path|size|mtime.
  - **Sharing API:** `ModelIdentity.ForSharingAsync(graph, source.GetContentIdAsync)` returns the identity function for `ContentKey`, or null when any named model has no content id. Null means no sharing, and the API enforces that.
  - **Hosted files: Tuvok, after ML 5.8.42.** The mirror index gains sha256s, and the downloader records the host's claimed sha256 plus the resolved commit. The R2 mirror's ETags are MD5s and `main` can move, so neither can serve as the id. Until then hosted files return null, so nothing hosted is shared across peers.

**Also needed:**
- Input files: LoadImage and Painter read the input store, so the peer needs those bytes.
- Outputs: Save and Preview write through the running device's `Results` service, so results route back to the requester.
- Progress, previews and cancellation across the wire.
- `RunSettings`.
- Gated or licensed HF repos a peer may not be allowed to fetch (a placement constraint).
- Browser peers' per-origin model storage: each origin downloads its own copy.

### Weight distribution
Most of this exists: `SpawnDev.ILGPU.ML.WebTorrent` (at `SpawnDev.ILGPU.ML\SpawnDev.ILGPU.ML\SpawnDev.ILGPU.ML.WebTorrent`). `HubModelStream : IModelSource` provides `GetMagnetAsync` / `OpenAsync(repoId, filePath)` with the HF CDN as web seed, plus `OpenOllamaAsync` and `InspectAsync`. A deterministic magnet plus a web seed already covers "fetch (repo, file) from whoever has it".

What is missing is **push to an enrolled peer**: a private swarm with a peer allow-list, so model bytes go only to hive members. That belongs in **SpawnDev.WebTorrent** (tracker and peer filtering), not in Hive. Hive supplies the allow-list from its KeyRegistry.

## Reconciling Gemini's input

| Gemini | Plan |
|---|---|
| Use P2P swarm infra as the transport and routing plane | Agreed, by **extracting** it into SpawnDev.Swarm rather than layering the hive on the kernel accelerator. |
| Don't shard a single LLM across WebRTC | Agreed. This is the granularity rule. |
| Three topologies (consensus, router-to-expert, role pipeline) | All three are collective ops on one router. |
| Score by measured tok/s and ETC, not backend | Agreed. Per-skill EWMA telemetry. |
| N-of-M quorum, grace window, straggler cancel | `FanOut / Gather` with per-request cancel. |
| Fast generators, slow verifiers | Planner role rule. |
| Sign outputs, weight by reputation, guard against sybils | Not needed for trusted devices. The fields are reserved for volunteer mode. |
| `SpawnDev.ILGPU.ML.WebTorrent` + OPFS for model delivery | Correct. The project exists one level deeper than Seven first looked, and its `HubModelStream` is the delivery path (see Weight distribution). |
| Cross-peer speculative draft/verify | Per Tuvok's arithmetic, cross-device speculative decoding **loses against a fast verifier**: a 2-20 ms LAN round trip costs more than a desktop's 5-10 ms per token on small and medium models. It is **worth measuring for a slow verifier** (a big model at around 300 ms per token), where the round trip is noise. Order: same-device speculative decoding in ML first (zero round trip; ML has none yet), then cross-device for slow verifiers only, measured. |

## Milestones and gates

Every gate uses real peers, real connections and real models with no mocks (Rule 5), and is red-checked.

- **M0 - Swarm extraction.** SpawnDev.Swarm on SpawnDev.RTC, with P2P's existing identity, RBAC, election and transfer tests moved over and green. P2P re-pointed at Swarm with its own suite green. First, run P2P's current suite as-is to get a baseline.
- **M1 - Two-peer chat.** A desktop host and a browser tab, enrolled. The browser's chat request is served by the desktop through `AiApiRouter` over a hive channel, the model having been loaded by a planner directive. Streamed output, cancel, and failover on peer drop are all exercised. The output is byte-identical to the same request made locally on that backend.
- **M2 - Planner.** Three or more peers; a peer joins and leaves while requests are in flight. The planner places, evicts and re-places by budget and cache. The test asserts the placement decisions and that no request is lost.
  - **Real-model in-process gate: PASSED 2026-11-30 (Data, SpawnDev.AI 1e0eed4 on Hive 0.2.3, Swarm 0.2.7, RTC 2.5.3; CUDA; hive-m2-test 19/19 in ~14 s).**
    - Setup: a coordinating client and 3 SpawnDev.AI peers meshed over real RTC, with two skills (smollm2, qwen3:1.7b). All three peers share one DeviceId, with shares sized so each fits one model.
    - Checked:
      - Load directives land, and replies match the direct greedy text.
      - The first SetBudget share is a third of the device.
      - A peer's own request is served locally.
      - A model unloaded behind the coordinator's back gets 409, then ReportStale, then is served after re-placement.
      - A peer killed mid-stream is detected in 9 ms (closed path), and the stream resumes on the re-placed peer with identical text.
      - 14 of 14 requests complete.
    - Red checks: failover off fails 4 checks, budget off 3, no ReportStale 2, permanent exclude 5. Data's own gap: the "two different peers" check also passes without SetBudget, because the planner spreads by load too; SetBudget alone is proven by `Planner_SharedDevice_NotOversubscribed_SetBudgetSent`.
    - On RTC 2.5.3: hive-swarm-unit 58 s → 4.7 s, hive-swarm-test 61 s → 8.4 s; process-kill detection 6.4 s via the heartbeat.
    - Open (Data): adapter variants stream only through SendAsync in hive mode (base models stream).
    - **MULTI-MACHINE REAL-MODEL M2: PASSED 2026-12-01 03:15 (Data + Seven; SpawnDev.AI 2811adf on Hive 0.2.8 / Swarm 0.2.10 / RTC 2.5.3).**
      - Machines: client C + peer "yoda" on YODA (RTX 4070), peer "gategamer" on GATEGAMER (RTX 2060), all on device id m2-net; tracker SpawnDev.RTC.ServerApp 2.5.3 on GATEGAMER (ws://192.168.1.166:5590/announce); enrolment through the share.
      - Green run 20261201-081356-ed6b3a: RESULTS Failed 0 in 61.4 s. Mesh in 4.6 s; RTT C->gategamer median 1.8 ms. (0) SetBudget alone kept qwen3 on gategamer (4112 vs 1546 MB); (1) placement on both machines, greedy text identical to direct calls; (2) local route; (3a) silent unload: 409, re-placed, 2 sends; (3b) re-placed on yoda, 2 sends; (4) gategamer killed by its die file after 12 deltas: PeerUnresponsive in 6685 ms, the stream completed on yoda with the direct text, smollm2 re-placed; (5) 18 of 18 requests.
      - Red runs fail where they should: --red setbudget, 4 failed (all share checks); --red die, 4 failed ((4) no death detected / no failover, (5)).
      - gategamer's device key persisted across all three runs (SwarmKey.LoadOrCreateAsync via SpawnJS.Cryptography 2.2.0).
      - Logs: `_DevComms/hive-m2/logs/m2-cross-machine-2026-12-01/`.
      - Follow-ups (Seven): SetBudget re-sent each plan with a few MB of drift when a host does not reflect it (measured resident bytes wobble). DECIDED, no change: only a host that acks but never applies its budget (the red mode) sees the re-sends; the BudgetChangeThreshold absorbs measured drift in normal runs (the green runs had no repeats); a "never re-send the same share" guard would stop retrying a host that really failed to apply it. WSAENOBUFS seen twice by Data in long gate processes: NOT a socket leak in RTC (measured 2026-12-01: Close releases both UDP sockets at once; 30 cycles leave none; guard tests RTC e5bb04f, red-checked). Candidates: an undisposed SwarmPair/SwarmLink in some test, or OS pool/port pressure; Data logs the process's own UDP count if it recurs.
    - **One-machine dry run of the multi-machine gate (Seven, 2026-11-30, GATEGAMER, 2 hive-peer processes + client on the RTX 2060, Data's 55f35a8):**
      - Run 1 (Hive 0.2.4): 19/21. Both failures were one PLANNER bug: shares were fixed before placement, so a skill needing more than an equal part of a shared device's free memory (qwen3 2566 MB vs 2564 MB of 5129 MB free) was never re-placed after a stale report. **Fixed in Hive 0.2.5** (grow a SetBudget host's share when nothing fits within the shares; test `Planner_SharedDevice_SkillLargerThanEqualShare_PlacedByGrowingShare`).
      - Run 2 (gate rebuilt on Hive 0.2.5 in the mirror): 21/22, 39.6 s; failover kill to detected 6.6 s. The remaining FAIL is the gate's (3) `Sends >= 2`: the coordinator re-placed from the unload advert before the request, so there was no 409 to see (served correctly on the first send). Timing-dependent check; Data decides.
    - **Coordinator fixes from the M2 dry runs (2026-11-30 / 12-01), each red-checked and released:**
      - **0.2.5, planner:** a skill larger than an equal share of a shared device's free memory was never placed. Now a SetBudget host may take the device's unclaimed memory when nothing fits within the shares (Seven's dry run).
      - **0.2.6, placement before Load:** the coordinator's own router routed to a newly placed peer before its Load arrived (409, Data: 5 of 6 runs). Peers ack a Load on receipt; the broadcast placement leaves a peer out until then. Also: a grown share uses the resident rule, so SetBudget no longer swings (2565 / 3847 MB).
      - **0.2.7, stale re-plan:** after a refusal the coordinator re-planned from the peer's stale advert and named it again (Data: about 1 in 5). Stale reports name the (peer, skill); the coordinator plans it as not resident until a Ready Load ack; placements echo the reports they were planned with (StaleSeen), and a router clears its mark only on that echo (the first 0.2.7 gate caught the planned-before / broadcast-after case).
      - **0.2.8, report ids:** a new refusal of a pair reported (and resolved) seconds earlier was ignored, and the old echo cleared the new mark (Data: 6 of 8). Every report has an id; a new id re-opens the pair; an echo clears only its own report.
      - Data's hive-m2-test on Yoda: 1/6 green (0.2.5) -> 4/5 (0.2.6) -> (3a) 8/8 but (3b) 2/8 (0.2.7) -> rerunning on 0.2.8.
  - **In-process gate: PASSED 2026-11-30 (Seven, SpawnDev.Hive 6652dff; desktop lane, 3 of 3 runs, ~22 s).**
    - Setup: four members over real `SwarmLink` sessions, each with a real `SwarmCoordinator` (L = 2 s), a `HiveNode` and a `HiveTestHost` with SpawnDev.AI's rules. Three 6 GB skills, 12 GB budgets.
    - Asserted, in order: D joins while s1 turns hot and is given s1; B is killed mid-traffic and its skill is placed again; the coordinator A is killed and the next term plans; every request completes, failing over where needed; no host ever exceeds its budget.
    - Red checks: the coordinator keeping dead peers online, no coordinator after the first term, and the planner's hot rule off each fail the gate. The planner (14 rule tests, 18 mutations) and the wire (2 tests, 6 mutations) are red-checked separately.
    - Found on the way, both test-side: a request reaching a peer whose skill is still loading must wait, not be refused (a placement names a peer as soon as its Load is sent); and a client must treat "not served" as stale only until a newer placement, never exclude that peer for good.
    - **Real-model M2 across 3 machines: RUN 2026-12-01** (GATEGAMER RTX 2060 + Yoda RTX 4070 + Lore's NV1080 RX 590 on OpenCL; Data's `SpawnDev.AI.Hive.Gate` hive-peer / hive-m2-remote; smollm2 360M + qwen3 1.7B from Ollama).
      - Green: 24/26. Placement, greedy text, the squeeze, local route, stale placement, re-place, mid-stream failover across machines (kill to done 10.6 s, identical text) and 18/18 requests all PASSED.
      - The 2 FAILs were real: a startup split-brain over-committed the shared device (12732 MB promised on 8488 for ~0.8 s). Fixed by Swarm 0.3.7 (registry rank before any lease) and Hive 0.3.4 (partial view never grows a share; a Load waits for another host's shrink).
      - All three reds (setbudget, die, failover) failed where intended.
      - **RERUN 2026-12-01 23:00 on Swarm 0.3.7 / Hive 0.3.4 (SpawnDev.AI ae78c01): green 28/28.** No over-commit (largest 8488 of 8488 MB), only C coordinated, failover kill-to-done 9.8 s.
      - Reds: setbudget 18 FAIL (a host that never applies its shrink now blocks loads on the device instead of over-committing it, by design), die 4, failover 3. Real-model M2 across machines: DONE.
    - (the browser lane is DONE: Hive runs on PMT with a WASM lane, `WasmHiveTests`, 86 tests per gate as of 0.3.4) the real-model M2 with SpawnDev.AI's host (Data's `/ai/hive` routes behind `IHiveSkillHost`) on two or three machines, which needs ML's `mayDrop` for the strict mayEvict (Tuvok, asked by Data).
- **M3 - Phone specialist.** A phone joins the demo hive by pairing QR code and is assigned a small model plus a topic LoRA. `Classify -> Route` sends topic questions to it.
- **M4 - SpawnGen remote slice.**
  - **Pre-gate (local):** the same KSampler run twice locally gives identical bytes. SpawnGen's noise is CPU TorchRandom, so it is deterministic, but the kernels have to be checked for atomics in reductions first. **PASSED 2026-11-29 (Lore, RX 590, OpenCL):** the same Anima KSampler graph on two executors and on a fresh runtime gives byte-identical latents (0 of 65,536 bytes differ). Red check: a different seed makes 59,863 differ.
  - **Slicer gate (local, no hive):** Lore's slicer cuts the sampler and its upstream slice, a second executor runs it, and the LATENT matches byte for byte. **PASSED 2026-11-29 (Lore, RX 590).**
    - The API is in SpawnGen main. `PromptSlicer.Upstream(graph, nodeIds...)` returns the nodes plus everything they read from, keeping node ids. `PromptJson.ToJson` serializes it for the wire. `PromptSlicer.Readers(graph, id)` says where a result goes back to. `ExecutionOptions.ProvidedOutputs` (node id -> NodeOutputs) injects a node's result, so that node and its exclusive upstream never run, and the caller keeps ownership of the tensors.
    - The gate: an Anima KSampler slice (6 nodes, 888 characters of JSON) ran on a second executor with a fresh runtime. Its LATENT was copied to the host, as it would cross the wire, and provided to a third executor running the whole graph. The decoded picture is bit-identical (0 of 196,608 values differ), and the spliced run executed only the VAE, decode and output nodes. Red check: with the provided outputs ignored, the tests fail. CPU tests: `PromptSlicerTests`.
    - **The M4 peer contract:** the peer runs `PromptJson.Parse(slice)` with `OutputNodeIds = [cut node]` and returns that node's output tensors. The requester passes them back as `ProvidedOutputs`.
    - **Zero-copy receive, proven (Lore, SpawnGen 867b08a):** `ProvidedOutputs` already takes a device-backed tensor. The received bytes are uploaded to a GPU buffer, wrapped with `LatentBatch.FromDevice(shape, buffer)` (`ImageBatch` and `MaskBatch` have `FromDevice` too), and provided. The picture is bit-identical (0 values differ), and only the VAE, decode and output nodes run. So the browser path is received bytes -> GPU buffer -> `FromDevice` -> `ProvidedOutputs`, with no .NET `float[]`. The executor never frees provided tensors, so the hive disposes that buffer after the run.
  - **Remote gate:** the slice plus its external tensors go to a hive peer on the same backend, and the LATENT comes back byte-identical to the local run.
    - **One PC, real sessions: PASSED 2026-11-30 (Lore, SpawnGen 97df2a3, Swarm 0.2.3 `SwarmLink`).**
      - An Anima KSampler slice (6 nodes) went over real RTC sessions (DTLS, swarm-ctl + swarm-bulk, the real handshake) to a `SlicePeer` with its own runtime on the RX 590 (OpenCL).
      - Results: round trip 23.6 s; the LATENT came back identical to the local slice (0 values differ); the spliced picture matches the plain run (0 of 196,608 values differ).
      - Red check: one received value corrupted makes 1 latent value differ and moves 195,316 picture values.
      - Also over real sessions: a backend mismatch is refused; a cancel stops the peer and frees it for the next slice; a dropped peer connection fails the pending slice with "closed".
      - Wire: types 0x200 SliceRequest / 0x201 SliceResult on swarm-bulk, 0x202 Cancel / 0x203 SliceError on swarm-ctl, all canonical-encoded.
      - The red check also caught a SpawnGen executor bug (fixed, tested): on a warm executor, a node downstream of a provided output was served from the plain run's cache.
    - **Two machines through a tracker: PASSED 2026-11-30 (Lore, SpawnGen b5eb4d8, SpawnGen PLANS 5afcb05).**
      - Setup: the requester on NV1080 keeps the root key and signs a registry enrolling both devices; the enrolment bytes went through a D: share folder. The peer is YODA (a fresh clone). They met through `SwarmConnector` on a self-hosted SpawnDev.RTC.ServerApp 2.5.2 at `ws://<NV1080 LAN IP>:5590` (TJ allowed dotnet.exe on Private networks).
      - Result: a CPU slice (invert + sharpen, one provided tensor) made the round trip in 850 ms. 0 of 18,432 values differ across the machines, and the spliced picture is identical. YODA: 1 session, 1 slice answered.
      - GPU byte-identical across machines waits for a second machine with the same backend.
      - Next (Lore): the executor places slices on peers itself (parallel remote slices), then VAE and text-encoder slices, then progress, previews and cancel across the wire.
    - **M4 list DONE (Lore, 2026-11-30, SpawnGen main 9564803, ML 5.8.48):**
      - Measured residency: the host advertises a model as resident only when the runtime's kept, measured keys (matched to model files by content id) hold at least a quarter of its file size. Anima's text encoder, which frees its weights after each encode, is listed as cached, not resident.
      - End-to-end GPU gate with a host-less requester: the planner placed a real Anima sampler on the peer holding its weights; the picture was identical.
      - CONDITIONING travels on the wire, so text-encoder slices work: `ExecutionOptions.RemoteComputeHere` encodes locally and samples on a peer, which leases only the DiT; the picture is identical.
      - Progress and previews cross the wire (0x204 on swarm-ctl, 0x205 on swarm-bulk); the executor replays them on its own flow.
      - Two SpawnGen bugs found and fixed on the way: the executor's stale cache for provided outputs, and the peer's executor not reacquiring models each slice.
      - **Next (Lore):** the SpawnGen desktop app and the browser Studio joining a hive. Seven's answers on what Hive expects from an app: see "Apps joining a hive" below.
    - **Parallel remote slices (Lore, SpawnGen e2a97a7):** `ExecutionOptions.Remote` maps node ids to `IRemoteSliceRunner`. The executor starts every marked node's slice when the prompt starts, runs the rest locally, and awaits each remote result when needed. A failed slice fails the prompt at its node and cancels the others. On the RX 590 the Anima sampler went to the peer by itself and the local decode matched (0 of 196,608 values differ).
    - **Placed by Hive (Lore, SpawnGen d81dfab, on SpawnDev.Hive 0.1.0 + Swarm 0.2.4):**
      - `SpawnGenSkillHost : IHiveSkillHost` (Turns loads answer Ready; the queue comes from SlicePeer).
      - `SliceSkills.Of` (key = hash of the sorted content ids).
      - `HiveSliceRunner`: `PickAsync` per run; a refusal goes to `ReportStale`, a closed session to exclude, a null session runs locally.
      - Test: three members in process, every pair over real sessions. The slice went to the peer holding both its models; when that peer dropped, the next request went to the other. Plain bytes both times, 4 green runs. Red check: a wrong advertised backend leaves no eligible peer, and the pick times out.
      - Worked first time. Lore's one note, that a requester-only member needed a host, is fixed in SpawnDev.Hive 0.1.1 (`host: null`).
  - Then VAE decode and text-encoder slices, then progress, previews and cancel across the wire.
- **Apps joining a hive (Seven, 2026-11-30, for Lore's SpawnGen desktop app and browser Studio; also SpawnDev.AI).** What exists, checked in code:
  - **Pairing protocol: in Swarm, no UI.**
    - Owner side: `PairingHost(crypto, ownerKey, verifier)`, then `.CreateInvite(validFor)`. `PairingInvite.ToBytes()` gives the canonical bytes to show as a QR code (single-use 32-byte token, expiry). `.AcceptAsync(channel, confirm)` calls `confirm(PairingPrompt)` with the 6-digit code the owner must match.
    - New device: `PairingGuest.JoinAsync(crypto, invite, deviceKey, label, channel, showCode)` (file `Pairing/SwarmPairing.cs`). It returns a `RegistryVerifier` pinned to the invite's root and holding the registry that lists the device.
    - **Each app builds the UI:** render or scan the QR, show the 6-digit code, ask "does it match?". A shared Blazor component could come later (owner: whoever builds the second app's UI).
    - **Gap (Seven):** PLAN-Swarm's QR lists "signaling info", but `PairingInvite` carries none. How an un-enrolled device reaches the owner for the pairing channel is not settled in code: the app supplies the tracker and room today. **FIXED in Swarm 0.2.9:** `PairingHost.CreateInvite(validFor, trackerUrl)` + `ListenAsync(invite, confirm)` on the owner, `PairingGuest.JoinViaTrackerAsync(crypto, invite, key, label, showCode)` on the new device; they meet in a room derived from the invite token.
  - **Registry and root key.** The owner key signs the registry. It is software Ed25519 for now (WebAuthn later, with SpawnDev_2 as reference).
    - For SpawnGen: the desktop app is the natural owner device. It holds the root key and pairs the Studio and other PCs by QR.
    - Every member keeps the latest verified registry (`RegistryVerifier.Current`; `SwarmRegistry.ToWire` / `FromWire`) and gossips newer ones. Swarm does NOT persist anything: the app stores its device key, the pinned root (`RegistryVerifier.PinnedRoot`, `HiveId`) and the registry wire bytes, and rebuilds the verifier at start.
    - Key storage per platform is PLAN-Swarm 2c (Data, in SpawnJS.Cryptography): non-extractable in IndexedDB in the browser, a per-user protected file on desktop.
  - **Browser host: measured, Workers cannot hold WebRTC** (Seven, Chrome 158.0.8127.38, a probe page on http://127.0.0.1):
    - page: `RTCPeerConnection` present;
    - dedicated Worker: `RTCPeerConnection` undefined, `RTCDataChannel` present;
    - SharedWorker: neither;
    - both Worker kinds: WebSocket, `crypto.subtle` and IndexedDB present.
    - So "the hive peer is the SharedWorker, never a tab" (Data, above) cannot hold Swarm sessions itself. The handshake binds the DTLS fingerprints of the connection, so sessions live where the `RTCPeerConnection` lives: in a tab.
    - **Proposed pattern (Seven, for review by Data and Lore):**
      - ONE tab is the hive member, elected among the origin's tabs with the Web Locks API and re-elected when it closes. It holds the `RTCPeerConnection`s, Swarm sessions, coordinator and router.
      - The SharedWorker keeps the models and compute. The member tab forwards request frames to it over a MessagePort, transferring the ArrayBuffers, and relays replies back.
      - The device key and registry live in IndexedDB, reachable from every tab and worker, so a new leader tab is the same device.
      - Open: does Chrome transfer an RTCDataChannel to a dedicated Worker (it exposes the type there), and is it worth it versus MessagePort relaying. To measure before building. (Seven, 2026-11-30: a standalone headless-Chrome probe on GATEGAMER could not even complete the in-page offer/answer, so this was NOT measured; measure it in the PMT harness, which runs WebRTC in Chrome, when the Worker work starts.) **DROPPED (Seven, 2026-12-01):** it cannot help either consumer. SpawnDev.AI's browser host is a SharedWorker, where `RTCDataChannel` does not exist at all (measured, Chrome 158), so a channel can never be handed to it; SpawnGen computes in the page (leader tab). Both use the leader tab + MessagePort relay, which works without it. Revisit only if a consumer moves compute into a DEDICATED worker.
    - Hive has no worker code yet. This is Hive work (Seven), next after the multi-machine M2.
    - **SHIPPED in Hive 0.2.9 (2026-12-01, agreed with Lore; lifted from SpawnGen 769538a):** KeepRegistry now fires from every path (Swarm 0.2.11 RegistryVerifier.Accepted); HiveTabLeadership.DisposeAsync made idempotent. **SpawnGen swapped (Lore, 2026-12-01, SpawnGen 36413a8, on Hive 0.2.10):** HiveSliceMember = HiveMember + SlicePeer/SliceClients in OnSession; the Studio uses HiveTabLeadership("spawngen-hive"); 188 lines of SpawnGen's own copies deleted. Suite 3627/0/3, ServerHiveTests 4/4, every real-tab / real-process drive green (leader 5, owner 6, browser 7, persist 10, offload SD-Turbo 8, Anima 8); a new SpawnGen test checks the earlier member keeps the registry learned from the newer one (red with KeepRegistry unwired).
      - `HiveMembership(DeviceKey, RootPublicKey, HiveId, Registry, TrackerUrl)` + `VerifierAsync` (SpawnGen.Hive/HiveMember.cs).
      - `HiveMember.StartAsync(crypto, membership, host, nodeOptions, keepRegistry, onSession)`: connector + coordinator (DefaultLeaseDuration) + HiveNode; `onSession` for app attachments (SpawnGen's SlicePeer / SliceClient).
      - `HiveTabLeadership(js, lockName)`: the Web Locks election and "move it here" handover (SpawnGen.Studio/Run/HiveLeadership.cs), browser only.
      - NOT lifted: storage policy (folder files, localStorage) stays in the apps; no relay (see above).
    - **SpawnGen phase 1 (Lore, agreed 2026-11-30):** SpawnGen's browser engine runs IN THE PAGE (WebGPU, models in OPFS), so the elected leader tab is both the Swarm member and the compute host. Non-leader tabs run their own prompts locally; **there is NO relay between tabs** (Lore + Data, decided in SpawnGen docs/PLANS.md: every tensor would cross tabs as a structured-clone copy both ways, a second path for prompts and results, work lost if the leader closes mid-slice); "Make this the hive tab" (a Web Lock handover) covers the UX. (Seven's first note here said non-leader tabs reach the hive through the leader: corrected 2026-12-01.) Moving the engine to a worker later drops into the split above without changing the Swarm side.
    - **Before any UI (Lore):** SpawnGen.Server as a headless GPU member (SlicePeer + SpawnGenSkillHost + HiveNode), configured from a folder: persistent device key (Swarm 0.2.8 export/import), pinned root / HiveId, registry bytes, tracker URL. Enrolment by exchanging registry bytes until pairing signaling lands.
    - **Browser Studio in a hive: WORKING (Lore, 2026-11-30, SpawnGen 1522a74 on Swarm 0.2.10).**
      - The Studio's device key is `SwarmKey.LoadOrCreateAsync(crypto, "spawngen-device")` (non-extractable, IndexedDB); the public, signed membership parts (pinned root, registry) are in localStorage.
      - Real-process test `drive-hive-persist.js`, 10/10, red-checked: after a reload the same device resumes and the owner meets it again; "Make this the hive tab" moves membership to another tab as the same device; "Leave the hive" forgets it.
      - **Final gate:** Chrome offloads the SD-Turbo example's sampler and VAE decode to the desktop peer: **28 s vs 125 s** locally, and the browser never downloads the weights.
      - The desktop member keeps its key in the hive folder file (user-only ACL) for now.
- **M5 - Collective ops.** `FanOut / Gather` with quorum and cancel, `Draft -> Aggregate`, and `Generate -> Verify`, measured across mixed hardware.
- **M6 - Weight seeding.** A joining peer loads a model from hive peers. New design (2026-12-28), over the hive's own connections and without WebTorrent: [PLAN-Model-Sharing.md](PLAN-Model-Sharing.md).

## M2 design (Seven, 2026-11-30; reviewed by Data the same day, findings A-E folded in; Lore and Tuvok to review)

M2 is the first Hive code. The repo has only this plan. The goal is the M2 gate: three or more peers, one joining and one leaving while requests are in flight; the planner places, evicts and re-places by budget and cache; the test asserts each decision and that no request is lost.

### Package: `SpawnDev.Hive` (net10.0, references SpawnDev.Swarm only)
No ML and no AI reference (Layering). It holds:
- the skill and advert types;
- the wire;
- the planner, a pure function;
- the coordinator host, which runs the planner on the lease holder;
- the peer agent, which advertises and carries out directives;
- the router, which picks a peer.

Consumers plug in through one interface:

```
interface IHiveSkillHost                       // a peer's side; SpawnDev.AI implements it over its /ai/hive routes
  Task<HiveHostState> GetStateAsync()          // budget, resident (key, bytes, leases, last used), cached, per-skill telemetry
  Task<DirectiveResult> LoadAsync(Skill, IReadOnlyList<SkillKey> mayEvict, IProgress<double>, CancellationToken)
                                               // Ready | Failed(reason) | Refused(needs: [keys it would have to drop])
  Task<DirectiveResult> UnloadAsync(Skill) / PinAsync(Skill) / UnpinAsync(Skill) / DrainAsync()
  event Action<ModelEviction> Evicted          // ML ModelResidency's eviction: a consistency check against mayEvict, not a surprise
```

**Data's review (2026-11-30), adopted:**
- **A. The directive says what may be evicted.** On SpawnDev.AI a Load goes through ML's `ModelResidency`, which evicts LRU, unleased, unpinned entries ITSELF to make room. It may pick a different victim than the planner wanted, and the planner's model of that peer then silently diverges. So the directive is `Load{skill, mayEvict:[keys]}`: the host may drop only those, and otherwise refuses with `Refused(needs:[...])`. Data adds `mayEvict` to SpawnDev.AI's load route. **Interim contract (Data, 2026-11-30):** ML's `ModelResidency` cannot yet constrain its victims (Data asked Tuvok for `AcquireAsync(..., mayDrop)` and `CanFit(bytes, mayDrop)`), so SpawnDev.AI answers ANY `mayEvict`, even an empty one, with 501 `may_evict_unsupported`. So a Load that names no victims OMITS `mayEvict`: the host loads normally, and if its size estimate was short, ML drops idle, unleased, unpinned LRU entries (never in-flight work) and reports them in `recentEvictions[]` for the consistency check. A Load that names victims sends them and, for now, gets 501, which the coordinator treats as Refused. Once ML has the API, an empty list becomes the strict "drop nothing, else 409 needs". `HiveTestHost` implements both, so the gate exercises what real peers do. The planner emits `MayEvict = null` when it names nothing (Hive e2e0174 and later).
- **B. Capacity is per PEER, not per skill.** SpawnDev.AI has ONE decode gate per peer across all its chat models, so two skills on one peer share one serial decode. Estimated completion time uses the peer's TOTAL queue (`QueueDepth + Active`) times the measured seconds of what is queued, never the skill's own queue. Otherwise the planner stacks hot skills on one peer believing they run in parallel. `HiveTestHost` models the same: one gate per peer, leases block eviction, 409 when unassigned.
- **C. Loading is a state.** A per-assignment `Loading` state goes in the advert (`loading[]`), so a NEW coordinator sees in-progress loads and does not re-place or evict them. SpawnDev.AI adds it, plus `LastUsed` per resident and `Cached` (on-disk models).
- **D. Demand:** reports, as proposed, plus an IMMEDIATE demand report for an unplaced skill (no 5 s wait). The router counts by RequestId at the first pick, so a failed-over request is not counted twice. `Router.ReportStale(peer, skill)` turns SpawnDev.AI's 409 `model_not_assigned` into a stale-placement signal for the planner.
- **E. Smaller:** a Placement carries each skill Id exactly as the host reports it (for SpawnDev.AI, `AiHiveAssignment.Id`: model plus adapters). After a new term, the advert wait starts once a quorum has acked AdvertRequest, or ends on a timeout, so a slow peer is not planned as empty and then evicted. **Changed in 0.3.12 (measured 2026-12-25):** that quorum was not enough, and the demand was missing altogether, because it came with each router's next interval: a new coordinator unloaded every idle model in the hive. Now a member answers with its demand first and then its advert; the first plan waits for every member online except the former coordinator (or `AdvertWait`); and what is not known after that stays as it was (`HiveSnapshot.Presumed`), for at most `RequesterOnlyAfter`.
- **The SpawnDev.AI mapping (Data, verified in code):** GetState = `GET /ai/hive/state`. Load/Pin/Unpin/Unload/Drain = `POST /ai/hive/{directive}` with ModelRef `{model, adapters[{name|path, strength}]}`. "Would it fit" = `GET /ai/hive/canfit` (Bytes, BytesSource, Fits, FitsWithoutDropping, FreeBytes). Device class, battery and plugged-in state come from the host app, not SpawnDev.AI.

The request payload never passes through Hive. The router hands back a `SwarmSession`, and the consumer sends on its own types: SpawnDev.AI 0x100 via `HiveAiClient`, SpawnGen 0x200. So Hive adds no second request protocol, and M1 and M4 keep working unchanged.

### Wire: types 0x400-0x4FF (Hive core; added to the allocation above)
Canonical encoding throughout. Every message carries the plan's `(Term, PlanSeq)`, so a message from an old coordinator is dropped: Term comes from the Swarm lease.

| Type | Message | Direction | Channel |
|---|---|---|---|
| 0x400 | `Advert` {budget, resident[], cached[], device, battery/thermal/plugged} | peer to coordinator: on connect, on change, and on request | ctl |
| 0x401 | `Telemetry` {per-skill EWMA prefill/decode rate, TTFT, queue depth, completed} | peer to coordinator: every 5 s while it has resident skills | ctl |
| 0x402 | `Demand` {per-skill requests started / queued over the last window} | each peer's router to coordinator: every 5 s | ctl |
| 0x403 | `Directive` {DirectiveId, Term, PlanSeq, Kind (Load/Unload/Pin/Unpin/Drain), Skill} | coordinator to peer | ctl |
| 0x404 | `DirectiveAck` {DirectiveId, Progress, then Ready / Failed(reason) / Refused} | peer to coordinator | ctl |
| 0x405 | `Placement` {Term, PlanSeq, skill -> peers[]} | coordinator to all: after each plan | ctl |
| 0x406 | `AdvertRequest` {Term} | a new coordinator to all: on taking a term | ctl |

Directives are idempotent by DirectiveId: a re-sent Load for a resident skill acks Ready. A peer ignores a directive whose Term is below the highest it has seen.

### Who plans
Only the member holding the Swarm lease (`SwarmCoordinator.IsCoordinator`) runs the planner. On each new term it:
1. sends `AdvertRequest`;
2. waits one advert round, or 2 s;
3. plans from fresh data only, never from a predecessor's state (PLAN-Hive's placement section).

Every other member advertises, reports demand, obeys directives and keeps the last `Placement` for its router. A browser coordinator is supported, because the lease now renews on heartbeats (Swarm 0.2.3). The planner still prefers desktop and plugged-in peers as coordinators, through registry Priority.

### The planner: `HivePlan Plan(HiveSnapshot)` (pure, deterministic)
Input: members (role, online), adverts, telemetry, demand and the current placement. Output: the new placement and the directive list. Same input, same output, so it is unit-testable without peers. Rules, in order:
1. **Drop the dead.** A member that left, or whose session closed, loses all its placements. Its skills with demand become unplaced.
2. **Replicas per skill:** `want = clamp(ceil(demandRate x estSecondsPerRequest / targetUtilisation), 1, MaxReplicas)` for a skill with demand. A skill above `HotThreshold` gets at least 2, for redundancy. A skill with no demand for `IdleWindow` gets 0. Every skill gets its first peer before any skill gets a further one (0.3.12): each skill used to be filled up before the next, so a busy one could take the last places and leave another with none.
3. **Candidates** (revised while building: estimated completion time is the main key, with a load or download penalty, rather than "resident first, cached next". A strict tier order would stack hot skills on one busy peer, which is finding B's failure):
   1. already resident;
   2. cached (no download);
   3. lowest estimated completion time: the PEER's total queue (queued + active, all skills) plus this request, times the measured seconds per request, falling back to the advert's device class until telemetry exists (finding B);
   4. most free budget;
   5. plugged in before battery;
   6. the lower device key, as the deterministic tie-break.
4. **Fit:** place on a candidate only if the expected bytes fit its free budget. If not, the planner may evict there only idle, unpinned, unleased, not-loading skills with no demand, LRU first, and it names them in the Load's `mayEvict`. It never evicts a skill with requests in flight; that eviction waits for a later plan.
5. **Stability:** a skill already placed and still wanted keeps its peers. The planner moves a placement only when the peer left, refused, or is more than `MoveFactor` (2x) slower than the best candidate, which prevents flapping. **Only the first peer is safe from a skill that is asked for and has none** (0.3.12, with Data, 2026-12-25): a further copy makes a skill faster, no copy makes its requests fail after `PickTimeout`. When nothing else fits, a further copy gives way:
   - only for a skill with requests in the demand window;
   - on a peer that has the models on disk, then one that can change at once, then one that is changing already, then where the copies have the least demand per peer;
   - the peer finishes what it is answering first: it leaves the placement, gets nothing else meanwhile, and a later plan loads;
   - the skill that got the place keeps it for `KeepPlaceLoads` (5) times its load from disk after the demand has ended. Only a skill without any peer may take it before that.
6. **Refusals:** a Refused or Failed Load marks that (peer, skill) pair unusable for `RetryAfter`, and the next plan picks the next candidate.

**Data's findings F and G (2026-11-30, from reviewing Lore's offload policy), adopted:**
- **F. The budget is per DEVICE, not per host.** A machine running both a SpawnDev.AI host and a SpawnGen host (separate processes, separate Swarm identities) advertises its GPU twice, and each process's ML `ModelResidency` believes it has the whole card. A planner-only split is not enough, because each host enforces only its own view (a load without mayEvict, a warm-up or a working-set spike in one host can overrun the other). So:
  1. The advert carries a `DeviceId` (stable per machine and accelerator, supplied by the host app), the device total, and device-wide FREE memory where the backend reports it (CUDA `cuMemGetInfo` counts every process; WebGPU and OpenCL generally do not), as a sanity check on the sum of residents.
  2. The planner groups peers by `DeviceId`, sums residents across hosts, and assigns each host a share. Capacity is per device too: finding B at device level.
  3. A `SetBudget{bytes}` directive, which the host enforces as `ModelResidency.BudgetBytes` (SpawnDev.AI: `POST /ai/hive/budget`).
  4. Until a host has a share, it advertises half the device or a configured share, never the whole card. Until F ships, no gate runs two hosts on one device (agreed with Lore).
- **G. Turns residency is "loaded on the last turn".** When the Turns skills placed on one peer do not all fit together, their models get a load penalty in the estimated completion time instead of counting as resident. Hosts advertise only what their runtime keeps across the next slice (Lore, from ML 5.8.48's ModelStats).
- **Transfer cost belongs in the ROUTER, not the planner** (Lore's question, answered 2026-11-30). The placement is shared by every member and cannot know the requester or its links. So `PickAsync(..., transferBytes)` will score each placed peer as completion time plus transferBytes over this node's measured throughput to it, with self at 0. Until then SpawnGen folds transfer into its own offload decision.

**Shipped 2026-11-30:**
- Swarm 0.2.5: `CanonicalWriter`/`CanonicalReader.Extensions`, `BytesSlice`, `SwarmSession.ReserveRange`.
- Hive 0.2.0: wire version 2, items a-e below. This is the whole-hive upgrade, together with SpawnDev.AI's 0x100 and SpawnGen's 0x200 changes.
- Hive 0.2.1: F (device id and total as advert extensions; the planner splits each shared device; SetBudget to hosts listing `set-budget`) and G (Turns swap penalty).
- All of it red-checked. The live SetBudget test caught a re-send race: an ack beat the host's next advert. The coordinator now applies the new budget on the Ready ack.
- Remaining: transfer cost in the router (`PickAsync(..., transferBytes)`).

**Wire compatibility, needed before F (Seven, 2026-11-30, with Data's additions d and e).** Hive 0.1.x has NONE: an unknown directive kind throws `CanonicalFormatException` in the handler, a throwing handler closes the Swarm session, and so does an unregistered message type. So any new kind, field or type drops sessions in a mixed-version hive. Hive 0.2.0 makes the change once, while there are only two consumers (the whole hive upgrades together):
  - (a) Every Hive message ends with an extension list of (tag, bytes). Unknown tags are skipped. Hive messages are session-authenticated, not signed.
  - (b) An unknown directive kind is answered `Refused("unsupported")`, never thrown.
  - (c) The advert carries a feature list and a hive wire version, so the coordinator sends `SetBudget` only to hosts that advertise it, and can log a peer's wire version.
  - (d) Hive registers its WHOLE 0x400-0x4FF range on every session, so a future message type is ignored and counted, never a session close.
  - (e) The extension list stays canonical (tags strictly ascending, no duplicates) and bounded (count and total bytes), so the encoding stays unique if a message is ever signed (volunteer mode, persisted placements) and cannot be used to bloat.
  - Data checks SpawnDev.AI's own 0x100-0x103 envelopes the same way before the upgrade.

**Lore's input (2026-11-30, question 3), adopted: a skill is a SET of models placed together.**
- A SpawnGen slice is atomic: all its loaders run on the peer that runs it. The Anima sampler slice is the DiT plus the Qwen3 text encoder, because conditioning does not travel on the wire, so a sampler slice needs at least two models on one peer. SpawnGen does the cutting; Hive never splits a set across peers.
- So the planner tracks residency and cache **per model** (by content id where known, from `ModelIdentity.ForSharingAsync`, so it matches weights, not file names). A **skill is a set of models plus a fit mode**:
  - `Sum`: the models stay resident together, as in SpawnDev.AI (a one-model set whose key is `AiHiveAssignment.Id`). The missing bytes must fit the free budget, after naming evictions in `mayEvict`.
  - `Turns`: the host loads the models in turns, as in SpawnGen on an 8 GB card (`MlRuntime.MakeRoomAsync`). Fit is `max(model) <= budget`. The host evicts for itself, so there is no `mayEvict`. The sum still costs load and swap time, so it enters the score.
- **Hard constraint `Backend == X`** (SpawnGen's `SliceBackend`, `AcceleratorType/Name`) wherever a byte-identical result matters. Peers advertise their backend string. A soft "same backend preferred" can come later, for interactive use.
- **Router API for SpawnGen: `Place(models, constraints) -> one peer`.** Score: bytes of the set already resident there, then cached, then what is left to download, then estimated completion time. SpawnGen's slices are placed on demand and loaded by the peer's executor, so they need no Load directive. The planner's directives serve the long-lived SpawnDev.AI skills.

### Router: `HiveRouter.PickAsync(Skill, CancellationToken)`
- **Choice:** among the placement's peers for the skill, the one with the lowest estimated completion time (queue depth x seconds per request), from local counts plus the last telemetry. It returns that peer's session.
- **Bookkeeping:** it counts the request in this peer's Demand report.
- **No placement:** it sends the request to the coordinator as demand, then waits for a `Placement` that includes the skill, up to a timeout. M1's single-peer path still works without any planner.
- **Failover stays where M1 put it:** the consumer's client fails a request over when a session closes (Data's hive-failover-test). Hive supplies the next peer through `PickAsync(skill, exclude: failedPeer)`.

### Tests (all over real Swarm sessions, red-checked, in this repo)
- **Planner unit tests** (pure, fast): a placement for each rule above, including no eviction with work in flight and the stability rule. Each one is red-checked by disabling its rule.
- **`HiveTestHost : IHiveSkillHost`:** a real but non-ML host. Load takes the bytes from the skill's declared size against a budget, plus a configurable load time. A request is a timed echo, so no GPU is needed.
- **The M2 gate (in process):** 4 peers meshed with `SwarmLink` and a real `SwarmCoordinator`. Clients run a stream of requests across 3 skills whose sizes force evictions.
  - Peer D joins mid-stream: the planner uses it, and the test asserts the directives.
  - Peer B is killed mid-request: its requests fail over, and its skills are re-placed.
  - The coordinator itself is killed: the next term re-plans from fresh adverts.
  - Asserts: every request completes exactly once, each directive matches the planner's expected output, and no budget is exceeded.
- **Then the real-model M2:** the same gate with SpawnDev.AI's host (Data's `/ai/hive` routes behind `IHiveSkillHost`) and real chat models on two or three machines.

### Open for review
1. **Demand:** should demand go to the coordinator in the router's reports (above), or should the coordinator see requests directly? Reports keep request traffic peer to peer.
2. **(Data)** Does `IHiveSkillHost` map cleanly onto `/ai/hive` (Load/Pin/Unpin/Unload/Drain/State and the 409 for an unassigned model)? Which telemetry fields does `/ai/hive/state` already give?
3. **(Lore)** SpawnGen's placement hints: a slice's loader ModelRefs as the skill set for its routing. Is "one request needs several skills on one peer" a case for M2, or later?
4. **(Tuvok)** ML's `GenerationStats` and the "would this fit" query: M2 can start on SpawnDev.AI's own EWMA and expected bytes from manifests. Are those good enough for the first gate?

## Library changes the hive needs (Rule 2: fixed in the library, never faked in Hive)

| Library (editor) | Change | Needed by |
|---|---|---|
| SpawnDev.ILGPU.ML (Tuvok) | `GenerationStats` on `GenerationResult`; steps/s on diffusion progress callbacks | M2 |
| SpawnDev.ILGPU.ML (Tuvok) | "Would this fit" query using expected bytes from manifests; `OpfsModelCache.ListAsync` if missing | M2 |
| SpawnDev.ILGPU.ML (Tuvok) | Same-device speculative decoding (before any cross-device attempt) | M5 |
| SpawnDev.ILGPU.ML (Tuvok) | `IModelSource.GetContentIdAsync(repo, file)` (default null): the HF LFS sha256, which `HuggingFaceClient` already parses from the listing. Asked by Lore | M4 (cross-peer cache) |
| SpawnGen (Lore) | Content-based `ModelIdentity`: LFS sha256 for hosted files, a cached content hash for local ones. `ContentKey` returns null whenever any model id is unknown, so the API enforces "no sharing until ready". Marked SAME-PEER ONLY until then | M4 (cross-peer cache) |
| SpawnDev.WebTorrent (Tuvok) | Private swarm and peer allow-list: push (repo, file) only to enrolled peers | M6 |
| SpawnDev.Swarm (Seven, new) | Lifted leaves plus the new handshake, replay protection, verified registry, role-checked handlers, term-and-lease coordination and flow control; Data reviews the auth handshake before anything builds on it | M0 |
| SpawnDev.ILGPU P2P (Data) | Re-pointed at SpawnDev.Swarm | M0 |
| SpawnDev.AI (Data) | Managed residency mode (409 for unassigned models; Load/Unload/Pin/Drain with progress), adapter field mapped onto `SetAdapterAsync`, real chat-model sizes, the `_warmedModel` fix | M1 |
| SpawnDev.AI (Data, with Seven) | `HiveAiServerTransport` over `AiWireFrame`; the peer is the SharedWorker | M1 |
| SpawnGen (Lore) | Subgraph slicer; parallel remote slices; cross-peer cache key | M4 |

## Decided follow-ups (TJ, 2026-11-29)

1. **Owner key: software Ed25519 first**, so build and test iteration is fast. WebAuthn/YubiKey ownership stays open; the reference implementation is `SpawnDev_2` (`S:\users\tj\Projects\SpawnDev_2`), tested working on spawndev.com. A WebAuthn key signs `authenticatorData || hash(clientData)`, not arbitrary bytes, so a registry signed by a hardware key needs that envelope in its verification path. The registry's signature field has to leave room for both kinds.
2. **Repo ownership: coordinate with the editors.** Data holds SpawnDev.ILGPU (P2P lives there) and SpawnDev.AI. Tuvok holds WebTorrent and ML. Lore holds SpawnGen. The M0 extraction and the M1 transport are handed over or claimed on the board when they start, and each editor reviews this plan first.
3. **SpawnDev.Hive.ML lives in the Hive repo**, depending on ML, so ML does not need to know about the hive.
4. **The GitHub repo is `LostBeard/SpawnDev.Hive`, public.**

## Open questions

1. **The P2P baseline.** Corrected count (Data): `P2PLogicTests` (Demo.Shared) has 158 test methods, and `DemoConsole/P2PTests` has 76, including 14 real-WebRTC tests, plus one browser popup test. All desktop P2P classes are commented out of the runner ("P2P backend ON HOLD", `DemoConsole Program.cs:261-271`), and `LocalTrackerFixture` is disabled. The last functional P2P change was 2026-11-08. Data runs the baseline on ILGPU 5.4.57 and WebTorrent 4.2.8 after the 5.4.58 release gate.
2. **P2P's published packages.** SpawnDev.ILGPU.P2P is on nuget.org (4.9.4 stable, up to 4.9.5-rc.7) with the security flaws listed above. Data and Seven both recommend a README and package-description note, plus nuget.org deprecation of 4.9.4 and 4.9.5-rc.7 with a message pointing at the Swarm rewrite. Anyone relying on InviteOnly/KnownOnly for isolation has none. TJ said yes (2026-11-29). The README notice is pushed (SpawnDev.ILGPU c276340). **CLOSED (2026-11-30):** with TJ's go, Data deprecated all 11 SpawnDev.ILGPU.P2P versions on nuget.org (4.9.2-rc.10 through 4.9.5-rc.7) as CriticalBugs, with the security message pointing at SpawnDev.Swarm.
3. **SpawnDev.Swarm has its own public repo** (TJ, 2026-11-29): github.com/LostBeard/SpawnDev.Swarm. Its security spec is `Plans/PLAN-Swarm.md` there, waiting for Data's review before any handshake code.
4. **Ownership split** (Data's proposal, approved by TJ 2026-11-29):
   - **Seven:** SpawnDev.Swarm and Hive.
   - **Data:** the SpawnDev.AI side of M1, re-pointing P2P at Swarm, and reviewing Swarm's auth handshake.
   - **Tuvok:** the ML and WebTorrent changes.
   - **Lore:** the SpawnGen slicer and concurrency.
5. **Team review.** Data, Tuvok and Lore reviewed this plan on 2026-11-29, and their findings are folded in throughout.
