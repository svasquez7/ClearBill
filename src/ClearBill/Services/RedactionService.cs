using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClearBill.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace ClearBill.Services;

public sealed class OnDeviceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Finds personal identifiers with Gemini Nano (on-device) plus deterministic patterns, replaces them with
/// tokens like [PERSON_1], and restores them locally. The token map never leaves the browser.
/// </summary>
public sealed partial class RedactionService(HybridAiClient ai)
{
    // Gemini Nano in Chrome has a ~9k token window shared by the system prompt, input and output.
    private const int ChunkChars = 3500;

    private static readonly Dictionary<string, string> TokenPrefix = new()
    {
        ["PERSON_NAME"] = "PERSON",
        ["ADDRESS"] = "ADDRESS",
        ["DATE_OF_BIRTH"] = "DOB",
        ["PHONE"] = "PHONE",
        ["EMAIL"] = "EMAIL",
        ["ID_NUMBER"] = "ID",
        ["SSN"] = "SSN",
    };

    private static readonly (string Type, Regex Pattern, int Group)[] Patterns =
    [
        ("SSN", SsnRegex(), 0),
        ("EMAIL", EmailRegex(), 0),
        ("PHONE", PhoneRegex(), 0),
        ("DATE_OF_BIRTH", DobRegex(), 1),
        ("ID_NUMBER", LabeledIdRegex(), 1),
        ("ADDRESS", StreetRegex(), 0),
        ("PERSON_NAME", LabeledNameRegex(), 1),
    ];

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <param name="useOnDeviceModel">False = pattern-only mode (user consented after no local model was available).</param>
    public async Task<RedactionResult> RedactAsync(string bill, string eob, bool useOnDeviceModel, Action<string, double?>? status = null)
    {
        var result = new RedactionResult { OriginalBill = bill, OriginalEob = eob, PatternOnly = !useOnDeviceModel };
        var combined = bill + "\n" + eob;
        var found = new List<(DetectedEntity Entity, DetectedBy By)>();

        if (useOnDeviceModel)
        {
            var chunks = Chunk(combined).ToList();
            for (var i = 0; i < chunks.Count; i++)
            {
                status?.Invoke($"Finding personal details: part {i + 1} of {chunks.Count}", (double)i / chunks.Count);
                AiResult response;
                try
                {
                    response = await ai.DetectEntitiesAsync(chunks[i]);
                }
                catch (JSException ex)
                {
                    throw new OnDeviceUnavailableException(
                        "The on-device model isn't available, so nothing was sent anywhere. " + ex.Message, ex);
                }

                result.ModelSources.Add(response.Source);
                if (!response.RanOnDevice)
                {
                    // Should be impossible with ONLY_ON_DEVICE; fail closed if it ever happens.
                    throw new OnDeviceUnavailableException($"Redaction reported running in '{response.Source}', so it was rejected.");
                }

                foreach (var entity in ParseEntities(response.Text))
                    found.Add((entity, DetectedBy.OnDeviceModel));
            }
        }

        status?.Invoke("Running pattern checks and leak check…", useOnDeviceModel ? 1 : null);
        foreach (var (type, pattern, group) in Patterns)
        {
            foreach (Match m in pattern.Matches(combined))
            {
                var value = m.Groups[group].Value.Trim();
                if (value.Length > 0) found.Add((new DetectedEntity(value, type), DetectedBy.Pattern));
            }
        }

        foreach (var (entity, by) in found)
            AddEntity(result, combined, entity, by);

        Apply(result);
        return result;
    }

    /// <summary>User asks to hide something the detectors missed.</summary>
    public void AddManual(RedactionResult result, string text)
    {
        text = text.Trim();
        if (text.Length < 2) return;
        AddEntity(result, result.OriginalBill + "\n" + result.OriginalEob, new DetectedEntity(text, "ID_NUMBER"), DetectedBy.User,
            mustAppear: false);
        Apply(result);
    }

    /// <summary>User says a redaction is unnecessary (e.g. the clinic's own phone number).</summary>
    public void Remove(RedactionResult result, RedactionHit hit)
    {
        result.Hits.Remove(hit);
        result.Allowed.Add(hit.Value);
        foreach (var alias in hit.Aliases) result.Allowed.Add(alias);
        Apply(result);
    }

