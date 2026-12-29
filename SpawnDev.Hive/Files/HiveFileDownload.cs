using System.Threading.Channels;
using SpawnDev.Hive.Wire;
using SpawnDev.Swarm.Transport;
using Uint8Array = SpawnDev.SpawnJS.JSObjects.Uint8Array;

namespace SpawnDev.Hive.Files
{
    /// <summary>
    /// A file on its way from another device (<see cref="HiveFiles.OpenAsync"/>). One reader, from the first byte wanted to the end. Every way of reading throws an
    /// <see cref="IOException"/> when the device is gone, stops or stalls: go on elsewhere from <see cref="Position"/>. Dispose it, also halfway: the other device stops then.
    /// </summary>
    public sealed class HiveFileDownload : IAsyncDisposable
    {
        private readonly record struct Piece(ReadOnlyMemory<byte> Bytes, Uint8Array? InJS, int Length);

        private readonly HiveFiles _files;
        private readonly ChannelWriter<(HiveFileDownload, HiveFileStatus)> _answers;
        private readonly Channel<Piece> _pieces = Channel.CreateUnbounded<Piece>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _gate = new();
        private Piece _current;     // the rest of the piece that is being read
        private long _next;         // the offset of the next piece to come
        private long _granted;      // the sender may send up to here
        private int _answered, _disposed;

        internal HiveFileDownload(HiveFiles files, SwarmSession session, Guid id, string peerId, HiveFileId file, long from, ChannelWriter<(HiveFileDownload, HiveFileStatus)> answers)
        {
            _files = files; Session = session; Id = id; PeerId = peerId; File = file; Position = _next = _granted = from; _answers = answers;
        }

        internal SwarmSession Session { get; }
        internal Guid Id { get; }

        /// <summary>The device that gives it (its id in the hive).</summary>
        public string PeerId { get; }

        /// <summary>The file.</summary>
        public HiveFileId File { get; }

        /// <summary>The next byte that a read returns.</summary>
        public long Position { get; private set; }

        internal void Answer(HiveFileStatus status)
        {
            if (Interlocked.Exchange(ref _answered, 1) == 0) _answers.TryWrite((this, status));
            if (status != HiveFileStatus.Ok) Fail(status switch
            {
                HiveFileStatus.Busy => "the device is giving a file to another one",
                HiveFileStatus.NotDirect => "the connection to the device is not direct",
                HiveFileStatus.Unknown => "the device does not have the file",
                _ => "the device has stopped",
            });
        }

        internal void Fail(string why)
        {
            _pieces.Writer.TryComplete(new IOException($"The file from the other device ended early: {why}."));
            if (Interlocked.Exchange(ref _answered, 1) == 0) _answers.TryWrite((this, HiveFileStatus.Ended));
        }

        // Called by the session's handler, one piece at a time. Takes over the array.
        internal void Add(long offset, int length, ReadOnlyMemory<byte> bytes, Uint8Array? inJS)
        {
            lock (_gate)
            {
                if (_disposed == 0)
                {
                    if (offset != _next || length <= 0 || _next + length > _granted) Fail("it sent something else than it was asked for");
                    else if (_pieces.Writer.TryWrite(new Piece(bytes, inJS, length)))
                    {
                        _next += length;
                        if (_next == File.Size) _pieces.Writer.TryComplete();
                        return;
                    }
                }
            }
            inJS?.Dispose();
        }

        /// <summary>Allows the sender more, once half of the window is read.</summary>
        internal void Grant()
        {
            long upTo;
            lock (_gate)
            {
                if (_disposed != 0 || _granted == File.Size || _granted - Position > _files.WindowBytes / 2) return;
                upTo = _granted = Math.Min(File.Size, Position + _files.WindowBytes);
            }
            HiveFiles.SendCredit(Session, Id, upTo);
        }

        /// <summary>True when there is something to read, false at the end of the file.</summary>
        internal async Task<bool> WaitForDataAsync(TimeSpan limit, CancellationToken cancellationToken)
        {
            if (_current.Length > 0) return true;
            if (Position == File.Size) return false;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            bool more;
            try { more = await _pieces.Reader.WaitToReadAsync(cancellationToken).AsTask().WaitAsync(limit, CancellationToken.None); }
            catch (TimeoutException) { Fail("nothing came any more"); throw new IOException("The other device sends nothing any more."); }
            if (more && _pieces.Reader.TryRead(out _current)) return true;
            // Never a quiet end: the reader would take half a file for the whole one.
            throw new IOException("The transfer was ended before the file was complete.");
        }

        private void Read(int count)
        {
            Position += count;
            Grant();
        }

        /// <summary>Reads some of the next bytes, at least one. 0: the file is complete.</summary>
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty || !await WaitForDataAsync(_files.StallTimeout, cancellationToken)) return 0;
            if (_current.InJS is { } inJS)
            {
                _current = new Piece(inJS.ReadBytes(), null, _current.Length);
                inJS.Dispose();
            }
            var count = Math.Min(buffer.Length, _current.Length);
            _current.Bytes[..count].CopyTo(buffer);
            _current = new Piece(_current.Bytes[count..], null, _current.Length - count);
            Read(count);
            return count;
        }

        /// <summary>Browser: the next bytes as they came, without taking them into .NET's memory. The caller disposes the array. Null: the file is complete.</summary>
        /// <exception cref="PlatformNotSupportedException">On desktop, where there is no JavaScript.</exception>
        public async Task<Uint8Array?> ReadInJSAsync(CancellationToken cancellationToken = default)
        {
            if (!OperatingSystem.IsBrowser()) throw new PlatformNotSupportedException("A Uint8Array needs a browser; use ReadAsync on desktop.");
            if (!await WaitForDataAsync(_files.StallTimeout, cancellationToken)) return null;
            var piece = _current;
            _current = default;
            Read(piece.Length);
            return piece.InJS ?? new Uint8Array(piece.Bytes.ToArray());
        }

        /// <summary>The rest of the file as a stream, for code that takes one. Only its asynchronous reads work. Disposing it disposes this.</summary>
        public Stream AsStream() => new ReadStream(this);

        /// <summary>Ends the transfer; the other device stops when the file is not complete.</summary>
        public ValueTask DisposeAsync()
        {
            bool stop;
            lock (_gate)
            {
                if (_disposed != 0) return default;
                _disposed = 1;
                stop = _next < File.Size;
            }
            _files.Forget(this);
            _pieces.Writer.TryComplete();
            _current.InJS?.Dispose();
            _current = default;
            while (_pieces.Reader.TryRead(out var p)) p.InJS?.Dispose();
            if (stop && !Session.Closed.IsCompleted) HiveFiles.SendCredit(Session, Id, 0);
            return default;
        }

        private sealed class ReadStream(HiveFileDownload download) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => download.Position; set => throw new NotSupportedException(); }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => download.ReadAsync(buffer, cancellationToken);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => download.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read this stream asynchronously.");
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override ValueTask DisposeAsync() { GC.SuppressFinalize(this); return download.DisposeAsync(); }
            protected override void Dispose(bool disposing) { if (disposing) _ = download.DisposeAsync(); base.Dispose(disposing); }
        }
    }
}
