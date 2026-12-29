using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Registry;
using SpawnDev.Swarm.Transport;
using Uint8Array = SpawnDev.SpawnJS.JSObjects.Uint8Array;

namespace SpawnDev.Hive.Files
{
    /// <summary>
    /// Devices of a hive give each other files that both know by their content, such as models (Plans/PLAN-Model-Sharing.md). A device gives only what its app offers
    /// (<see cref="Offer"/>), only over a direct connection, and one file at a time.
    /// <para>
    /// The bytes are NOT checked here: whoever asks checks the whole file against its content id, and tells <see cref="Reject"/> about a device that gave wrong ones.
    /// </para>
    /// </summary>
    /// <remarks>
    /// The receiver says up to which byte the sender may send (<see cref="WindowBytes"/>). The bulk channel's own window would do that as well, but a receiver that is slow to
    /// write would then hold up everything else on that channel: the pictures and long answers of a chat. So the handler here never waits.
    /// </remarks>
    public sealed class HiveFiles
    {
        /// <summary>Bytes in one message.</summary>
        internal const int PieceBytes = 256 * 1024;
        /// <summary>Request id and offset, before the bytes of a piece.</summary>
        internal const int PieceHeaderBytes = 24;
        // The next file of a model is asked for while the last piece of the one before is still leaving: that is not "busy".
        private static readonly TimeSpan TurnTimeout = TimeSpan.FromMilliseconds(500);
        private const int MaxAsksPerDevice = 8;

        private readonly ConcurrentDictionary<SwarmSession, string> _sessions = new();
        private readonly ConcurrentDictionary<Guid, HiveFileDownload> _downloads = new();
        private readonly ConcurrentDictionary<(SwarmSession Session, Guid Id), Upload> _uploads = new();
        private readonly ConcurrentDictionary<(string PeerId, string ContentId), bool> _rejected = new();
        private readonly SemaphoreSlim _sending = new(1, 1);
        private Func<HiveFileId, CancellationToken, Task<HiveFileReader?>>? _offer;

        /// <summary>
        /// Opens a file for another device, or returns null when this device does not give it: not here, not complete, not one that everybody can download anyway, or the
        /// person's own. The other device gets the same answer in all these cases. Null (the default) gives nothing. Can be changed at any time; setting null also ends the
        /// transfer that is running.
        /// </summary>
        public Func<HiveFileId, CancellationToken, Task<HiveFileReader?>>? Offer
        {
            get => Volatile.Read(ref _offer);
            set => Volatile.Write(ref _offer, value);
        }

        /// <summary>Called before each piece is sent; a device that is busy answering delays it here. Null: as fast as the connection takes it.</summary>
        public Func<CancellationToken, Task>? Pace { get; set; }

        /// <summary>How many bytes may be on their way or wait to be read. Default 4 MB.</summary>
        public int WindowBytes { get; init; } = 4 * 1024 * 1024;

        /// <summary>How long to wait for the devices' answers. A device with an older version never answers. Default 2 s.</summary>
        public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>How long a device that said yes may take for its first bytes before the next one is tried. Default 5 s.</summary>
        public TimeSpan FirstBytesTimeout { get; init; } = TimeSpan.FromSeconds(5);

        /// <summary>A transfer without a byte for this long has failed. Default 20 s.</summary>
        public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(20);

        /// <summary>A device that asked and then allows no byte for this long is given up. Default 60 s.</summary>
        public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

        /// <summary>Raised when a file could not be opened or read for another device (its transfer ends, and it takes the file from elsewhere).</summary>
        public event Action<HiveFileId, Exception>? GiveFailed;

        /// <summary>Transfers to other devices that have been asked for and have not ended.</summary>
        internal int Uploads => _uploads.Count;

        /// <summary>The route is looked at again after so many bytes: a connection can move to a relay.</summary>
        internal long RouteCheckBytes { get; init; } = 32L * 1024 * 1024;

        /// <summary>Tests: what a session says about its route instead of the connection itself.</summary>
        internal Func<SwarmSession, bool>? DirectForTest { get; set; }

        private static string Id(byte[] key) => Convert.ToHexString(key).ToLowerInvariant();

