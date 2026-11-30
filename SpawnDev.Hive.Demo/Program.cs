using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using SpawnDev;
using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.Cryptography;
using SpawnDev.Hive.Demo;
using SpawnDev.Hive.Demo.UnitTests;

var buildTimestamp = typeof(Program).Assembly
    .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
    .OfType<System.Reflection.AssemblyMetadataAttribute>()
    .FirstOrDefault(a => a.Key == "BuildTimestamp")?.Value ?? "unknown";
Console.WriteLine($"SpawnDev.Hive.Demo build: {buildTimestamp}");

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.Services.AddSpawnJSRuntime();

// The browser's crypto (SubtleCrypto). The shared tests run against it on this lane.
builder.Services.AddScoped<BrowserWASMCrypto>();

// Unit tests
builder.Services.AddScoped<WasmHiveTests>();

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
var host = builder.Build();
await host.Services.StartBackgroundServices();
await host.RunAsync();
