using ClearBill.Models;
using Microsoft.JSInterop;

namespace ClearBill.Services;

/// <summary>
/// Thin C# wrapper over wwwroot/js/clearbill-ai.js, which calls the Firebase AI Logic JS SDK.
/// (Firebase AI Logic hybrid inference is only available in the JS SDK, so Blazor reaches it through JS interop.)
/// </summary>
public sealed class HybridAiClient(IJSRuntime js) : IAsyncDisposable
{
    private Task<IJSObjectReference>? _module;

    /// <summary>
    /// Changes on every build (timestamp stamped in by ClearBill.csproj). Appended to JS module URLs so the browser
    /// can never pair new C# with a cached older JS file.
    /// </summary>
    private static readonly string BuildId =
        typeof(HybridAiClient).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildStamp")?.Value
        ?? typeof(HybridAiClient).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];

    private Task<IJSObjectReference> Module =>
        _module ??= js.InvokeAsync<IJSObjectReference>("import", $"./js/clearbill-ai.js?v={BuildId}").AsTask();

    /// <summary>"available", "downloadable", "downloading", "unavailable", "unsupported", or "error: ...".</summary>
    public async Task<string> GetOnDeviceAvailabilityAsync()
    {
        try
        {
            var module = await Module;
            return await module.InvokeAsync<string>("onDeviceAvailability");
        }
        catch (Exception ex)
        {
            return $"error: {ex.Message}";
        }
    }

    /// <summary>Starts or finishes the Gemini Nano download. Call from a button click.</summary>
    public async Task<string> PrepareOnDeviceAsync(Action<double> onProgress)
    {
        var module = await Module;
        using var sink = DotNetObjectReference.Create(new ProgressSink(onProgress));
        return await module.InvokeAsync<string>("prepareOnDevice", TimeSpan.FromMinutes(30), sink);
    }

    public async Task<AiResult> DetectEntitiesAsync(string chunk) =>
        await (await Module).InvokeAsync<AiResult>("detectEntities", TimeSpan.FromMinutes(5), chunk);

    public async Task<AiResult> TranscribeImageAsync(string base64, string mimeType) =>
        await (await Module).InvokeAsync<AiResult>("transcribeImage", TimeSpan.FromMinutes(5), base64, mimeType);

    public async Task<AiResult> TidyLayoutAsync(string chunk) =>
        await (await Module).InvokeAsync<AiResult>("tidyLayout", TimeSpan.FromMinutes(5), chunk);

    // ---- PDF reading (pdf.js, fully local) ----

    private Task<IJSObjectReference>? _pdfModule;

    private Task<IJSObjectReference> PdfModule =>
        _pdfModule ??= js.InvokeAsync<IJSObjectReference>("import", $"./js/pdf-text.js?v={BuildId}").AsTask();

    public async Task<PdfText> LoadPdfAsync(string base64) =>
        await (await PdfModule).InvokeAsync<PdfText>("loadPdf", TimeSpan.FromMinutes(2), base64);

    /// <summary>Downscales large photos in the browser before the on-device model reads them.</summary>
    public async Task<PreparedImage> PrepareImageAsync(string base64, string mimeType) =>
        await (await PdfModule).InvokeAsync<PreparedImage>("prepareImage", TimeSpan.FromMinutes(1), base64, mimeType);

    public async Task<string> RenderPdfPageAsync(int pageNumber) =>
        await (await PdfModule).InvokeAsync<string>("renderPdfPage", TimeSpan.FromMinutes(1), pageNumber);

    public async Task<AiResult> AnalyzeBillAsync(string redactedBill, string redactedEob, Action<string>? onStatus = null)
    {
        var module = await Module;
        using var sink = DotNetObjectReference.Create(new StatusSink(onStatus));
        return await module.InvokeAsync<AiResult>("analyzeBill", TimeSpan.FromMinutes(4),
            redactedBill, redactedEob, Today(), sink);
    }

    public async Task<AiResult> DraftLetterAsync(string redactedBill, string redactedEob, string analysisJson, Action<string>? onStatus = null)
    {
        var module = await Module;
        using var sink = DotNetObjectReference.Create(new StatusSink(onStatus));
        return await module.InvokeAsync<AiResult>("draftLetter", TimeSpan.FromMinutes(4),
            redactedBill, redactedEob, analysisJson, Today(), sink);
    }

    /// <summary>
    /// "Ask about this charge": PREFER_ON_DEVICE, streamed. The prompt must already be redacted, because the SDK
    /// may fall back to the cloud when no on-device model is available.
    /// </summary>
    public async Task<AiResult> AskAboutBillAsync(string redactedPrompt, Action<string> onChunk, Action<string> onStatus, Action onReset)
    {
        var module = await Module;
        using var sink = DotNetObjectReference.Create(new AskSink(onChunk, onStatus, onReset));
        return await module.InvokeAsync<AiResult>("askAboutBill", TimeSpan.FromMinutes(5), redactedPrompt, sink);
    }

    private static string Today() => DateTime.Now.ToString("MMMM d, yyyy");

    public async ValueTask DisposeAsync()
    {
        foreach (var module in new[] { _module, _pdfModule })
        {
            if (module is { IsCompletedSuccessfully: true })
            {
                try { await (await module).DisposeAsync(); } catch (JSDisconnectedException) { }
            }
        }
    }
}

public sealed class ProgressSink(Action<double> onProgress)
{
    [JSInvokable]
    public void OnProgress(double fraction) => onProgress(fraction);
}

public sealed class AskSink(Action<string> onChunk, Action<string> onStatus, Action onReset)
{
    [JSInvokable] public void OnChunk(string text) => onChunk(text);
    [JSInvokable] public void OnStatus(string message) => onStatus(message);
    [JSInvokable] public void OnReset() => onReset();
}

public sealed class StatusSink(Action<string>? onStatus)
{
    [JSInvokable]
    public void OnStatus(string message) => onStatus?.Invoke(message);
}
