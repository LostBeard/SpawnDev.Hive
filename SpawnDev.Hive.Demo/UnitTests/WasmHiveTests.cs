using SpawnDev.Hive.Demo.Shared.UnitTests;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.Hive.Demo.UnitTests
{
    /// <summary>The shared Hive tests on the browser lane, against the browser's SubtleCrypto and RTCPeerConnection.</summary>
    public class WasmHiveTests : HiveTestBase
    {
        public WasmHiveTests(BrowserWASMCrypto crypto) : base(crypto) { }

        /// <summary>The test server's embedded tracker, at this page's origin.</summary>
        protected override string TrackerUrl =>
            SpawnJSRuntime.Instance.Get<string>("window.location.origin").Replace("https://", "wss://").Replace("http://", "ws://") + "/announce";
    }
}
