using ClearBill;
using ClearBill.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<HybridAiClient>();
builder.Services.AddScoped<RedactionService>();
builder.Services.AddScoped<BillAnalysisService>();
builder.Services.AddScoped<BillFormatter>();

await builder.Build().RunAsync();
