using System.Diagnostics;
using System.Security.Cryptography;
using SpawnDev.Hive.Files;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Identity;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;
using SpawnDev.UnitTesting;
using Uint8Array = SpawnDev.SpawnJS.JSObjects.Uint8Array;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>Files from device to device (Plans/PLAN-Model-Sharing.md, step 2), over real connections.</summary>
    public abstract partial class HiveTestBase
    {
        private const ushort FileTestChat = 0x4F8;

        // Every byte follows from its offset, so a file of any size needs no storage and a piece in the wrong place shows.
        private static byte FileByte(long offset) => (byte)((offset * 2654435761L) >> 13);

        private sealed class PatternReader(long size, bool inJS = false) : HiveFileReader
        {
            public long ReadTo;
            public long FailAt = long.MaxValue;
            public bool Disposed;

            private byte[] Bytes(long offset, int count)
            {
                if (offset + count > FailAt) throw new IOException("the disk is gone");
                var b = new byte[Math.Min(count, size - offset)];
                for (var i = 0; i < b.Length; i++) b[i] = FileByte(offset + i);
                Volatile.Write(ref ReadTo, offset + b.Length);
                return b;
            }

            public override ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                var b = Bytes(offset, Math.Min(buffer.Length, 100_000));   // fewer than asked for, as a file does
                b.CopyTo(buffer);
                return ValueTask.FromResult(b.Length);
            }

            public override Task<Uint8Array?> ReadInJSAsync(long offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(inJS ? new Uint8Array(Bytes(offset, count)) : null);

            public override ValueTask DisposeAsync() { Disposed = true; return base.DisposeAsync(); }
        }

        private static HiveFileId PatternFile(long size)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var b = new byte[64 * 1024];
            for (long at = 0; at < size; at += b.Length)
            {
                var n = (int)Math.Min(b.Length, size - at);
                for (var i = 0; i < n; i++) b[i] = FileByte(at + i);
                hash.AppendData(b, 0, n);
            }
            return new HiveFileId("sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), size);
        }

        private sealed class FileHive : IDisposable
        {
            public List<HiveFiles> Devices { get; } = new();
            public List<SwarmLink> Links { get; } = new();
            public List<string> Ids { get; } = new();
            public void Dispose() { foreach (var l in Links) l.Dispose(); }
        }

        // The first device is connected to each other one. The others are not connected to each other.
        private async Task<FileHive> FileHiveAsync(int devices, Func<int, HiveFiles>? make = null, Action<int, SwarmSession>? onSession = null, bool attachOthers = true)
        {
            var hive = new FileHive();
            var h = await NewMembershipHiveAsync(Enumerable.Range(0, devices).Select(i => "D" + i).ToArray());
            var registry = await h.Registry(1);
            var verifiers = new List<RegistryVerifier>();
            for (var i = 0; i < devices; i++)
            {
                var v = new RegistryVerifier(Crypto, h.HiveId, h.Root.PublicKey);
                Expect(await v.AcceptAsync(registry) == RegistryDecision.Accepted, "registry");
                verifiers.Add(v);
                hive.Devices.Add(make?.Invoke(i) ?? new HiveFiles());
                hive.Ids.Add(Convert.ToHexString(h.Keys[i].PublicKey).ToLowerInvariant());
            }
            for (var i = 1; i < devices; i++)
            {
                var link = await SwarmLink.ConnectAsync(Crypto, h.Keys[0], verifiers[0], h.Keys[i], verifiers[i]);
                hive.Links.Add(link);
                hive.Devices[0].Attach(link.A);
                if (attachOthers) hive.Devices[i].Attach(link.B); else link.B.ReserveRange(0x400, 0x4FF);
                onSession?.Invoke(0, link.A); onSession?.Invoke(i, link.B);
                link.A.Start(); link.B.Start();
            }
            return hive;
        }

        private static Func<HiveFileId, CancellationToken, Task<HiveFileReader?>> Gives(HiveFileId file, Func<PatternReader> open) =>
            (asked, _) => Task.FromResult<HiveFileReader?>(asked == file ? open() : null);

        // Reads to the end and checks every byte against its offset.
        private static async Task<long> ReadAllAsync(HiveFileDownload d, bool inJS)
        {
            var at = d.Position; var start = at;
            var buffer = new byte[70_001];
            while (true)
            {
                byte[] got;
                if (inJS)
                {
                    using var piece = await d.ReadInJSAsync();
                    if (piece == null) break;
                    got = piece.ReadBytes();
                }
                else
                {
                    var n = await d.ReadAsync(buffer);
                    if (n == 0) break;
                    got = buffer[..n];
                }
                for (var i = 0; i < got.Length; i++) if (got[i] != FileByte(at + i)) throw new Exception($"byte {at + i} is wrong");
                at += got.Length;
                Expect(d.Position == at, $"Position is {d.Position}, {at} bytes were read");
            }
            return at - start;
        }

        /// <summary>A whole file and the rest of one arrive unchanged, whichever way the two sides read their bytes.</summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Files_WholeAndFromTheMiddle_ArriveUnchanged()
        {
            var file = PatternFile(9_000_001);
            foreach (var inJS in OperatingSystem.IsBrowser() ? new[] { false, true } : new[] { false })
            {
                PatternReader? reader = null;
                using var hive = await FileHiveAsync(2);
                hive.Devices[1].Offer = Gives(file, () => reader = new PatternReader(file.Size, inJS));
                foreach (var from in new[] { 0L, 1, 4_194_305, file.Size - 1 })
                {
                    await using var d = await hive.Devices[0].OpenAsync(file, from) ?? throw new Exception($"nobody gave the file from byte {from}");
                    Expect(d.PeerId == hive.Ids[1], "from the wrong device");
                    var got = await ReadAllAsync(d, inJS);
                    Expect(got == file.Size - from, $"from byte {from}: {got} bytes, expected {file.Size - from}");
                }
                var by = DateTime.UtcNow.AddSeconds(5);
                while ((hive.Devices[1].Uploads > 0 || !reader!.Disposed) && DateTime.UtcNow < by) await Task.Delay(20);
                Expect(hive.Devices[1].Uploads == 0 && reader!.Disposed, "the giving device did not close the file");
            }
        }

        /// <summary>The stream gives the same bytes: what a downloader on the desktop reads.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Files_AsStream_HasTheContentId()
        {
            var file = PatternFile(3_000_000);
            using var hive = await FileHiveAsync(2);
            hive.Devices[1].Offer = Gives(file, () => new PatternReader(file.Size));
            await using var d = await hive.Devices[0].OpenAsync(file) ?? throw new Exception("nobody gave the file");
            await using var s = d.AsStream();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var b = new byte[50_000];
            for (int n; (n = await s.ReadAsync(b)) > 0;) hash.AppendData(b, 0, n);
            Expect("sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() == file.ContentId, "the stream has other bytes");
        }

        /// <summary>
        /// A file that is not offered: the answer is no, at once, and the same whether the device has it or not. A device with an older version says nothing at all, and does not
        /// hold up the search for longer than the time for answers.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Files_NotOffered_IsNobodys()
        {
            var file = PatternFile(1000);
            using (var hive = await FileHiveAsync(3))
            {
                hive.Devices[1].Offer = (_, _) => Task.FromResult<HiveFileReader?>(null);   // knows it, and does not give it (device 2 offers nothing)
                var sw = Stopwatch.StartNew();
                Expect(await hive.Devices[0].OpenAsync(file) == null, "somebody gave a file that is not offered");
                Expect(sw.ElapsedMilliseconds < 1500, $"the no took {sw.ElapsedMilliseconds} ms");
            }
            using (var old = await FileHiveAsync(2, attachOthers: false))
            {
                var sw = Stopwatch.StartNew();
                Expect(await old.Devices[0].OpenAsync(file) == null, "a device that does not know the question gave a file");
                Expect(sw.ElapsedMilliseconds < 4000, $"a device without an answer took {sw.ElapsedMilliseconds} ms");
                Expect(!old.Links[0].A.Closed.IsCompleted && !old.Links[0].B.Closed.IsCompleted, "the question closed the session of an older device");
            }
        }

        /// <summary>Through a relay nothing is given, whichever of the two sides sees that it is one.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Files_ThroughARelay_AreNotGiven()
        {
            var file = PatternFile(1000);
            foreach (var whoSees in new[] { 0, 1 })
            {
                var opened = 0;
                using var hive = await FileHiveAsync(2, i => new HiveFiles { DirectForTest = i == whoSees ? _ => false : null });
                hive.Devices[1].Offer = (_, _) => { opened++; return Task.FromResult<HiveFileReader?>(new PatternReader(file.Size)); };
                Expect(await hive.Devices[0].OpenAsync(file) == null && opened == 0, $"a file went through a relay that device {whoSees} saw");
            }
        }

        /// <summary>The connection moves to a relay on the way: the transfer ends there, and says so.</summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Files_RouteBecomesARelay_Ends()
        {
            var file = new HiveFileId("sha256:" + new string('a', 64), 30_000_000);
            var direct = true;
            using var hive = await FileHiveAsync(2, i => new HiveFiles { DirectForTest = i == 1 ? _ => Volatile.Read(ref direct) : null, RouteCheckBytes = 2_000_000 });
            hive.Devices[1].Offer = Gives(file, () => new PatternReader(file.Size));
            await using var d = await hive.Devices[0].OpenAsync(file) ?? throw new Exception("nobody gave the file");
            Volatile.Write(ref direct, false);
            var broke = await EndsEarlyAsync(d);
            Expect(broke.Message.Contains("direct"), broke.Message);
            Expect(d.Position < 12_000_000, $"{d.Position} bytes went through the relay");
        }

        private static async Task<IOException> EndsEarlyAsync(HiveFileDownload d)
        {
            var b = new byte[256 * 1024];
            try { while (await d.ReadAsync(b) > 0) { } }
            catch (IOException ex) { return ex; }
            throw new Exception(d.Position == d.File.Size ? "the file came to its end" : "half a file looked like a whole one");
        }

        /// <summary>The giving device breaks off halfway: its connection drops, its file cannot be read, or its owner stops giving. The reader hears it, and never takes the part for the whole.</summary>
        [TestMethod(Timeout = 120_000)]
        public async Task Files_GiverBreaksOff_ReaderIsTold()
        {
            var file = new HiveFileId("sha256:" + new string('b', 64), 40_000_000);
            foreach (var how in new[] { "gone", "disk", "stopped" })
            {
                using var hive = await FileHiveAsync(2);
                var told = 0;
                hive.Devices[1].GiveFailed += (_, _) => Interlocked.Increment(ref told);
                hive.Devices[1].Offer = Gives(file, () => new PatternReader(file.Size) { FailAt = how == "disk" ? 10_000_000 : long.MaxValue });
                await using var d = await hive.Devices[0].OpenAsync(file) ?? throw new Exception("nobody gave the file");
                Expect(await d.ReadAsync(new byte[1000]) == 1000, "the first bytes");
                if (how == "gone") hive.Links[0].B.Close();
                if (how == "stopped") hive.Devices[1].Offer = null;
                var sw = Stopwatch.StartNew();
                await EndsEarlyAsync(d);
                Expect(sw.ElapsedMilliseconds < 15_000, $"{how}: the reader heard it after {sw.ElapsedMilliseconds} ms");
                Expect(told == (how == "disk" ? 1 : 0), $"{how}: GiveFailed was raised {told} times");
            }
        }

        /// <summary>
        /// A reader that is slow, such as a full disk queue: the giving device sends no more than the window, and everything else goes on over the same channel meanwhile. With
        /// the channel's own window alone, the next picture of a chat would wait for the disk.
        /// </summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Files_SlowReader_HoldsUpNothingElse()
        {
            var file = new HiveFileId("sha256:" + new string('c', 64), 100_000_000);
            PatternReader? reader = null;
            var chat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var hive = await FileHiveAsync(2, onSession: (i, s) => { if (i == 0) s.Register(FileTestChat, SwarmRole.Worker, _ => { chat.TrySetResult(); return Task.CompletedTask; }); });
            hive.Devices[1].Offer = Gives(file, () => reader = new PatternReader(file.Size));
            await using var d = await hive.Devices[0].OpenAsync(file) ?? throw new Exception("nobody gave the file");
            await Task.Delay(1500);   // nobody reads
            var window = hive.Devices[0].WindowBytes;
            Expect(Volatile.Read(ref reader!.ReadTo) <= window, $"{reader.ReadTo} bytes were read from the disk for a window of {window}");
            await hive.Links[0].B.SendAsync(FileTestChat, new byte[300_000], SwarmChannelKind.Bulk);
            await Within(chat.Task.ContinueWith(_ => true), 5000, "a large message beside a transfer whose reader is slow");
            var b = new byte[1_000_000];
            for (long read = 0; read < 3L * window;) read += await d.ReadAsync(b);   // and on it goes
        }

        /// <summary>One file at a time: a second device is told that the first is busy, takes the file from another one, and gets it here once this one is free.</summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Files_OneAtATime()
        {
            var big = new HiveFileId("sha256:" + new string('d', 64), 200_000_000);
            var small = PatternFile(500_000);
            using var hive = await FileHiveAsync(3);   // device 0 gives, 1 and 2 ask
            hive.Devices[0].Offer = (f, _) => Task.FromResult<HiveFileReader?>(new PatternReader(f.Size));
            var first = await hive.Devices[1].OpenAsync(big) ?? throw new Exception("nobody gave the file");
            Expect(await hive.Devices[2].OpenAsync(small) == null, "two devices were given files at the same time");
            await first.DisposeAsync();
            HiveFileDownload? second = null;
            for (var by = DateTime.UtcNow.AddSeconds(10); second == null && DateTime.UtcNow < by;) if ((second = await hive.Devices[2].OpenAsync(small)) == null) await Task.Delay(50);
            Expect(second != null, "the giving device stayed busy after its reader had left");
            await using (second!) Expect(await ReadAllAsync(second!, false) == small.Size, "the second file");
        }

        /// <summary>A device that gave wrong bytes is not asked for that file again, and another one gives it.</summary>
        [TestMethod(Timeout = 60_000)]
        public async Task Files_WrongBytes_TheNextDeviceIsAsked()
        {
            var file = PatternFile(400_000);
            using var hive = await FileHiveAsync(3);
            var asked = new int[3];
            foreach (var i in new[] { 1, 2 }) hive.Devices[i].Offer = (f, _) => { Interlocked.Increment(ref asked[i]); return Task.FromResult<HiveFileReader?>(new PatternReader(f.Size)); };
            hive.Devices[0].Reject(hive.Ids[1], file);
            await using (var d = await hive.Devices[0].OpenAsync(file)) Expect(d?.PeerId == hive.Ids[2] && asked[1] == 0, $"the file came from {d?.PeerId}, device 1 was asked {asked[1]} times");
            Expect(await hive.Devices[0].OpenAsync(file, exclude: new[] { hive.Ids[2] }) == null, "a device that is excluded or rejected gave the file");
        }

        /// <summary>Two members that met over the tracker: the file comes without anything else being set up.</summary>
        [TestMethod(Timeout = 90_000)]
        public async Task Files_BetweenMembers()
        {
            var file = PatternFile(700_000);
            var h = await NewMembershipHiveAsync("A", "B");
            var registry = await h.Registry(1);
            Task<Membership.HiveMember> StartAsync(int i, Func<HiveFileId, CancellationToken, Task<HiveFileReader?>>? offer) => Membership.HiveMember.StartAsync(Crypto,
                new Membership.HiveMembership(h.Keys[i], h.Root.PublicKey, h.HiveId, registry, TrackerUrl), null, new Membership.HiveMemberOptions { ConfigureSocket = TrackerSocketOptions, OfferFile = offer });
            await using var a = await StartAsync(0, null);
            await using var b = await StartAsync(1, Gives(file, () => new PatternReader(file.Size)));
            for (var by = DateTime.UtcNow.AddSeconds(40); (a.Sessions == 0 || b.Sessions == 0) && DateTime.UtcNow < by;) await Task.Delay(50);
            await using var d = await a.Files.OpenAsync(file) ?? throw new Exception($"no file; sessions {a.Sessions}/{b.Sessions}");
            Expect(d.PeerId == b.DeviceId && await ReadAllAsync(d, false) == file.Size, "the file between two members");
            Expect(await b.Files.OpenAsync(file) == null, "a member that offers nothing gave a file");
        }

        /// <summary>The messages keep their form, and take fields that a later version adds.</summary>
        [TestMethod]
        public Task Files_Messages_RoundTrip()
        {
            var id = Guid.NewGuid();
            var file = new HiveFileId("sha256:" + new string('0', 64), 123_456_789_012);
            Expect(HiveWire.DecodeFileAsk(HiveWire.EncodeFileAsk(id, file, 77)) == (id, file, 77L), "ask");
            foreach (var s in Enum.GetValues<HiveFileStatus>()) Expect(HiveWire.DecodeFileAnswer(HiveWire.EncodeFileAnswer(id, s)) == (id, s), "answer " + s);
            Expect(HiveWire.DecodeFileAnswer(HiveWire.EncodeFileAnswer(id, (HiveFileStatus)200)) == (id, HiveFileStatus.Ended), "a status from a later version");
            Expect(HiveWire.DecodeFileCredit(HiveWire.EncodeFileCredit(id, 5)) == (id, 5L), "credit");
            Expect(file.IsValid, "a proper id");
            foreach (var bad in new[] { file with { Size = 0 }, file with { ContentId = "sha256:" + new string('A', 64) }, file with { ContentId = "../secret" }, file with { ContentId = "md5:" + new string('0', 67) } })
                Expect(!bad.IsValid, $"{bad} counts as valid");
            return Task.CompletedTask;
        }
    }
}
