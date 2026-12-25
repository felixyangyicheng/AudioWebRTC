using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using WowzaSample.Components.Dialogs;
using WowzaSample.Services;

// Interactive-WebAssembly entry point (perf P16). Home and its dialogs run
// fully in the browser: JS interop is in-process and the SignalR circuit
// carries no per-action traffic. The WebAssembly router bootstraps the pages
// from this assembly via MapRazorComponents().AddAdditionalAssemblies(...).
var builder = WebAssemblyHostBuilder.CreateDefault(args);

builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<WebRTCService>();
builder.Services.AddScoped<SignalingService>();
builder.Services.AddScoped<IMediaBridge>(sp => sp.GetRequiredService<WebRTCService>());
builder.Services.AddScoped<ISignaling>(sp => sp.GetRequiredService<SignalingService>());
builder.Services.AddScoped<CallSession>();

await builder.Build().RunAsync();
