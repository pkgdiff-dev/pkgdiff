using System.Globalization;
using System.Text.RegularExpressions;
using PkgDiff.Domain.Entities;

namespace PkgDiff.Application.Services;

// AutoPilot drafts are LLM output built from untrusted release notes; this decides when one may go live without an admin
public static class BlogAutoPublishPolicy
{
    public const int DefaultDelayHours = 24;
    public const int MinDelayHours = 1;
    public const int MaxDelayHours = 720;

    // Runs on the sanitized HTML, so it sees exactly the links and images a reader would get
    private static readonly Regex LinkOrImage = new(@"<(?:a|img)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsEnabled(string? setting) =>
        string.Equals(setting?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public static TimeSpan Delay(string? setting)
    {
        var hours = int.TryParse(setting?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : DefaultDelayHours;
        return TimeSpan.FromHours(Math.Clamp(hours, MinDelayHours, MaxDelayHours));
    }

    public static bool IsDue(BlogPost post, DateTime utcNow) =>
        !post.IsPublished
        && post.PublishedAt == null
        && post.AutoPublishAt is { } due
        && due <= utcNow;

    public static bool CanPublish(BlogPost post, string renderedHtml, out string reason)
    {
        if (!AutoPilotQualityGate.Passes(post.Content, post.PackageId, out var gateReason))
        {
            reason = $"quality gate: {gateReason}";
            return false;
        }

        // A prompt-injected post is most harmful as a link or image, so those always wait for an admin
        if (LinkOrImage.IsMatch(renderedHtml ?? string.Empty))
        {
            reason = "contains a link or image";
            return false;
        }

        reason = string.Empty;
        return true;
    }
}
