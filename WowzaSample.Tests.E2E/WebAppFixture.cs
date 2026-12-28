using System.Diagnostics;
using System.Net;

using Xunit;

namespace WowzaSample.Tests.E2E;

/// <summary>
/// T1: hosts the real app (dotnet run) on a fixed port and exposes the base
/// url. Tests opt out unless E2E_ENABLED=1 AND Playwright browsers are
/// installed, so plain `dotnet test` on machines without browsers stays green.
/// </summary>
public sealed class WebAppFixture : IAsyncLifetime
{
    public const string Url = "http://127.0.0.1:5299";
    public const string EnvFlag = "E2E_ENABLED";

    public static bool Enabled => Environment.GetEnvironmentVariable(EnvFlag) == "1";

    private Process? _app;

    public async Task InitializeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        await StartAppAsync();
    }

    /// <summary>#20: kill the app mid-test and bring it back (Data Protection
    /// keys are machine-ephemeral, so old auth cookies die with the process —
    /// exactly the deploy scenario the browser must survive).</summary>
    public async Task RestartAppAsync()
    {
        if (_app is { HasExited: false })
        {
            _app.Kill(entireProcessTree: true);
            _app.WaitForExit();
        }
        _app?.Dispose();
        _app = null;

        await StartAppAsync();
    }

    private async Task StartAppAsync()
    {
        var repoRoot = FindRepoRoot();
        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{Path.Combine(repoRoot, "WowzaSample", "WowzaSample.csproj")}\" --no-build --no-launch-profile --urls {Url}",
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

        _app = Process.Start(start) ?? throw new InvalidOperationException("failed to start app");

        // Poll /health up to 60 s.
        using var http = new HttpClient();
        for (var i = 0; i < 120; i++)
        {
            try
            {
                var resp = await http.GetAsync(Url + "/health");
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch
            {
                // not up yet
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("app did not become healthy within 60 s");
    }

    public Task DisposeAsync()
    {
        if (_app is { HasExited: false })
        {
            _app.Kill(entireProcessTree: true);
            _app.Dispose();
        }

        return Task.CompletedTask;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WowzaSample.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

[CollectionDefinition(Name)]
public class WebAppCollection : ICollectionFixture<WebAppFixture>
{
    public const string Name = "web-app";
}
