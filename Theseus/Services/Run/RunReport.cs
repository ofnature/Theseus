using System;

namespace Theseus.Services.Run;

/// <summary>A run Theseus was driving ended. <paramref name="Took"/> is from when Theseus began driving
/// that duty; null when it never did (a report then says no time).</summary>
public sealed record RunEnd(uint TerritoryId, bool Cleared, string Reason, TimeSpan? Took, bool StartedByPlugin);

/// <summary>
/// The sentence Theseus hands Charon for Styx to post to Discord, or null for an end not worth a post.
/// A clear is reported only for a run the PLAYER started: SealBreaker and Odysseus enter duties here
/// for their own runs and report those themselves, and a farm would otherwise post every dungeon.
/// A fault is always reported - the character is standing in a duty with nobody driving it.
/// </summary>
public static class RunReport
{
    public const string Source = "Theseus";

    public static string? Text(RunEnd end, string dutyName)
    {
        var name = string.IsNullOrWhiteSpace(dutyName) ? $"territory {end.TerritoryId}" : dutyName.Trim();
        if (!end.Cleared)
        {
            var reason = end.Reason.Trim().TrimEnd('.');
            return reason.Length > 0 ? $"run stopped in {name}: {reason}" : $"run stopped in {name}";
        }

        if (end.StartedByPlugin)
            return null;

        return end.Took is { } took && took > TimeSpan.Zero
            ? $"cleared {name} in {Duration(took)}"
            : $"cleared {name}";
    }

    public static string Duration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes:00}m"
        : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds:00}s"
        : $"{span.Seconds}s";
}
