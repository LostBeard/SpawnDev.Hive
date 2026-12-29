using Uint8Array = SpawnDev.SpawnJS.JSObjects.Uint8Array;

namespace SpawnDev.Hive.Files
{
    /// <summary>
    /// A file by its content: what it is called and where it lies plays no part, and is never said to another device.
    /// </summary>
    /// <param name="ContentId"><c>sha256:</c> and 64 lower-case hex digits.</param>
    /// <param name="Size">Its length in bytes.</param>
    public sealed record HiveFileId(string ContentId, long Size)
    {
        /// <summary>Whether the id has the one form that is accepted, and the size is at least 1.</summary>
        public bool IsValid => Size > 0 && ContentId is { Length: 71 } id && id.StartsWith("sha256:", StringComparison.Ordinal) && id.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;
    }

    /// <summary>
    /// How an app reads a file that it gives to other devices. Opened for one transfer, read from its first byte forwards by one reader, then disposed.
    /// </summary>
    public abstract class HiveFileReader : IAsyncDisposable
    {
        /// <summary>Reads at most <c>buffer.Length</c> bytes from <paramref name="offset"/> on. 0 means that the file ends there, which breaks the transfer off.</summary>
        public abstract ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken);

        /// <summary>
        /// Browser: the same for a store whose bytes are in JavaScript, so they never pass through .NET. Exactly <paramref name="count"/> bytes, in an array that the caller
        /// disposes. Null (the default): <see cref="ReadAsync"/> is used.
        /// </summary>
        public virtual Task<Uint8Array?> ReadInJSAsync(long offset, int count, CancellationToken cancellationToken) => Task.FromResult<Uint8Array?>(null);

        /// <summary>Closes the file.</summary>
        public virtual ValueTask DisposeAsync() { GC.SuppressFinalize(this); return default; }
    }
}
