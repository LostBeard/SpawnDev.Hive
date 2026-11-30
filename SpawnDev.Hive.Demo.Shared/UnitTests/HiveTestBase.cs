using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>Tests shared by the desktop and browser lanes; each lane passes its platform's real crypto.</summary>
    public abstract partial class HiveTestBase
    {
        /// <summary>The platform's crypto.</summary>
        protected IPortableCrypto Crypto { get; }

        protected HiveTestBase(IPortableCrypto crypto) { Crypto = crypto; }

        /// <summary>The test server's embedded tracker for this lane (wss://.../announce).</summary>
        protected abstract string TrackerUrl { get; }

        /// <summary>The tracker socket's options on this lane (the desktop lane pins the test server's certificate).</summary>
        protected virtual Action<System.Net.WebSockets.ClientWebSocketOptions>? TrackerSocketOptions => null;

        protected static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
