namespace ClearBill.Models;

/// <summary>Text returned by a model plus where it actually ran ("ON_DEVICE" or "IN_CLOUD").</summary>
/// <param name="Sent">For cloud calls: the exact prompt text that was sent (already redacted).</param>
public sealed record AiResult(string Text, string Source, string? Model = null, string? Sent = null)
{
    public bool RanOnDevice => Source.Contains("DEVICE", StringComparison.OrdinalIgnoreCase);
}

public sealed record DetectedEntity(string Text, string Type);

public sealed record PdfText(string Text, int PageCount);

public sealed record PreparedImage(string Base64, string MimeType, int Width, int Height, bool Scaled);

public enum DetectedBy { OnDeviceModel, Pattern, ModelAndPattern, User }

/// <summary>One personal identifier that was replaced by a token.</summary>
public sealed class RedactionHit
{
    public required string Token { get; init; }
    public required string Value { get; init; }
    public required string Type { get; init; }
    public DetectedBy DetectedBy { get; set; }
    /// <summary>Other spellings of the same thing that map to this token (e.g. a last name on its own).</summary>
    public List<string> Aliases { get; } = [];
}

public sealed class RedactionResult
{
    public required string OriginalBill { get; init; }
    public required string OriginalEob { get; init; }
    public string RedactedBill { get; set; } = "";
    public string RedactedEob { get; set; } = "";
    public List<RedactionHit> Hits { get; } = [];
    /// <summary>Where each detection call ran. Should be all ON_DEVICE, or empty for pattern-only mode.</summary>
    public List<string> ModelSources { get; } = [];
    public bool PatternOnly { get; init; }
    /// <summary>Anything the pattern detectors still find in the redacted text. Should be empty.</summary>
    public List<string> LeakCheck { get; set; } = [];
    /// <summary>Values the user chose to keep visible (e.g. the clinic's billing phone).</summary>
    public HashSet<string> Allowed { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class BillAnalysis
{
    public string Summary { get; set; } = "";
    public List<LineItem> LineItems { get; set; } = [];
    public List<BillIssue> Issues { get; set; } = [];
    public List<string> QuestionsToAsk { get; set; } = [];
}

public sealed class LineItem
{
    public string Date { get; set; } = "";
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public string Amount { get; set; } = "";
    public string PlainEnglish { get; set; } = "";
}

public sealed class BillIssue
{
    public string Severity { get; set; } = "low";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string EstimatedSavings { get; set; } = "";
}
