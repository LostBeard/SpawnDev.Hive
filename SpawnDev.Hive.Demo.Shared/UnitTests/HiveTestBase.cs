namespace SpawnDev.Hive.Demo.Shared.UnitTests
{
    /// <summary>Tests shared by the desktop and browser lanes.</summary>
    public abstract partial class HiveTestBase
    {
        protected static void Expect(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
