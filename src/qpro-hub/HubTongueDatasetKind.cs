using System.Text.Json;
using System.Text.Json.Nodes;

namespace QproFaceTracking.Hub;

internal enum TongueDatasetKind
{
    Quick,
    Focused,
    Full,
}

internal static class HubTongueDatasetKind
{
    internal static bool MatchesSessionType(TongueDatasetKind kind, string sessionType) => kind switch
    {
        TongueDatasetKind.Quick =>
            sessionType.Equals("lower-face-refinement-v1", StringComparison.OrdinalIgnoreCase) ||
            sessionType.Equals("tongue-stereo-corrections-v1", StringComparison.OrdinalIgnoreCase) ||
            sessionType.Equals("tongue-stereo-refinement-v2", StringComparison.OrdinalIgnoreCase),
        TongueDatasetKind.Focused => sessionType.Equals("tongue-stereo-arc-v3", StringComparison.OrdinalIgnoreCase),
        TongueDatasetKind.Full => sessionType.Equals("tongue-stereo-stills-v1", StringComparison.OrdinalIgnoreCase) ||
            sessionType.Equals("lower-face-stills-v1", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    internal static bool IsLegacyDiagonalOnly(JsonArray? prompts)
    {
        if (prompts is null || prompts.Count != 10) return false;
        return !prompts.OfType<JsonObject>().Any(card =>
            RequiredForFocus(card["name"]?.GetValue<string>(), card["context"]?.GetValue<string>()));
    }

    private static bool RequiredForFocus(string? name, string? context) =>
        name?.StartsWith("Mid diagonal ", StringComparison.OrdinalIgnoreCase) == true ||
        context?.StartsWith("facial hair / ", StringComparison.OrdinalIgnoreCase) == true;

    internal static (int Kept, int? Poses, int? Total, int Missing, bool Legacy) Summarize(
        JsonElement session, TongueDatasetKind kind)
    {
        // Walk the journal once without materializing a JsonNode per frame.
        // Early journals can lack both a prompt list and per-frame pose IDs.
        int? total = session.TryGetProperty("prompts", out var prompts) ? prompts.GetArrayLength() : null;
        var counts = new Dictionary<int, int>();
        int kept = 0;
        bool known = true;
        if (session.TryGetProperty("samples", out var samples))
        {
            foreach (var sample in samples.EnumerateArray())
            {
                if (sample.TryGetProperty("excluded", out var excluded) && excluded.GetBoolean()) continue;
                kept++;
                if (!sample.TryGetProperty("promptIndex", out var index))
                {
                    known = false;
                    continue;
                }
                int id = index.GetInt32();
                if (id < 0 || id >= total) throw new JsonException("Invalid pose index.");
                counts[id] = counts.GetValueOrDefault(id) + 1;
            }
        }

        int missing = 0;
        bool legacy = kind == TongueDatasetKind.Focused && total == 10;
        if (kind == TongueDatasetKind.Focused)
        {
            bool reported = session.TryGetProperty("missingRequiredPoses", out var field);
            if (reported)
            {
                missing = field.GetInt32();
                if (missing < 0) throw new JsonException("Invalid missing pose count.");
            }
            // Expanded focused captures predate the summary field. Original
            // ten-pose arcs have no required facial-hair or mid-diagonal cards.
            if (total.HasValue && (!reported || legacy))
            {
                int index = 0;
                foreach (var card in prompts.EnumerateArray())
                {
                    if (RequiredForFocus(card.TryGetProperty("name", out var name) ? name.GetString() : null,
                                         card.TryGetProperty("context", out var context) ? context.GetString() : null))
                    {
                        legacy = false;
                        int minimum = card.TryGetProperty("minimum_captures", out var min) ? Math.Max(4, min.GetInt32()) : 4;
                        if (!reported && counts.GetValueOrDefault(index) < minimum) missing++;
                    }
                    index++;
                }
            }
        }
        return (kept, known ? counts.Count : null, total, missing, legacy);
    }
}
