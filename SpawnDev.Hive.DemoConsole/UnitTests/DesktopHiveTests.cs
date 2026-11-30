using SpawnDev.Hive.Demo.Shared.UnitTests;
using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.Hive.DemoConsole.UnitTests
{
    /// <summary>The shared Hive tests on the desktop lane, against System.Security.Cryptography and the SIPSorcery fork.</summary>
    public class DesktopHiveTests : HiveTestBase
    {
        public DesktopHiveTests(DotNetCrypto crypto) : base(crypto) { }

        /// <summary>The test server's embedded tracker; the harness passes its URL as TEST_SERVER_URL.</summary>
        protected override string TrackerUrl
        {
            get
            {
                var baseUrl = Environment.GetEnvironmentVariable("TEST_SERVER_URL")
                    ?? throw new InvalidOperationException("TEST_SERVER_URL is not set; run the desktop tests through PlaywrightMultiTest.");
                return baseUrl.TrimEnd('/').Replace("https://", "wss://").Replace("http://", "ws://") + "/announce";
            }
        }

        /// <summary>Pins the test server's certificate by its SHA-256 (TEST_SERVER_CERT_SHA256, set by the harness), as Swarm's desktop lane does.</summary>
        protected override Action<System.Net.WebSockets.ClientWebSocketOptions>? TrackerSocketOptions
        {
            get
            {
                var pin = Environment.GetEnvironmentVariable("TEST_SERVER_CERT_SHA256")
                    ?? throw new InvalidOperationException("TEST_SERVER_CERT_SHA256 is not set; run the desktop tests through PlaywrightMultiTest.");
                return o => o.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    errors == System.Net.Security.SslPolicyErrors.None
                    || (cert != null && string.Equals(cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase));
            }
        }
    }
}
