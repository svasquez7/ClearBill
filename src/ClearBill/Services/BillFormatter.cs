using System.Text;
using System.Text.RegularExpressions;
using ClearBill.Models;
using Microsoft.JSInterop;

namespace ClearBill.Services;

/// <summary>
/// Restores bill-like layout to text pasted from a PDF (where line breaks are lost).
/// Step 1: deterministic line-break rules (instant, whitespace-only changes).
/// Step 2 (optional): Gemini Nano refines the layout on-device. Its output is accepted only if the
/// sequence of words/numbers is identical, so the model can never alter an amount or code.
/// </summary>
public sealed partial class BillFormatter(HybridAiClient ai)
{
    private const int ChunkChars = 1800;

    /// <summary>Text that is long but has very few lines was probably copied from a PDF.</summary>
    public static bool LooksUnformatted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length < 200) return false;
        var lines = trimmed.Split('\n').Length;
        return lines < 6 || trimmed.Length / (double)lines > 140;
    }

    public sealed record TidyResult(string Text, int ModelChunks, int TotalChunks);

    public async Task<TidyResult> TidyAsync(string text, bool useOnDeviceModel, Action<string, double?>? progress = null)
    {
        var heuristic = HeuristicFormat(text);
        if (!useOnDeviceModel) return new TidyResult(heuristic, 0, 0);

        var chunks = ChunkLines(heuristic).ToList();
        var output = new List<string>();
        var accepted = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            progress?.Invoke($"Tidying part {i + 1} of {chunks.Count} on this device…", (double)i / chunks.Count);
            var chunk = chunks[i];
            try
            {
                var result = await ai.TidyLayoutAsync(chunk);
                var candidate = StripFences(result.Text);
                if (result.RanOnDevice && SameContent(chunk, candidate))
                {
                    output.Add(candidate.TrimEnd());
                    accepted++;
                    continue;
                }
            }
            catch (JSException)
            {
                // No on-device model: keep the rule-based layout.
            }
            output.Add(chunk.TrimEnd());
        }
        progress?.Invoke("Done", 1);
        return new TidyResult(AlignColumns(string.Join("\n", output)), accepted, chunks.Count);
    }

    /// <summary>Whitespace-only reformatting: inserts line breaks before fields, charge rows and totals.</summary>
    public static string HeuristicFormat(string text)
    {
        var t = text.Replace("\r\n", "\n");
        t = MultiSpaceRegex().Replace(t, " ");
        t = LabelRegex().Replace(t, "\n${label}");
        t = SectionRegex().Replace(t, "\n");
        t = ChargeRowRegex().Replace(t, "\n");
        t = EobRowRegex().Replace(t, "\n$1");
        t = NoteCodeRegex().Replace(t, "\n");
        var lines = t.Split('\n').Select(l => l.Trim());
        var joined = BlankLinesRegex().Replace(string.Join("\n", lines), "\n\n").Trim();
        return AlignColumns(joined);
    }

    /// <summary>Pads charge and EOB rows into columns. Never truncates or changes content.</summary>
    public static string AlignColumns(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            var charge = ChargeLineRegex().Match(line.Trim());
            var eob = EobLineRegex().Match(line.Trim());
            if (charge.Success)
            {
                sb.Append(charge.Groups["date"].Value.PadRight(12))
                  .Append(charge.Groups["code"].Value.PadRight(8))
                  .Append(charge.Groups["desc"].Value.Trim().PadRight(44))
                  .Append(' ')
                  .Append(charge.Groups["amt"].Value.PadLeft(12));
            }
            else if (eob.Success)
            {
                sb.Append(eob.Groups["svc"].Value.Trim().PadRight(22));
                foreach (var g in new[] { "n1", "n2", "n3", "n4" })
                    sb.Append(eob.Groups[g].Value.PadLeft(11));
                if (eob.Groups["note"].Success) sb.Append("   ").Append(eob.Groups["note"].Value.Trim());
            }
            else
            {
                sb.Append(line);
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static bool SameContent(string a, string b) =>
        Tokens(a).SequenceEqual(Tokens(b), StringComparer.Ordinal);

    private static IEnumerable<string> Tokens(string s) =>
        s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static string StripFences(string text)
    {
        text = text.Trim();
        if (!text.StartsWith("```")) return text;
        var firstNewline = text.IndexOf('\n');
        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewline > 0 && lastFence > firstNewline ? text[(firstNewline + 1)..lastFence] : text;
    }

    private static IEnumerable<string> ChunkLines(string text)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (sb.Length + line.Length > ChunkChars && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            sb.Append(line).Append('\n');
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLinesRegex();

    // Consumes the whole label so a shorter label inside it ("Account" in "Patient Account #:") can't match again.
    [GeneratedRegex(@"[ \t]+(?<label>(?:Patient Name|Patient Account|Patient Billing|Patient|Guarantor|Mailing Address|Billing Office|Phone|DOB|Date of Birth|Member ID|Member|Subscriber|Insurance on file|Insurance|Group|Claim|Date of Service|Attending|Provider|Referring Physician|Statement Date|Processed|Account No|Account|Email|Address)[ \t]*(?:#|No\.?|Number|ID)?[ \t]*:)", RegexOptions.IgnoreCase)]
    private static partial Regex LabelRegex();

    [GeneratedRegex(@"[ \t]+(?=(?:TOTAL CHARGES|TOTALS|TOTAL DUE|INSURANCE PAYMENTS|INSURANCE ADJUSTMENTS|AMOUNT DUE FROM PATIENT|AMOUNT DUE|BALANCE DUE|PATIENT STATEMENT|STATEMENT OF ACCOUNT|EXPLANATION OF BENEFITS|NOTE CODES|DATE CODE DESCRIPTION|DATE CODE|SERVICE BILLED|Please pay|Payment due|Accounts unpaid|Your in-network|A self-pay|No good faith|Emergency Department)\b)")]
    private static partial Regex SectionRegex();

    // "09/22/2026 99285 ..." starts a charge line.
    [GeneratedRegex(@"[ \t]+(?=\d{1,2}/\d{1,2}/\d{2,4}[ \t]+(?:\d{5}|[A-Z]\d{4}|\d{4}[A-Z])\b)")]
    private static partial Regex ChargeRowRegex();

    // "Lab - CBC (85025) 186.00 ..." starts an EOB row. Consumes the row name so it isn't split.
    [GeneratedRegex(@"[ \t]+((?:(?:[A-Z](?:[a-z]|-[A-Z])[A-Za-z-]*|[A-Z]{1,3})(?:[ \t]+-)?[ \t]+)*(?:[A-Z](?:[a-z]|-[A-Z])[A-Za-z-]*|[A-Z]{1,3})[ \t]*\((?:\d{5}|[A-Z]\d{4})\))")]
    private static partial Regex EobRowRegex();

    // "D17 Duplicate of ..." note-code explanations.
    [GeneratedRegex(@"[ \t]+(?=[A-Z]\d{2}[ \t]+[A-Z][a-z]+[ \t]+(?:of|in|to|a|the|not|is)\b)")]
    private static partial Regex NoteCodeRegex();

    [GeneratedRegex(@"^(?<date>\d{1,2}/\d{1,2}/\d{2,4})\s+(?<code>(?:\d{5}|[A-Z]\d{4}|\d{4}[A-Z]))\s+(?<desc>.+?)\s+(?<amt>-?\$?-?[\d,]+\.\d{2})$")]
    private static partial Regex ChargeLineRegex();

    [GeneratedRegex(@"^(?<svc>.+?\((?:\d{5}|[A-Z]\d{4})\))\s+(?<n1>[\d,]+\.\d{2})\s+(?<n2>[\d,]+\.\d{2})\s+(?<n3>[\d,]+\.\d{2})\s+(?<n4>[\d,]+\.\d{2})(?:\s+(?<note>.+))?$")]
    private static partial Regex EobLineRegex();
}
