using SpawnDev.Hive.Demo.Shared.UnitTests;
using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.Hive.DemoConsole.UnitTests
{
    /// <summary>The shared Hive tests on the desktop lane, against System.Security.Cryptography and the SIPSorcery fork.</summary>
    public class DesktopHiveTests : HiveTestBase
    {
        public DesktopHiveTests(DotNetCrypto crypto) : base(crypto) { }
    }
}
