# SpawnDev.Hive: plans

What TJ asked for, with date and state. Read it at the start of a session, add a new wish the same day (also small ones and "not now"), go through it before each release.
Collected on 2026-12-28 from TJ's messages on this PC since 2026-11-27 and from the exported sessions in `_sessions` (from 2026-09-08). Wishes given on another PC
or before that may be missing: add them when they turn up. The technical plan is `Plans/PLAN-Hive.md`.

| Date | Wish | State |
|---|---|---|
| 12-28 | **Current priority: BrainSpawn and the stack it runs on, then SpawnGen.** "UI, ML, P2P, it has to be professional and jaw droppingly powerful"; best performance, second only to quality; nothing sloppy; no Python, no native dependencies such as llama.cpp | **Open, comes first** |
| 12-01 | Use a third PC (NV1080 with Lore, or the laptop PIGEON) for the tests with several machines | Offered by TJ. NV1080 is Lore's alone now |
| 12-07 | Help Lore with the Hive in SpawnGen; test for each other, as we are on different PCs | Goes on. 0.3.9 has what Lore needed for the test with BrowserStack |
| 12-13 | Fix the security advisory (CVE-2026-136568) | Done, 0.3.7 |
| 12-14 | Test SpawnGen's Hive with BrowserStack: devices that are not on our network | Done by Lore: two Macs and NV1080, 7 of 7 on 12-15/16, 9 of 9 with 0.3.10 (`drive-hive-bs.js` in SpawnGen). To be repeated with 0.3.14 |
| 12-24 | Every SpawnDev package on nuget.org carries the SpawnDev icon (the current one is in SpawnDev.ILGPU) | Done |
| 12-28 | A larger hive with BrainSpawn: several PCs here and at least two from BrowserStack (passed on by Lore) | **Open**, after BrainSpawn 0.3.8 |
| 12-28 | Keep the stats of every test run, so that drift in speed shows: "that is how we know when we are making things worse or better" (passed on by Worf) | Goes on: total and counts were kept, the times of the single tests since 12-28 (`_TestStats/durations`) |
| 12-28 | Worf, for BrainSpawn: with each release the time until two devices are connected, until a returning device is seen again, until all offers are there with five devices, and MB/s between two devices | Goes on: `Tools/HiveBench.cs`, five devices on one PC, measured since 12-28 (values in `_TestStats/SpawnDev.Hive.jsonl`). Open: the same with real phones and between two PCs |
| 12-29 | Fewer releases per day (Hive had four in 24 hours): fixes and features go into the library, then ONE release; what is known to belong in a version goes in before it is out, not into a next one. "Sometimes there is a good reason" | Goes on. 0.3.18 waits until these are in: a refused load goes to the same device again (done); devices are back within seconds of a restart of the hub, also one that starts meanwhile (done); what the measurement with five devices shows: a first connection that fails is made up for within seconds (done); Worf, for BrainSpawn's Hive page: direct or relayed for each device, `HiveNode.GetRoutesAsync` (written, to be tested); a phone whose network goes away and comes back: BrowserStack cannot take the network from a phone (tried 12-29), needs a phone in the hand, does not hold the release |
| 12-29 | A common plan for a device without room for a model: when it loads for another device it may be unattended, so the question belongs on the device that asked (passed on by Data, who collects the answers) | **Agreed 12-29** (TJ's yes passed on by Data), nothing is built: `Plans/when-storage-is-full.md` in SpawnDev.AI, section 7. Every device of the hive may permit deleting, each device can restrict that for itself, no change to Swarm. Order: ML, SpawnDev.AI, BrainSpawn and SpawnGen, Hive last, so not in 0.3.18. Hive's part: an advert that says "no room to store this model", so the planner does not choose that device every 30 s |
