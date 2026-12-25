using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

// Bootstrap entry point for the interactive-WebAssembly render mode.
// All components currently run in InteractiveServer mode (see WowzaSample/Components/Pages/Home.razor);
// this assembly is wired through MapRazorComponents().AddInteractiveWebAssemblyRenderMode()
// and will host components moved to Auto/WASM in the future.
var builder = WebAssemblyHostBuilder.CreateDefault(args);

await builder.Build().RunAsync();
