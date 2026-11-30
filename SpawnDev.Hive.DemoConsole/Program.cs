using Microsoft.Extensions.DependencyInjection;
using SpawnDev.Hive.DemoConsole.UnitTests;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.UnitTesting;

try
{
    var services = new ServiceCollection();
    services.AddSingleton<DotNetCrypto>();
    services.AddSingleton<DesktopHiveTests>();
    var sp = services.BuildServiceProvider();
    var runner = new UnitTestRunner(sp, true);
    await ConsoleRunner.Run(args, runner);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
return 0;