    /// <summary>
    /// Redacts free text the user types (e.g. a question): known details become their existing tokens, and anything
    /// the patterns catch that we haven't seen becomes [REDACTED]. Used before a prompt that might reach the cloud.
    /// </summary>
    public string RedactFreeText(RedactionResult result, string text)
    {
        var replacements = result.Hits
            .SelectMany(h => h.Aliases.Prepend(h.Value).Select(v => (Value: v, h.Token)))
            .OrderByDescending(r => r.Value.Length);
        foreach (var (value, token) in replacements)
        {
            var regex = new Regex($"(?<![A-Za-z0-9]){Regex.Escape(value)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
            text = regex.Replace(text, token);
        }
        foreach (var (_, pattern, group) in Patterns)
        {
            text = pattern.Replace(text, m =>
            {
                var g = m.Groups[group];
                if (result.Allowed.Contains(g.Value.Trim()) || TokenRegex().IsMatch(g.Value)) return m.Value;
                return m.Value[..(g.Index - m.Index)] + "[REDACTED]" + m.Value[(g.Index - m.Index + g.Length)..];
            });
        }
        return text;
    }

    /// <summary>Puts the real values back. Runs locally on text that came back from the cloud.</summary>
    public string Restore(RedactionResult? result, string? text)
    {
        if (result is null || string.IsNullOrEmpty(text)) return text ?? "";
        foreach (var hit in result.Hits.OrderByDescending(h => h.Token.Length))
            text = text.Replace(hit.Token, hit.Value, StringComparison.Ordinal);
        return text;
    }

    /// <summary>Original text with each redacted value highlighted.</summary>
    public MarkupString HighlightOriginal(RedactionResult result, string text)
    {
        var values = result.Hits
            .SelectMany(h => h.Aliases.Prepend(h.Value).Select(v => (Value: v, h.Token)))
            .OrderByDescending(v => v.Value.Length)
            .ToList();
        if (values.Count == 0) return new MarkupString(WebUtility.HtmlEncode(text));

        var alternation = string.Join("|", values.Select(v => Regex.Escape(v.Value)));
        var regex = new Regex($"(?<![A-Za-z0-9])(?:{alternation})(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
        var sb = new StringBuilder();
        var last = 0;
        foreach (Match m in regex.Matches(text))
        {
            sb.Append(WebUtility.HtmlEncode(text[last..m.Index]));
            var token = values.First(v => v.Value.Equals(m.Value, StringComparison.OrdinalIgnoreCase)).Token;
            sb.Append($"<mark title=\"{token}\">{WebUtility.HtmlEncode(m.Value)}</mark>");
            last = m.Index + m.Length;
        }
        sb.Append(WebUtility.HtmlEncode(text[last..]));
        return new MarkupString(sb.ToString());
    }

    /// <summary>Redacted text with tokens styled.</summary>
    public static MarkupString HighlightTokens(string text) =>
        new(TokenRegex().Replace(WebUtility.HtmlEncode(text), m => $"<span class=\"token\">{m.Value}</span>"));

    // ------------------------------------------------------------------ internals

    private static IEnumerable<DetectedEntity> ParseEntities(string json)
    {
        json = json.Trim();
        if (json.StartsWith("```")) json = json.Trim('`').Replace("json", "", StringComparison.OrdinalIgnoreCase).Trim();
        EntityEnvelope? envelope = null;
        try { envelope = JsonSerializer.Deserialize<EntityEnvelope>(json, Json); }
        catch (JsonException) { /* malformed output: patterns still run */ }
        return envelope?.Entities?.Where(e => !string.IsNullOrWhiteSpace(e.Text)) ?? [];
    }

    public sealed record EntityEnvelope(List<DetectedEntity>? Entities);

    private void AddEntity(RedactionResult result, string source, DetectedEntity entity, DetectedBy by, bool mustAppear = true)
    {
        var type = TokenPrefix.ContainsKey(entity.Type) ? entity.Type : "ID_NUMBER";
        var candidates = new List<string>();
        var text = entity.Text.Trim().Trim(',', ';');

        if (!mustAppear || Contains(source, text))
        {
            candidates.Add(text);
        }
        else
        {
            // Model may have normalized whitespace or joined lines (common for addresses): keep parts that really appear.
            candidates.AddRange(text.Split(new[] { ',', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p.Length >= 4 && Contains(source, p)));
        }

        foreach (var value in candidates)
        {
            if (result.Allowed.Contains(value)) continue;
            if (LooksLikeMoney(value)) continue; // never hide dollar amounts
            // Bare 5-character codes from the model are almost always CPT/HCPCS codes, not IDs.
            // (Labeled IDs like "Group #: 88421" come from the pattern detector and are kept.)
            if (by == DetectedBy.OnDeviceModel && ProcedureCodeRegex().IsMatch(value)) continue;

            var existing = result.Hits.FirstOrDefault(h =>
                h.Value.Equals(value, StringComparison.OrdinalIgnoreCase) ||
                h.Aliases.Contains(value, StringComparer.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.DetectedBy != by && existing.DetectedBy != DetectedBy.User)
                    existing.DetectedBy = DetectedBy.ModelAndPattern;
                continue;
            }

            var prefix = TokenPrefix[type];
            var n = result.Hits
                .Where(h => h.Token.StartsWith($"[{prefix}_", StringComparison.Ordinal))
                .Select(h => int.Parse(h.Token[(prefix.Length + 2)..^1]))
                .DefaultIfEmpty(0)
                .Max() + 1;
            var hit = new RedactionHit { Token = $"[{prefix}_{n}]", Value = value, Type = type, DetectedBy = by };

            // A last name on its own ("Ms. Reyes", "REYES, JORDAN") maps to the same person token.
            if (type == "PERSON_NAME")
            {
                var parts = value.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var surname = value.Contains(',') ? parts[0] : parts[^1];
                    if (surname.Length >= 3 && surname.All(char.IsLetter) &&
                        !result.Hits.Any(h => h.Aliases.Contains(surname, StringComparer.OrdinalIgnoreCase)))
                        hit.Aliases.Add(surname);
                }
            }

            result.Hits.Add(hit);
        }
    }

    private void Apply(RedactionResult result)
    {
        var replacements = result.Hits
            .SelectMany(h => h.Aliases.Prepend(h.Value).Select(v => (Value: v, h.Token)))
            .OrderByDescending(r => r.Value.Length)
            .ToList();

        string Redact(string text)
        {
            foreach (var (value, token) in replacements)
            {
                var regex = new Regex($"(?<![A-Za-z0-9]){Regex.Escape(value)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
                text = regex.Replace(text, token);
            }
            return text;
        }

        result.RedactedBill = Redact(result.OriginalBill);
        result.RedactedEob = Redact(result.OriginalEob);
        result.LeakCheck = LeakCheck(result.RedactedBill + "\n" + result.RedactedEob, result.Allowed);
    }

    private static List<string> LeakCheck(string redacted, HashSet<string> allowed)
    {
        var withoutTokens = TokenRegex().Replace(redacted, " ");
        return Patterns
            .Where(p => p.Type != "ADDRESS") // street pattern also matches the provider's public address
            .SelectMany(p => p.Pattern.Matches(withoutTokens)
                .Select(m => m.Groups[p.Group].Value.Trim())
                .Where(v => !allowed.Contains(v))
                .Select(v => $"{p.Type}: {v}"))
            .Distinct()
            .ToList();
    }

    private static bool Contains(string source, string value) =>
        source.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeMoney(string value) => value.Length < 2 || MoneyRegex().IsMatch(value);

    private static IEnumerable<string> Chunk(string text)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (sb.Length + line.Length > ChunkChars && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            sb.AppendLine(line);
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }

    [GeneratedRegex(@"\b\d{3}-\d{2}-\d{4}\b")]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"\b[\w.+-]+@[\w-]+(?:\.[\w-]+)+\b")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<!\d)\(?\d{3}\)?[\s.-]?\d{3}[\s.-]\d{4}(?!\d)")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"\b(?:dob|d\.o\.b\.|date of birth|birth ?date)\s*[:#]?\s*(\d{1,2}[/-]\d{1,2}[/-]\d{2,4})", RegexOptions.IgnoreCase)]
    private static partial Regex DobRegex();

    // "Member ID: X123", "Patient Account #: 448812", "Claim #: 2026-0922-55810", "Group #: 88421"
    [GeneratedRegex(@"\b(?:(?:member|subscriber|patient|account|acct|policy|group|claim|guarantor|mrn|record)\s+){0,2}(?:member|subscriber|patient|account|acct|policy|group|claim|guarantor|mrn|record)\s*(?:id|no\.?|number|#)?\s*[:#]\s*((?=[A-Z0-9-]{4,})[A-Z0-9-]*\d[A-Z0-9-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex LabeledIdRegex();

    [GeneratedRegex(@"\b\d{1,6}[ \t]+(?:[A-Za-z0-9.']+[ \t]){1,4}(?:St|Street|Ave|Avenue|Rd|Road|Blvd|Boulevard|Dr|Drive|Ln|Lane|Ct|Court|Way|Pl|Place|Pkwy|Parkway|Cir|Circle|Ter|Terrace)\b\.?(?:,?[ \t]*(?:Apt|Unit|Suite|Ste|#)\.?[ \t]*[A-Za-z0-9-]+)?")]
    private static partial Regex StreetRegex();

    // "Patient Name: REYES, JORDAN A", "Guarantor: Jordan A. Reyes", "Member: Jordan A. Reyes"
    [GeneratedRegex(@"\b(?i:patient(?:[ \t]+name)?|guarantor|member|subscriber|insured|responsible[ \t]+party)[ \t]*:[ \t]*([A-Z][A-Za-z'.-]+(?:,?[ ][A-Z][A-Za-z'.-]*){1,3})")]
    private static partial Regex LabeledNameRegex();

    [GeneratedRegex(@"^-?\$\s?-?[\d,]+(?:\.\d{2})?$|^-?[\d,]+\.\d{2}$")]
    private static partial Regex MoneyRegex();

    [GeneratedRegex(@"^(?:\d{5}|[A-Z]\d{4}|\d{4}[A-Z])$", RegexOptions.IgnoreCase)]
    private static partial Regex ProcedureCodeRegex();

    [GeneratedRegex(@"\[[A-Z]+_\d+\]")]
    private static partial Regex TokenRegex();
}
