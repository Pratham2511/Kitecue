using System.Text.RegularExpressions;

namespace Kitecue.Core;

public enum AssistantMode
{
    Ask,
    Show,
    Do
}

public enum IntentKind
{
    Unknown,
    LocalDiagnostic,
    FocusOrLaunch,
    Point,
    Invoke,
    PauseReview,
    BlockExport,
    Revise,
    TitleOnly,
    Range,
    Duration,
    CloseApp,
    Dictation,
    Undo,
    Font,
    Select,
    Stop,
    Mute,
    Review,
    AskQuestion,
    CreateShortDraft,
    RequestExport,
    ClearAnnotations
}

public sealed record ParsedIntent(
    IntentKind Kind,
    AssistantMode Mode,
    string RawText,
    string NormalizedText,
    string? TargetQuery = null,
    string? AppName = null,
    string? LiteralText = null,
    string? TitleText = null,
    string? FontName = null,
    int? DurationSeconds = null,
    int? RejectedNumber = null,
    double? RangeStartSeconds = null,
    int? ClipIndex = null,
    bool UseLastTarget = false,
    bool NeedsClarification = false,
    string? ClarificationQuestion = null,
    string? ConstraintAdded = null);

public static partial class LocalIntentParser
{
    private static readonly Dictionary<string, int> WordNumbers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4,
        ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13,
        ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17,
        ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20, ["thirty"] = 30,
        ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["ninety"] = 90,
        ["first"] = 1, ["second"] = 2, ["third"] = 3, ["fourth"] = 4, ["fifth"] = 5
    };

    /// <summary>
    /// Fast local stop detector usable on short interim segments before full ASR completes.
    /// Does NOT trigger on dictation prefixes like "type the words stop...".
    /// </summary>
    public static bool IsFastStopPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var norm = Normalize(text);
        if (norm.StartsWith("type ", StringComparison.Ordinal) ||
            norm.StartsWith("dictate ", StringComparison.Ordinal) ||
            norm.StartsWith("write ", StringComparison.Ordinal))
        {
            return false;
        }

        return norm is "stop" or "stop it" or "stop now" or "stop everything"
            or "wait" or "wait wait" or "pause" or "hold on"
            or "let me review" or "let me review it" or "cancel" or "abort"
            || norm.StartsWith("wait, wait", StringComparison.Ordinal)
            || norm.Contains("let me review", StringComparison.Ordinal);
    }

    public static ParsedIntent Parse(string rawInput)
    {
        string raw = rawInput ?? string.Empty;
        string trimmed = raw.Trim();
        string norm = Normalize(trimmed);

        if (string.IsNullOrEmpty(norm))
            return new ParsedIntent(IntentKind.Unknown, AssistantMode.Ask, raw, norm);

        // 1. Explicit dictation MUST come before stop/action checks (voice case #12: "Type the words stop recording")
        var dictMatch = DictationRegex().Match(trimmed);
        if (dictMatch.Success)
        {
            string literal = dictMatch.Groups["lit"].Value.Trim().Trim('"', '\'');
            // Strip a single trailing ASR-added sentence punctuation mark (. ! ?) while preserving RawText untouched
            if (literal.Length > 1 && literal[^1] is '.' or '!' or '?')
            {
                literal = literal[..^1];
            }
            return new ParsedIntent(
                IntentKind.Dictation,
                AssistantMode.Do,
                raw,
                norm,
                LiteralText: literal);
        }

        // 2. Local diagnostic ("Can you hear me?")
        if (norm.Contains("can you hear me", StringComparison.Ordinal) ||
            norm == "mic test" || norm == "audio test")
        {
            return new ParsedIntent(IntentKind.LocalDiagnostic, AssistantMode.Ask, raw, norm);
        }

        // 3. Mute mic ("Mute the mic")
        if (norm is "mute" or "mute mic" or "mute the mic" or "mute microphone" or "turn off the mic")
        {
            return new ParsedIntent(IntentKind.Mute, AssistantMode.Do, raw, norm);
        }

        // 4. Pause & review ("Wait, wait, let me review it")
        if (norm.Contains("let me review", StringComparison.Ordinal) ||
            (norm.Contains("wait", StringComparison.Ordinal) && norm.Contains("review", StringComparison.Ordinal)))
        {
            return new ParsedIntent(IntentKind.PauseReview, AssistantMode.Ask, raw, norm);
        }

        // 5. Hard stop ("Stop", "Wait", "Pause", "Hold on")
        if (IsFastStopPhrase(trimmed))
        {
            return new ParsedIntent(IntentKind.Stop, AssistantMode.Ask, raw, norm);
        }

        // 6. Negative constraints ("Don't render yet", "Do not export")
        if ((norm.Contains("dont render", StringComparison.Ordinal) ||
             norm.Contains("do not render", StringComparison.Ordinal) ||
             norm.Contains("dont export", StringComparison.Ordinal) ||
             norm.Contains("do not export", StringComparison.Ordinal)))
        {
            return new ParsedIntent(
                IntentKind.BlockExport,
                AssistantMode.Ask,
                raw,
                norm,
                ConstraintAdded: SessionConstraints.BlockExport);
        }

        // 7. Leave it open / review mode ("Leave it open for me")
        if (norm.Contains("leave it open", StringComparison.Ordinal) ||
            norm == "review" || norm == "enter review")
        {
            return new ParsedIntent(IntentKind.Review, AssistantMode.Ask, raw, norm);
        }

        // 8. Clear annotations
        if (norm is "clear" or "clear overlay" or "clear annotations" or "hide overlay")
        {
            return new ParsedIntent(IntentKind.ClearAnnotations, AssistantMode.Show, raw, norm);
        }

        // 9. Revision / correction ("No, the other window", "Not that one")
        if (norm.StartsWith("no ", StringComparison.Ordinal) ||
            norm.StartsWith("not that", StringComparison.Ordinal) ||
            norm.Contains("other window", StringComparison.Ordinal))
        {
            return new ParsedIntent(
                IntentKind.Revise,
                AssistantMode.Ask,
                raw,
                norm,
                TargetQuery: norm.Contains("other window", StringComparison.Ordinal) ? "other_window" : norm,
                NeedsClarification: true,
                ClarificationQuestion: "Which window should I switch to?");
        }

        // 10. Title-only revision ("Change only the title to Jason's Roof")
        var titleMatch = TitleOnlyRegex().Match(trimmed);
        if (titleMatch.Success)
        {
            string newTitle = titleMatch.Groups["title"].Value.Trim().Trim('.', '"', '\'');
            return new ParsedIntent(
                IntentKind.TitleOnly,
                AssistantMode.Do,
                raw,
                norm,
                TitleText: newTitle);
        }

        // 11. Undo ("Undo that", "Undo")
        if (norm is "undo" or "undo that" or "undo last action" or "revert that")
        {
            return new ParsedIntent(IntentKind.Undo, AssistantMode.Do, raw, norm);
        }

        // 12. Point / Show / Where is (NEVER invokes or exports!)
        var showMatch = ShowOrWhereRegex().Match(trimmed);
        if (showMatch.Success)
        {
            string target = CleanTargetQuery(showMatch.Groups["target"].Value);
            return new ParsedIntent(
                IntentKind.Point,
                AssistantMode.Show,
                raw,
                norm,
                TargetQuery: target);
        }

        // 13. Anaphoric click/invoke ("Click it", "Do that", "Press it")
        if (norm is "click it" or "press it" or "do that" or "activate it" or "click that")
        {
            return new ParsedIntent(
                IntentKind.Invoke,
                AssistantMode.Do,
                raw,
                norm,
                UseLastTarget: true);
        }

        // 14. Direct click target ("Click the blue button")
        var clickMatch = DirectClickRegex().Match(trimmed);
        if (clickMatch.Success)
        {
            string target = CleanTargetQuery(clickMatch.Groups["target"].Value);
            return new ParsedIntent(
                IntentKind.Invoke,
                AssistantMode.Do,
                raw,
                norm,
                TargetQuery: target);
        }

        // 14b. Select clip ("Switch to the second clip") MUST precede generic "switch to <app>"
        var clipMatch = SwitchClipRegex().Match(norm);
        if (clipMatch.Success)
        {
            int? idx = TryParseNumberToken(clipMatch.Groups["idx"].Value);
            return new ParsedIntent(
                IntentKind.Select,
                AssistantMode.Do,
                raw,
                norm,
                ClipIndex: idx ?? 1,
                TargetQuery: $"clip {idx ?? 1}");
        }

        // 15. Open / focus app ("Open Kdenlive", handles ASR-joined "OpenKdenlive")
        if (norm is "openkdenlive" or "open kden live")
        {
            return new ParsedIntent(IntentKind.FocusOrLaunch, AssistantMode.Do, raw, norm, AppName: "Kdenlive");
        }
        var openMatch = OpenAppRegex().Match(trimmed);
        if (openMatch.Success)
        {
            string app = openMatch.Groups["app"].Value.Trim().TrimEnd('.', '?', '!');
            return new ParsedIntent(
                IntentKind.FocusOrLaunch,
                AssistantMode.Do,
                raw,
                norm,
                AppName: app);
        }

        // 16. Close app ("Close Helium")
        var closeMatch = CloseAppRegex().Match(trimmed);
        if (closeMatch.Success)
        {
            string app = closeMatch.Groups["app"].Value.Trim().TrimEnd('.', '?', '!');
            return new ParsedIntent(
                IntentKind.CloseApp,
                AssistantMode.Do,
                raw,
                norm,
                AppName: app);
        }

        // 17. Short draft request ("Make the practice footage a 30-second Short, leave it open")
        if (norm.Contains("short", StringComparison.Ordinal) &&
            (norm.Contains("practice", StringComparison.Ordinal) || norm.Contains("footage", StringComparison.Ordinal) || norm.Contains("make", StringComparison.Ordinal)))
        {
            int dur = ExtractDurationSeconds(norm, out int? rej) ?? 30;
            return new ParsedIntent(
                IntentKind.CreateShortDraft,
                AssistantMode.Do,
                raw,
                norm,
                DurationSeconds: dur,
                RejectedNumber: rej);
        }

        // 18. Duration with negation handling ("Make it thirty seconds, not thirteen")
        if (norm.Contains("second", StringComparison.Ordinal) &&
            (norm.Contains("make it", StringComparison.Ordinal) || norm.Contains("duration", StringComparison.Ordinal) || norm.Contains("not ", StringComparison.Ordinal)))
        {
            int? dur = ExtractDurationSeconds(norm, out int? rejected);
            if (dur.HasValue)
            {
                return new ParsedIntent(
                    IntentKind.Duration,
                    AssistantMode.Do,
                    raw,
                    norm,
                    DurationSeconds: dur,
                    RejectedNumber: rejected);
            }
        }

        // 19. Range ("Use the part after one minute")
        var rangeMatch = AfterTimeRegex().Match(norm);
        if (rangeMatch.Success)
        {
            double secs = ParseTimePhraseSeconds(rangeMatch.Groups["val"].Value, rangeMatch.Groups["unit"].Value);
            bool hasScope = norm.Contains("source", StringComparison.Ordinal) || norm.Contains("timeline", StringComparison.Ordinal);
            return new ParsedIntent(
                IntentKind.Range,
                AssistantMode.Do,
                raw,
                norm,
                RangeStartSeconds: secs,
                NeedsClarification: !hasScope,
                ClarificationQuestion: hasScope ? null : "Do you mean after that time in the source footage or on the timeline?");
        }

        // 20. Font ("Use Pricedown Black")
        var fontMatch = FontRegex().Match(trimmed);
        if (fontMatch.Success)
        {
            string font = fontMatch.Groups["font"].Value.Trim().TrimEnd('.', '?', '!');
            return new ParsedIntent(
                IntentKind.Font,
                AssistantMode.Do,
                raw,
                norm,
                FontName: font);
        }

        // 22. Explicit export request ("Export to ...", "Render the draft")
        if ((norm.StartsWith("export", StringComparison.Ordinal) || norm.StartsWith("render", StringComparison.Ordinal)) &&
            !norm.Contains("where", StringComparison.Ordinal) && !norm.Contains("show", StringComparison.Ordinal))
        {
            return new ParsedIntent(IntentKind.RequestExport, AssistantMode.Do, raw, norm);
        }

        // 23. Mode prefixes ("Ask ...", "Show ...", "Do ...")
        if (norm.StartsWith("ask ", StringComparison.Ordinal))
            return new ParsedIntent(IntentKind.AskQuestion, AssistantMode.Ask, raw, norm);

        return new ParsedIntent(IntentKind.Unknown, AssistantMode.Ask, raw, norm);
    }

    public static string Normalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        string s = input.ToLowerInvariant().Trim();
        s = s.Replace("don't", "dont").Replace("can't", "cant").Replace("won't", "wont");
        s = PunctuationRegex().Replace(s, " ");
        s = MultiSpaceRegex().Replace(s, " ").Trim();
        return s;
    }

    private static string CleanTargetQuery(string rawTarget)
    {
        string t = rawTarget.Trim().TrimEnd('?', '.', '!');
        string lower = t.ToLowerInvariant();
        if (lower.StartsWith("where i can ", StringComparison.Ordinal)) t = t[12..];
        else if (lower.StartsWith("where to ", StringComparison.Ordinal)) t = t[9..];
        else if (lower.StartsWith("the ", StringComparison.Ordinal)) t = t[4..];
        return t.Trim();
    }

    private static int? ExtractDurationSeconds(string norm, out int? rejected)
    {
        rejected = null;
        string positivePart = norm;
        var notIdx = norm.IndexOf(" not ", StringComparison.Ordinal);
        if (notIdx >= 0)
        {
            positivePart = norm[..notIdx];
            string negativePart = norm[(notIdx + 5)..];
            rejected = FindFirstNumber(negativePart);
        }
        return FindFirstNumber(positivePart);
    }

    private static int? FindFirstNumber(string text)
    {
        foreach (var tok in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var n = TryParseNumberToken(tok);
            if (n.HasValue) return n.Value;
        }
        return null;
    }

    private static int? TryParseNumberToken(string token)
    {
        string clean = token.Trim().TrimEnd('s', ',');
        if (int.TryParse(clean, out int val)) return val;
        if (WordNumbers.TryGetValue(clean, out int w)) return w;
        if (WordNumbers.TryGetValue(token.Trim(), out int w2)) return w2;
        return null;
    }

    private static double ParseTimePhraseSeconds(string valToken, string unit)
    {
        int n = TryParseNumberToken(valToken) ?? 1;
        return unit.StartsWith("min", StringComparison.OrdinalIgnoreCase) ? n * 60.0 : n;
    }

    [GeneratedRegex(@"^(?:please\s+)?(?:type\s+the\s+words|type\s+text|type|dictate)\s+(?<lit>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DictationRegex();

    [GeneratedRegex(@"^(?:wait[,\s]+)?(?:change|update|set)\s+(?:only\s+)?(?:the\s+)?title\s+to\s+(?<title>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TitleOnlyRegex();

    [GeneratedRegex(@"^(?:please\s+)?(?:show\s+me|show|point\s+to|point\s+at|highlight|where\s+is|where's)\s+(?<target>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ShowOrWhereRegex();

    [GeneratedRegex(@"^(?:please\s+)?(?:click|press|activate|invoke)\s+(?<target>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DirectClickRegex();

    [GeneratedRegex(@"^(?:please\s+)?(?:open|launch|focus|switch\s+to)\s+(?<app>[a-zA-Z0-9 ._-]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex OpenAppRegex();

    [GeneratedRegex(@"^(?:please\s+)?close\s+(?<app>[a-zA-Z0-9 ._-]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CloseAppRegex();

    [GeneratedRegex(@"after\s+(?<val>\w+)\s+(?<unit>minutes?|mins?|seconds?|secs?)", RegexOptions.IgnoreCase)]
    private static partial Regex AfterTimeRegex();

    [GeneratedRegex(@"^use\s+(?:the\s+font\s+|font\s+)?(?<font>(?:[A-Z][a-zA-Z0-9]+(?:\s+[A-Z][a-zA-Z0-9]+)*|pricedown(?:\s+black)?))[.?!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex FontRegex();

    [GeneratedRegex(@"switch\s+to\s+(?:the\s+)?(?<idx>\w+)\s+clip", RegexOptions.IgnoreCase)]
    private static partial Regex SwitchClipRegex();

    [GeneratedRegex(@"[^\w\s]")]
    private static partial Regex PunctuationRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