        /// <summary>Registers the messages on a session, before it starts. <see cref="Membership.HiveMember"/> does this for its own.</summary>
        public void Attach(SwarmSession session)
        {
            ArgumentNullException.ThrowIfNull(session);
            session.Register(HiveWireTypes.FileAsk, SwarmRole.Worker, m => { OnAsk(session, m.Payload); return Task.CompletedTask; });
            session.Register(HiveWireTypes.FileAnswer, SwarmRole.Worker, m => { OnAnswer(session, m.Payload); return Task.CompletedTask; });
            session.Register(HiveWireTypes.FileCredit, SwarmRole.Worker, m => { OnCredit(session, m.Payload); return Task.CompletedTask; });
            if (OperatingSystem.IsBrowser()) session.RegisterInJS(HiveWireTypes.FilePiece, SwarmRole.Worker, m => { OnPieceInJS(session, m.Payload); return Task.CompletedTask; });
            else session.Register(HiveWireTypes.FilePiece, SwarmRole.Worker, m => { OnPiece(session, m.Payload); return Task.CompletedTask; });
            _sessions[session] = Id(session.PeerDevicePublicKey);
            _ = session.Closed.ContinueWith(_ =>
            {
                _sessions.TryRemove(session, out string? _);
                foreach (var u in _uploads.Where(u => ReferenceEquals(u.Key.Session, session))) u.Value.End();
                foreach (var d in _downloads.Values.Where(d => ReferenceEquals(d.Session, session))) d.Fail("the connection to the device has ended");
            }, TaskScheduler.Default);
        }

        /// <summary>Whether the data of this session goes directly. A side that cannot tell says no.</summary>
        private async Task<bool> IsDirectAsync(SwarmSession session)
        {
            if (DirectForTest is { } test) return test(session);
            try { return await session.GetSelectedRouteAsync() is { IsRelayed: false }; }
            catch { return false; }
        }

        // ---------------------------------------------------------------- receiving

