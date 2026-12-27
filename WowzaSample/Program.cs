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

// C13: expose the entry point to WebApplicationFactory<Program> integration tests.
public partial class Program
{
}
