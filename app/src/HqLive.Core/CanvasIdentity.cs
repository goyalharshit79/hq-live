using System.Text.RegularExpressions;

namespace HqLive.Core;

public readonly record struct CanvasRgb(byte R, byte G, byte B);

// Pure helpers that decide how a canvas node identifies its tool and model.
public static partial class CanvasIdentity
{
    public const float SubagentMaxRatio = .85f;
    public const float BadgeMinDiameter = 64;
    public const float GlyphRatio = .4f;
    public const float GlyphMinSize = 14;

    public static readonly string[] Tools = ["claude", "codex", "opencode", "job", "orchestrator"];

    public static string Glyph(string? tool) => tool switch
    {
        "claude" => "", "codex" => "", "opencode" => "", "job" => "",
        "orchestrator" => "", _ => ""
    };

    public static string ToolName(string? tool) => tool switch
    {
        "claude" => "Claude", "codex" => "Codex", "opencode" => "OpenCode", "job" => "Job",
        "orchestrator" => "Orchestrator", _ => "Run"
    };

    // Badges need room under the glyph: never in a 2:1 capsule, and a diamond tapers too fast below 120 px.
    public static bool ShowsBadge(string? tool, float diameter) => tool switch
    {
        "job" => false,
        "opencode" => diameter >= 120,
        _ => diameter >= BadgeMinDiameter
    };

    public static float GlyphSize(float diameter) => MathF.Max(GlyphMinSize, diameter * GlyphRatio);

    public static CanvasRgb Tint(string? tool, bool dark) => (tool, dark) switch
    {
        ("claude", false) => new(0xC9, 0xA2, 0x7E), ("claude", true) => new(0xB0, 0x8A, 0x68),
        ("codex", false) => new(0x7F, 0x93, 0xAD), ("codex", true) => new(0x8F, 0xA3, 0xBD),
        ("opencode", false) => new(0x8D, 0xA8, 0x8F), ("opencode", true) => new(0x89, 0xA5, 0x8C),
        ("job", false) => new(0xA3, 0x9E, 0x95), ("job", true) => new(0x8F, 0x8A, 0x82),
        ("orchestrator", false) => new(0xA0, 0x8F, 0xA6), ("orchestrator", true) => new(0x9A, 0x8A, 0xA1),
        (_, false) => new(0xA3, 0x9E, 0x95), _ => new(0x8F, 0x8A, 0x82)
    };

    public static string? ModelBadge(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        string name = model.ToLowerInvariant();
        if (name.Contains("opus")) return "Opus";
        if (name.Contains("sonnet")) return "Sonnet";
        if (name.Contains("haiku")) return "Haiku";
        if (name.Contains("fable")) return "Fable";
        if (name.Contains("gemini")) return "Gemini";
        var gpt = GptVersion().Match(name);
        if (gpt.Success) return "GPT-" + gpt.Groups[1].Value;
        if (name.Contains("gpt")) return "GPT";
        if (name.Contains("codex")) return "Codex";
        return null;
    }

    // Subagents stay visibly smaller than the node that spawned them.
    public static float SubagentDiameter(float diameter, float parentDiameter) =>
        MathF.Min(diameter, parentDiameter * SubagentMaxRatio);

    [GeneratedRegex(@"gpt-?(\d+(?:\.\d+)?)")]
    private static partial Regex GptVersion();
}