        /// <summary>
        /// Asks the connected devices for a file, and returns the transfer from byte <paramref name="from"/> on, or null when none gives it now. The first bytes are here when it
        /// returns, so a source that does not deliver costs only this call.
        /// </summary>
        /// <param name="file">The file.</param>
        /// <param name="from">The first byte wanted: what is before it is there already.</param>
        /// <param name="exclude">Ids of devices not to ask, such as one that was too slow.</param>
        /// <param name="cancellationToken">Stops the search.</param>
        public async Task<HiveFileDownload?> OpenAsync(HiveFileId file, long from = 0, IReadOnlyCollection<string>? exclude = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(file);
            if (!file.IsValid) throw new ArgumentException("Not a content id (sha256: and 64 lower-case hex digits) with a size.", nameof(file));
            if (from < 0 || from >= file.Size) throw new ArgumentOutOfRangeException(nameof(from));
            var peers = _sessions.Where(s => !s.Key.Closed.IsCompleted && exclude?.Contains(s.Value) != true && !_rejected.ContainsKey((s.Value, file.ContentId))).ToArray();
            if (peers.Length == 0) return null;
            var answers = Channel.CreateUnbounded<(HiveFileDownload Download, HiveFileStatus Status)>();
            var asked = new List<HiveFileDownload>();
            HiveFileDownload? taken = null;
            try
            {
                foreach (var (session, peer) in peers)
                {
                    var d = new HiveFileDownload(this, session, Guid.NewGuid(), peer, file, from, answers.Writer);
                    asked.Add(d);
                    _downloads[d.Id] = d;
                    _ = AskAsync(d);
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(AnswerTimeout);
                try
                {
                    for (var open = asked.Count; open > 0; open--)
                    {
                        var (d, status) = await answers.Reader.ReadAsync(limit.Token);
                        if (status != HiveFileStatus.Ok) continue;
                        // Its first bytes may take longer than an answer, and there may be another one behind it.
                        limit.CancelAfter(Timeout.InfiniteTimeSpan);
                        try { d.Grant(); if (await d.WaitForDataAsync(FirstBytesTimeout, cancellationToken)) return taken = d; }
                        catch (IOException) { }   // busy with another device after all, or gone: the next one
                        limit.CancelAfter(AnswerTimeout);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }   // no more answers
                return null;
            }
            finally { foreach (var d in asked) if (d != taken) await d.DisposeAsync(); }
        }

        /// <summary>The bytes that this device gave for a file were wrong: it is not asked for it again as long as this member runs.</summary>
        public void Reject(string peerId, HiveFileId file) => _rejected[(peerId, file.ContentId)] = true;

        private async Task AskAsync(HiveFileDownload d)
        {
            try
            {
                if (!await IsDirectAsync(d.Session)) { d.Answer(HiveFileStatus.NotDirect); return; }
                await d.Session.SendAsync(HiveWireTypes.FileAsk, HiveWire.EncodeFileAsk(d.Id, d.File, d.Position));
            }
            catch (Exception) { d.Answer(HiveFileStatus.Ended); }   // the session closed under it
        }

        internal void Forget(HiveFileDownload d) => _downloads.TryRemove(d.Id, out _);

        internal static void SendCredit(SwarmSession session, Guid id, long upTo) =>
            _ = session.SendAsync(HiveWireTypes.FileCredit, HiveWire.EncodeFileCredit(id, upTo)).ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        private void OnAnswer(SwarmSession session, byte[] payload)
        {
            var (id, status) = HiveWire.DecodeFileAnswer(payload);
            if (_downloads.TryGetValue(id, out var d) && ReferenceEquals(d.Session, session)) d.Answer(status);
        }

        private void OnPiece(SwarmSession session, byte[] payload)
        {
            var (id, offset) = PieceHeader(payload);
            // Pieces of a transfer that was given up are still on their way for a moment.
            if (_downloads.TryGetValue(id, out var d) && ReferenceEquals(d.Session, session)) d.Add(offset, payload.Length - PieceHeaderBytes, payload.AsMemory(PieceHeaderBytes), null);
        }

        private void OnPieceInJS(SwarmSession session, Uint8Array payload)
        {
            using (payload)
            {
                var length = (int)payload.Length;
                var (id, offset) = PieceHeader(payload.ReadBytes(0, Math.Min(length, PieceHeaderBytes)));
                if (_downloads.TryGetValue(id, out var d) && ReferenceEquals(d.Session, session)) d.Add(offset, length - PieceHeaderBytes, default, payload.SubArray(PieceHeaderBytes));
            }
        }

        private static (Guid Id, long Offset) PieceHeader(ReadOnlySpan<byte> bytes) => bytes.Length < PieceHeaderBytes
            ? throw new SpawnDev.Swarm.Canonical.CanonicalFormatException("A piece of a file without its header.")
            : (new Guid(bytes[..16]), BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]));

        // ---------------------------------------------------------------- giving

        private sealed class Upload
        {
            private readonly CancellationTokenSource _stop = new();
            private readonly SemaphoreSlim _signal = new(0);
            private long _upTo;
            public CancellationToken Stopped => _stop.Token;
            public long UpTo => Interlocked.Read(ref _upTo);
            public void End() => _stop.Cancel();

            public void Allow(long upTo)
            {
                // One handler per session calls this, so nothing else writes it.
                if (upTo <= UpTo) return;
                Interlocked.Exchange(ref _upTo, upTo);
                _signal.Release();
            }

            /// <summary>Waits until a byte after <paramref name="position"/> may be sent. False: nothing came for <paramref name="idle"/>.</summary>
            public async Task<bool> AllowedAsync(long position, TimeSpan idle)
            {
                while (UpTo <= position) if (!await _signal.WaitAsync(idle, Stopped)) return false;
                return true;
            }
        }

        private void OnAsk(SwarmSession session, byte[] payload)
        {
            var (id, file, from) = HiveWire.DecodeFileAsk(payload);
            var upload = new Upload();
            if (_uploads.Keys.Count(k => ReferenceEquals(k.Session, session)) >= MaxAsksPerDevice || !_uploads.TryAdd((session, id), upload)) { _ = AnswerAsync(session, id, HiveFileStatus.Busy); return; }
            if (session.Closed.IsCompleted) upload.End();
            _ = GiveAsync(session, id, file, from, upload);
        }

        private void OnCredit(SwarmSession session, byte[] payload)
        {
            var (id, upTo) = HiveWire.DecodeFileCredit(payload);
            if (!_uploads.TryGetValue((session, id), out var upload)) return;
            if (upTo == 0) upload.End(); else upload.Allow(upTo);
        }

