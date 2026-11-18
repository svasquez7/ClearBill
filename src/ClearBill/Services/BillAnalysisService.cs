using System.Text.Json;
using ClearBill.Models;

namespace ClearBill.Services;

/// <summary>Cloud steps. Only ever receives redacted text from a <see cref="RedactionResult"/>.</summary>
public sealed class BillAnalysisService(HybridAiClient ai)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public sealed record AnalysisOutcome(BillAnalysis Analysis, string RawJson, string Source, string? Model, string? Sent);

    public async Task<AnalysisOutcome> AnalyzeAsync(RedactionResult redaction, Action<string>? onStatus = null)
    {
        var response = await ai.AnalyzeBillAsync(redaction.RedactedBill, redaction.RedactedEob, onStatus);
        var json = StripFences(response.Text);
        var analysis = JsonSerializer.Deserialize<BillAnalysis>(json, Json)
                       ?? throw new InvalidOperationException("The cloud model returned an empty analysis.");
        return new AnalysisOutcome(analysis, json, response.Source, response.Model, response.Sent);
    }

    public Task<AiResult> DraftLetterAsync(RedactionResult redaction, string analysisJson, Action<string>? onStatus = null) =>
        ai.DraftLetterAsync(redaction.RedactedBill, redaction.RedactedEob, analysisJson, onStatus);

    private static string StripFences(string text)
    {
        text = text.Trim();
        if (!text.StartsWith("```")) return text;
        var firstNewline = text.IndexOf('\n');
        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewline > 0 && lastFence > firstNewline ? text[(firstNewline + 1)..lastFence].Trim() : text;
    }
}
