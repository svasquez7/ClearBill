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

    private Task<IJSObjectReference> Module =>
        _module ??= js.InvokeAsync<IJSObjectReference>("import", "./js/clearbill-ai.js").AsTask();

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

    public async Task<AiResult> AnalyzeBillAsync(string redactedBill, string redactedEob) =>
        await (await Module).InvokeAsync<AiResult>("analyzeBill", TimeSpan.FromMinutes(3),
            redactedBill, redactedEob, Today());

    public async Task<AiResult> DraftLetterAsync(string redactedBill, string redactedEob, string analysisJson) =>
        await (await Module).InvokeAsync<AiResult>("draftLetter", TimeSpan.FromMinutes(3),
            redactedBill, redactedEob, analysisJson, Today());

    private static string Today() => DateTime.Now.ToString("MMMM d, yyyy");

    public async ValueTask DisposeAsync()
    {
        if (_module is { IsCompletedSuccessfully: true })
        {
            try { await (await _module).DisposeAsync(); } catch (JSDisconnectedException) { }
        }
    }
}

public sealed class ProgressSink(Action<double> onProgress)
{
    [JSInvokable]
    public void OnProgress(double fraction) => onProgress(fraction);
}
