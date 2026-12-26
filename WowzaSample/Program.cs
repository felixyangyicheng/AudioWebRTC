var builder = WebApplication.CreateBuilder(args);

// ── Service registration — each concern lives in its own Startup.*.cs file ──
builder.AddAppCors();
builder.AddAppAuth();
builder.AddAppSignalR();
builder.AddAppState();
builder.AddAppBlazor();

var app = builder.Build();

// ── HTTP pipeline + endpoints ──
app.UseAppPipeline();
app.MapAuthEndpoints();
app.MapAppEndpoints();

app.Run();