        private static async Task AnswerAsync(SwarmSession session, Guid id, HiveFileStatus status)
        {
            try { await session.SendAsync(HiveWireTypes.FileAnswer, HiveWire.EncodeFileAnswer(id, status)); }
            catch (Exception) { }   // the session closed: nobody waits for the answer
        }

        private async Task GiveAsync(SwarmSession session, Guid id, HiveFileId file, long from, Upload upload)
        {
            HiveFileStatus? last = null;
            try
            {
                if (!await IsDirectAsync(session)) { last = HiveFileStatus.NotDirect; return; }
                var reader = file.IsValid && from >= 0 && from < file.Size && Offer is { } offer ? await offer(file, upload.Stopped) : null;
                if (reader == null) { last = HiveFileStatus.Unknown; return; }
                await using (reader)
                {
                    if (!await _sending.WaitAsync(TurnTimeout, upload.Stopped)) { last = HiveFileStatus.Busy; return; }
                    _sending.Release();
                    await AnswerAsync(session, id, HiveFileStatus.Ok);
                    // Asking takes no turn: whoever wants the bytes allows some.
                    if (!await upload.AllowedAsync(from, IdleTimeout)) { last = HiveFileStatus.Ended; return; }
                    if (!await _sending.WaitAsync(TurnTimeout, upload.Stopped)) { last = HiveFileStatus.Busy; return; }
                    try { last = await SendAsync(session, id, file.Size, from, upload, reader); }
                    finally { _sending.Release(); }
                }
            }
            catch (OperationCanceledException) when (upload.Stopped.IsCancellationRequested) { last = null; }   // the other side does not want it any more
            catch (Exception ex)
            {
                last = HiveFileStatus.Ended;
                if (!session.Closed.IsCompleted) GiveFailed?.Invoke(file, ex);
            }
            finally
            {
                _uploads.TryRemove((session, id), out _);
                if (last is { } status) await AnswerAsync(session, id, status);
            }
        }

        // Null: everything is sent.
        private async Task<HiveFileStatus?> SendAsync(SwarmSession session, Guid id, long size, long from, Upload upload, HiveFileReader reader)
        {
            var header = new byte[PieceHeaderBytes];
            id.TryWriteBytes(header);
            byte[]? buffer = null;
            var checkedAt = from;
            for (var position = from; position < size;)
            {
                if (!await upload.AllowedAsync(position, IdleTimeout)) return HiveFileStatus.Ended;
                if (Offer == null) return HiveFileStatus.Ended;
                if (Pace is { } pace) await pace(upload.Stopped);
                if (position - checkedAt >= RouteCheckBytes)
                {
                    checkedAt = position;
                    if (!await IsDirectAsync(session)) return HiveFileStatus.NotDirect;
                }
                var count = (int)Math.Min(PieceBytes, Math.Min(upload.UpTo, size) - position);
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), position);
                using var inJS = OperatingSystem.IsBrowser() ? await reader.ReadInJSAsync(position, count, upload.Stopped) : null;
                if (inJS != null)
                {
                    if (inJS.Length != count) throw new EndOfStreamException();
                    using var piece = new Uint8Array(PieceHeaderBytes + count);
                    piece.WriteBytes(header);
                    piece.Set(inJS, PieceHeaderBytes);
                    await session.SendAsync(HiveWireTypes.FilePiece, piece, SwarmChannelKind.Bulk, upload.Stopped);
                }
                else
                {
                    buffer ??= new byte[PieceHeaderBytes + PieceBytes];
                    header.CopyTo(buffer, 0);
                    for (var have = 0; have < count;)
                    {
                        var n = await reader.ReadAsync(position + have, buffer.AsMemory(PieceHeaderBytes + have, count - have), upload.Stopped);
                        if (n <= 0) throw new EndOfStreamException();
                        have += n;
                    }
                    await session.SendAsync(HiveWireTypes.FilePiece, buffer.AsMemory(0, PieceHeaderBytes + count), SwarmChannelKind.Bulk, upload.Stopped);
                }
                position += count;
            }
            return null;
        }
    }
}
