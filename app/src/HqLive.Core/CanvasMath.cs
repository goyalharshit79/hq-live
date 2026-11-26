using System.IO.Enumeration;

namespace HqLive.Core;

public enum CanvasSizeBy { Tokens, Elapsed }
public enum CanvasTier { Light, Medium, Dense }

public sealed record CanvasPrice(string Match, decimal? Input, decimal? Output);
public sealed record CanvasPrices(IReadOnlyList<CanvasPrice> Models);

public static class CanvasMath
{
    public static double TokenDiameter(long tokens) => Diameter(tokens / 10000d);

    // Elapsed time uses a minute as the base unit for the same logarithmic curve.
    public static double ElapsedDiameter(long seconds) => Diameter(seconds / 60d);

    private static double Diameter(double units) =>
        Math.Clamp(36 + 88 * Math.Log10(1 + Math.Max(0, units)) / Math.Log10(2001), 36, 150);

    public static CanvasTier ModelTier(string? tool, string? model, IReadOnlyList<CanvasPrice>? prices = null)
    {
        string name = model?.ToLowerInvariant() ?? "";
        if (tool is "codex" or "opencode")
        {
            var price = prices?.FirstOrDefault(rate => !string.IsNullOrWhiteSpace(rate.Match) &&
                FileSystemName.MatchesSimpleExpression(rate.Match, name));
            // Estimate the equivalent input rate if only output pricing is supplied.
            if ((price?.Input ?? price?.Output / 5) is { } rate)
                return rate >= 4 ? CanvasTier.Dense : rate < 1.5m ? CanvasTier.Light : CanvasTier.Medium;
        }
        var parts = name.Split('-', '/', '_', ' ');
        if (parts.Any(part => part is "opus" or "fable" or "large" or "carbon" or "astra" or "max" or "pro"))
            return CanvasTier.Dense;
        if (parts.Any(part => part is "haiku" or "small" or "mini" or "nano" or "flash" or "argon" or "lite"))
            return CanvasTier.Light;
        return CanvasTier.Medium;
    }
}
