# Devices of a hive give each other their models

Design by Seven, 2026-12-28. Part 1 is built and tested (2026-12-29, `SpawnDev.Hive/Files`, 0.3.18-local.2); step 1 is measured: 21.7 MB/s as a file, 21.2 as the bare connection, from a laptop on Wi-Fi (link 433 Mbit/s) to a PC on cable, `Tools/HiveBulk.cs`; a short message beside it took 46 ms (median) instead of 7. Two PCs on cable are not measured. For review by Worf (BrainSpawn), Tuvok (SpawnDev.ILGPU.ML) and Data (SpawnDev.AI). Replaces the idea for M6 in `PLAN-Hive.md`.

## Why

A device that needs a model downloads it from models.spawndev.com, Hugging Face or Ollama's registry, also when the PC next to it holds the same file. For 10 GB
that is about 27 minutes on a line of 50 Mbit/s. It costs mobile data on a phone, and it does not work at all while the internet is down.

**The device next door is not always faster.** Two desktop connections on one computer reached 37 MB/s (12-28), a desktop to a browser 21 MB/s (12-15). A line of
500 Mbit/s can deliver up to 62 MB/s. So the source is chosen by measuring, not by a rule. Not measured yet: two PCs over a real network, by cable and by Wi-Fi.

## What the user sees

The model arrives faster, and the progress line says "from Gaming PC" instead of "from Hugging Face". A device gives models only while its owner lends (BrainSpawn's switch).

## How

**A file is named by its content, never by its name or path:** `sha256:<hex>` and the size, which ML knows for a file before it downloads it
(`IModelSource.GetContentIdAsync`). A device answers only for ids that its app offers, so nobody can ask for any other file, and a request says nothing about folders.

| Part | Where | What |
|---|---|---|
| 1. Ask and send | SpawnDev.Hive | `HiveFiles`: who has this id, read from byte N, stop. New messages 0x410 to 0x413. Devices with an older version ignore them (they reserve 0x400 to 0x4FF); the feature list of the advert says who can do it |
| 2. A second source | SpawnDev.ILGPU.ML | Both downloaders (`HttpClientModelSource`, `HttpModelDownloader`) resume at any byte and retry from the last one that is safely stored. They get one hook: "a stream for this id from byte N, or null". Null, slow or broken: the internet, from the same byte |
| 3. Connect the two | SpawnDev.AI.Hive | Offers what the model store holds complete and rule 0 allows; gives the hook to the model source. In a browser the engine lives in a worker and the connection in the page: pieces are handed over (transferred), not copied |
| 4. The switch and the words | BrainSpawn | Lending covers it; "from <device>" in the progress |

WebTorrent is not needed. Its strengths are many unknown peers and pieces in any order. Here there are a few known devices with an encrypted connection that exists
already, and a downloader that wants the bytes in order.

**How part 1 does it (2026-12-29).** A device asks all others at once and allows them no byte yet; the first that says yes may send 4 MB, the others are told to stop, and the reader
allows more as it reads. So asking costs a device nothing but opening the file, and a slow disk on the receiving side holds up only the file: the bulk channel's own window would
hold up the pictures and long answers of a chat with it. The feature list of the advert is not used, as adverts go to the coordinator only: an older device does not answer, and the
question ends after 2 s. The bytes are not checked in Hive; the downloader does that (rule 1) and calls `HiveFiles.Reject` for a device that gave wrong ones.

### Rules

0. **Only what everybody can download anyway.** A file is offered only when its sha256 is one that models.spawndev.com, Hugging Face or Ollama's registry publishes, and the app
   lists it. **A recorded id is not enough:** it says which bytes they are, not that they are public. The offer checks where the file came from (Data). A model that learned from an assistant's chats (`ModelInfo.Private`, `ModelInfo.Taught` in BrainSpawn) and files from the user's own folders are never offered, and a
   request for one gets the same answer as a request for something unknown. A test has to show it for both. (Worf, 2026-12-28)
1. **Right bytes.** The whole file is checked against its sha256 before it is used: on the desktop as today, in a browser with `HttpModelDownloader.CheckDownloads` (ML 5.8.88:
   it hashes in a worker while the bytes arrive; off by default until its speed on phones is known). A wrong file is removed, the internet is asked, and that device is not asked for
   this file again. A list of hashes for every 16 MB would find a wrong part at once instead of at the end: an improvement for later, not a condition.
2. **Answers first.** Files go over the bulk channel, answers over the control channel. Both share one connection, so what is already queued delays an answer: at most 1 MB
   by default, about 80 ms at 100 Mbit/s. To be measured with a chat running beside a transfer; if it can be felt, a smaller queue while an answer runs.
3. **The faster source.** Ask the hive first. After 16 MB compare with what the internet gives (known from the last downloads, or a second request). Clearly slower: change over,
   from the same byte. Later both at once, which needs a store that takes pieces out of order.
4. **Direct connections only.** A relayed one goes through the hub's TURN server and TJ's line: never for models. **Both devices have to say that it is direct**
   (`RTCSelectedRoute.IsRelayed` is one side's view: a phone that came through the relay looked direct from here, 2026-12-28). When one of them cannot tell, it is not direct.
5. **One reader at a time per sender**, others wait or take the internet. A sender that is generating slows down its reading.
6. **Nothing through .NET in a browser:** storage to connection to storage as `Uint8Array`.
7. **Phones** receive over Wi-Fi like all others. They give nothing by default (battery, and a page in the background stops).

### Not in it

Splitting one model over several devices, models of people outside the hive, files that need an account at Hugging Face.

## Steps

1. **Measure first:** the bulk channel between two real PCs, PC to browser and browser to browser, by cable and by Wi-Fi. This number decides how much the rest is worth. If it is far
   below the network, SpawnDev.RTC's sender comes first.
2. `HiveFiles` with tests over real connections: whole file, from the middle, sender gone halfway, wrong bytes, an id that is not offered, a device that was removed from the hive, a chat beside it.
3. The hook in ML (Tuvok), the connection in SpawnDev.AI.Hive (Data), the switch in BrainSpawn (Worf).
4. The proof: a new device in BrainSpawn gets a model of several GB from the PC beside it with the internet cut off, and the answer is the same as with a downloaded one.

## Open questions

- Worf: answered 2026-12-28, lending covers it, no switch of its own.
- Tuvok, answered 2026-12-28: a hook in the two sources is right, because retries, the limit for a stalled line, resume points, making room and the check sit in them. One
  property on each: given the content id, the size and the first byte, a stream or null (desktop: `Stream`; browser: a JS stream or `Uint8Array` parts). It is asked only
  where the id is known before the download. The answer carries a name for the progress. A failed check is told to the hook. Tuvok builds it when step 1 speaks for it.
- Data, answered 2026-12-28: on the desktop yes, `OllamaRegistry` checks the digest and records it, and can tell it before the download (a small change). Not in our store: models in the
  Ollama app's own folder. In a browser, Ollama's large files get no id today: `ModelsHost.MirrorContentIdAsync` answers only for `org/repo/resolve/...`, and the host's `ollama/mirror-manifest.json` lists 3 files
  (checked 2026-12-28). The digest in Ollama's own manifest is the sha256 needed; Tuvok takes it from there when the hook is built. Data builds step 3 when step 1 speaks for it.
