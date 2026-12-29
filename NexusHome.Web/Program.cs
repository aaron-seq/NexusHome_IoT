using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using NexusHome.Web;
using NexusHome.Web.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// The API serves this client, so its address is the page's own unless ApiBaseUrl names another.
var apiAddress = builder.Configuration["ApiBaseUrl"] is { Length: > 0 } configured
    ? configured.TrimEnd('/') + "/"
    : builder.HostEnvironment.BaseAddress;

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(apiAddress), Timeout = TimeSpan.FromSeconds(20) });
builder.Services.AddScoped<Session>();
builder.Services.AddScoped<ApiClient>();
builder.Services.AddScoped<LiveUpdates>();

await builder.Build().RunAsync();
