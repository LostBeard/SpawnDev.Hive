using SpawnDev.SpawnJS.Cryptography;

namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>Tests shared by the desktop and browser lanes; each lane passes its platform's real crypto.</summary>
    public abstract partial class HiveTestBase
    {
        /// <summary>The platform's crypto.</summary>
        protected IPortableCrypto Crypto { get; }

        protected HiveTestBase(IPortableCrypto crypto) { Crypto = crypto; }

        protected static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
