using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Collections.Generic;
using WowzaSample.Hubs;
using WowzaSample.Services;
using WowzaSample.Components;

var builder = WebApplication.CreateBuilder(args);

// Cross-origin policy — restricted to localhost origins for development.
// For production, replace with your actual domain(s).
builder.Services.AddCors(o => o.AddPolicy("CorsPolicy", b =>
{
    b.WithOrigins(
        "https://localhost:5001",
        "http://localhost:5000",
        "https://localhost:44393",
        "http://localhost:17721"
    )
     .AllowAnyMethod()
     .AllowAnyHeader()
     .AllowCredentials();
}));

// SignalR: optionally attach a Redis backplane (config key "SignalR:Redis")
// so broadcast fan-out (updateUserList / incomingCall / ...) works across
// multiple app instances. Note: hub domain state (CallRegistry) is still
// per-process; move it to a distributed store before scaling out writes.
var signalr = builder.Services.AddSignalR();
var redisBackplane = builder.Configuration["SignalR:Redis"];
if (!string.IsNullOrWhiteSpace(redisBackplane))
{
    signalr.AddStackExchangeRedis(redisBackplane);
}

// Blazor Web App with interactive server + WebAssembly components
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents();

// Thread-safe in-memory state for the signaling hub (users / calls / offers).
builder.Services.AddSingleton<CallRegistry>();

// Toast notification service (scoped per circuit)
builder.Services.AddScoped<WowzaSample.Components.Dialogs.ToastService>();

// Call orchestration (scoped per circuit): bridges + testable state machine
builder.Services.AddScoped<WebRTCService>();
builder.Services.AddScoped<SignalingService>();
builder.Services.AddScoped<IMediaBridge>(sp => sp.GetRequiredService<WebRTCService>());
builder.Services.AddScoped<ISignaling>(sp => sp.GetRequiredService<SignalingService>());
builder.Services.AddScoped<CallSession>();

var app = builder.Build();

app.UseStaticFiles();
app.UseCors("CorsPolicy");
app.UseAntiforgery();

app.MapHub<WebRTCHub>("/Hubs/WebRTCHub");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddInteractiveWebAssemblyRenderMode();

app.Run();
