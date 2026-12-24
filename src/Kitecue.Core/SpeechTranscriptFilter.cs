using System.Text.RegularExpressions;

namespace Kitecue.Core;

/// <summary>
/// Filters Whisper non-speech tags and common silence/noise hallucinations while
/// strictly preserving short control/safety commands like "stop" and "cancel".
/// </summary>
public static partial class SpeechTranscriptFilter
{
    private static readonly HashSet<string> AlwaysAllowedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "stop", "cancel", "abort", "pause", "wait", "mute", "unmute",
        "continue", "resume", "undo", "yes", "no", "clear"
    };

    private static readonly HashSet<string> JunkNormalizedPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        "uh", "um", "umm", "uhh", "hmm", "hm", "mm", "mmm", "ah", "ahh", "eh", "oh", "ohh",
        "huh", "shh", "tsk", "ha", "hah", "haha", "he", "heh", "ooh", "oof",
        "you", "the", "a", "i", "it", "so", "and", "or", "but", "to", "of", "in", "on", "is",
        "bye", "bye bye", "goodbye", "good bye",
        "thank you", "thanks", "thank you very much", "thanks for watching", "thank you for watching",
        "thank you for listening", "thanks for listening", "please subscribe", "subscribe",
        "like and subscribe", "see you next time", "see you later",
        "subtitles by", "captions by", "transcribed by", "amara org", "mbc", "mbc news",
        "blank audio", "silence", "inaudible", "applause", "laughter", "music", "cough", "coughing",
        "sigh", "sighs", "breathing", "snoring", "snort", "snorts", "typing", "clicking"
    };

    /// <summary>
    /// Cleans non-speech markers from a transcript and returns null if the transcript is
    /// non-speech or likely noise hallucination. Never filters "stop", "cancel", or other safety commands.
    /// </summary>
    public static string? CleanAndFilter(string? rawText, double confidence = 1.0)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;

        string cleaned = BracketTagRegex().Replace(rawText, " ");
        cleaned = ParenTagRegex().Replace(cleaned, " ");
        cleaned = AsteriskTagRegex().Replace(cleaned, " ");
        cleaned = cleaned.Replace('♪', ' ').Replace('♫', ' ');
        cleaned = MultiSpaceRegex().Replace(cleaned, " ").Trim();
        cleaned = cleaned.Trim('-', '–', '—', '.', ',', '…', '~', '`', '"', '\'').Trim();

        string norm = LocalIntentParser.Normalize(cleaned);
        if (string.IsNullOrWhiteSpace(norm)) return null;

        // Always allow safety / interruption / confirmation commands regardless of length or confidence.
        if (AlwaysAllowedCommands.Contains(norm) || LocalIntentParser.IsFastStopPhrase(cleaned))
            return cleaned;

        // Drop single-character noise ("a", "s", "m", etc.)
        if (norm.Length <= 1)
            return null;

        // Drop known Whisper silence/ambient-noise hallucinations
        if (JunkNormalizedPhrases.Contains(norm))
            return null;

        // Drop common Whisper subtitle attribution prefixes
        if (norm.StartsWith("subtitles by ", StringComparison.Ordinal) ||
            norm.StartsWith("captions by ", StringComparison.Ordinal) ||
            norm.StartsWith("transcribed by ", StringComparison.Ordinal) ||
            norm.StartsWith("thanks for watching", StringComparison.Ordinal) ||
            norm.StartsWith("thank you for watching", StringComparison.Ordinal))
        {
            return null;
        }

        var tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Drop degenerate repetition hallucinations (e.g., "you you you", "the the the")
        if (tokens.Length >= 3 && tokens.Distinct(StringComparer.Ordinal).Count() == 1 &&
            !AlwaysAllowedCommands.Contains(tokens[0]))
        {
            return null;
        }

        // Drop ultra-low-confidence short transcripts (safety commands already passed above)
        if (confidence > 0.0 && confidence < 0.25 && tokens.Length <= 2)
            return null;

        return cleaned;
    }

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex BracketTagRegex();

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex ParenTagRegex();

    [GeneratedRegex(@"\*[^*]*\*")]
    private static partial Regex AsteriskTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
