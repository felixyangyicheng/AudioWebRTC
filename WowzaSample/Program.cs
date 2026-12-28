using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

// ── Service registration — each concern lives in its own Startup.*.cs file ──
builder.AddAppCors();
builder.AddAppAuth();
builder.AddAppSignalR();
builder.AddAppState();
builder.AddAppBlazor();

var app = builder.Build();

// #10: tell every connected client WHY the socket is closing — the browser's
// R4 cold-reconnect then honestly shows "server updating" instead of a bare
// "connection lost". Best-effort 2 s window, never blocks shutdown.
{
    var hub = app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<WowzaSample.Hubs.WebRTCHub>>();
    app.Lifetime.ApplicationStopping.Register(() =>
    {
        try
        {
            hub.Clients.All
               .SendAsync("serverShuttingDown", "The server is updating — reconnecting automatically.")
               .Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // best-effort farewell; the sockets close regardless
        }
    });
}

// ── HTTP pipeline + endpoints ──
app.UseAppPipeline();
app.MapAuthEndpoints();
app.MapAppEndpoints();

app.Run();

// C13: expose the entry point to WebApplicationFactory<Program> integration tests.
public partial class Program
{
}
