# Plan: SpawnDev.Hive - a model-level hive of trusted devices

**Authors:** TJ (Captain) + Seven
**Date:** 2026-11-29
**Status:** Design. Nothing built yet.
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

### What moves from P2P to SpawnDev.Swarm

`SwarmIdentity`, `KeyRegistry`, `RoleAssignment`, `SwarmPolicy`, `P2PSwarmCoordinator` (transfer, election, kick/block, RBAC checks), the scoring half of `P2PDispatcher`, `P2PBufferTransfer` (chunked transfer), `P2PBinaryFrame`, and the peer message queue in `P2PTransport`. All of them come with their tests.

Kernel serialization, `P2PKernelLauncher`, `P2PWorker`, `P2PAccelerator`, `P2PMemoryBuffer` and `SdComputeExtension` stay in P2P.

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
The planner runs on the elected coordinator and reuses Swarm's election, so it survives coordinator loss. Its inputs are demand (queued and recent requests per skill) and supply (adverts and telemetry). It re-plans when:
- a peer joins or leaves
- demand shifts
- telemetry drifts (thermal throttling, a backgrounded tab)

Placement rules:
- Prefer peers that already have the model cached.
- Respect each peer's budget.
- Keep redundancy for hot skills.
- Give constrained, short-output roles (critic, verifier, voter) to slow or battery-bound peers, and long generation to fast plugged-in peers.

### Router
The router sends each request to the best peer serving its skill. Results stream back. A per-request cancel frame maps to `IAiServerTransport.Aborted`, so the GPU is freed. If a peer drops mid-stream, the router fails the request over to another peer, resending the prompt and any partial output the skill can resume from.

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
- **M3 - Phone specialist.** A phone joins the demo hive by pairing QR code and is assigned a small model plus a topic LoRA. `Classify -> Route` sends topic questions to it.
- **M4 - SpawnGen remote slice.**
  - **Pre-gate (local):** the same KSampler run twice locally gives identical bytes. SpawnGen's noise is CPU TorchRandom, so it is deterministic, but the kernels have to be checked for atomics in reductions first.
  - **Slicer gate (local, no hive):** Lore's slicer cuts the sampler and its upstream slice, a second executor runs it, and the LATENT matches byte for byte.
  - **Remote gate:** the slice plus its external tensors go to a hive peer on the same backend, and the LATENT comes back byte-identical to the local run.
  - Then VAE decode and text-encoder slices, then progress, previews and cancel across the wire.
- **M5 - Collective ops.** `FanOut / Gather` with quorum and cancel, `Draft -> Aggregate`, and `Generate -> Verify`, measured across mixed hardware.
- **M6 - Weight seeding.** A joining peer loads a model from hive peers over WebTorrent through the hive `IModelSource`.

## Library changes the hive needs (Rule 2: fixed in the library, never faked in Hive)

| Library (editor) | Change | Needed by |
|---|---|---|
| SpawnDev.ILGPU.ML (Tuvok) | `GenerationStats` on `GenerationResult`; steps/s on diffusion progress callbacks | M2 |
| SpawnDev.ILGPU.ML (Tuvok) | "Would this fit" query using expected bytes from manifests; `OpfsModelCache.ListAsync` if missing | M2 |
| SpawnDev.ILGPU.ML (Tuvok) | Same-device speculative decoding (before any cross-device attempt) | M5 |
| SpawnDev.WebTorrent (Tuvok) | Private swarm and peer allow-list: push (repo, file) only to enrolled peers | M6 |
| SpawnDev.ILGPU P2P (Data) | Swarm core extracted to SpawnDev.Swarm; P2P re-pointed | M0 |
| SpawnDev.AI (Data) | `HiveAiServerTransport` | M1 |
| SpawnGen (Lore) | Subgraph slicer; parallel remote slices; cross-peer cache key | M4 |

## Decided follow-ups (TJ, 2026-11-29)

1. **Owner key: software Ed25519 first**, so build and test iteration is fast. WebAuthn/YubiKey ownership stays open; the reference implementation is `SpawnDev_2` (`S:\users\tj\Projects\SpawnDev_2`), tested working on spawndev.com. A WebAuthn key signs `authenticatorData || hash(clientData)`, not arbitrary bytes, so a registry signed by a hardware key needs that envelope in its verification path. The registry's signature field has to leave room for both kinds.
2. **Repo ownership: coordinate with the editors.** Data holds SpawnDev.ILGPU (P2P lives there) and SpawnDev.AI. Tuvok holds WebTorrent and ML. Lore holds SpawnGen. The M0 extraction and the M1 transport are handed over or claimed on the board when they start, and each editor reviews this plan first.
3. **SpawnDev.Hive.ML lives in the Hive repo**, depending on ML, so ML does not need to know about the hive.
4. **The GitHub repo is `LostBeard/SpawnDev.Hive`, public.**

## Open questions

1. **The P2P baseline.** P2P has had only dependency bumps since March 2026. Its 146 tests have not been run against ILGPU 5.4.57 and WebTorrent 4.2.8.
2. **Team review.** Data, Tuvok and Lore have been asked for their insights (2026-11-29); their answers are folded in here.
