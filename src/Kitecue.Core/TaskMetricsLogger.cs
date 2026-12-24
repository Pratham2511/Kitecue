using System.Text.Json;

namespace Kitecue.Core;

/// <summary>
/// Safe per-task performance and token metrics entry.
/// Contains strictly numeric/model/effort/outcome fields — never screen text, user prompts, or secrets.
/// </summary>
public sealed record TaskMetricsEntry(
    DateTimeOffset TimestampUtc,
    string Provider,
    string Model,
    string Effort,
    int Requests,
    int InputTokens,
    int CachedTokens,
    int OutputTokens,
    double ModelMs,
    double TotalMs,
    int Actions,
    string Outcome);

/// <summary>
/// Appends per-task metrics as JSON Lines (JSONL) without ever recording screen content or secrets.
/// </summary>
public static class TaskMetricsLogger
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static void Append(string filePath, TaskMetricsEntry entry)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
            lock (Gate)
            {
                File.AppendAllText(filePath, line);
            }
        }
        catch
        {
            // Non-fatal telemetry write error should never fail a user task.
        }
    }

    public static IReadOnlyList<TaskMetricsEntry> ReadAll(string filePath)
    {
        var entries = new List<TaskMetricsEntry>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return entries;

        string[] lines;
        lock (Gate)
        {
            lines = File.ReadAllLines(filePath);
        }

        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var item = JsonSerializer.Deserialize<TaskMetricsEntry>(line, JsonOptions);
                if (item is not null) entries.Add(item);
            }
            catch
            {
                // Ignore malformed lines
            }
        }
        return entries;
    }
}
