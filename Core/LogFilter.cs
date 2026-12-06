using System.Globalization;
using System.Text.RegularExpressions;

namespace FleetLink.Core;

public static class LogFilter
{
    private static readonly TimeSpan MatchLimit = TimeSpan.FromMilliseconds(100);
    private const string Timestamp = @"^<([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,6})?Z)>";
    private const string Id = "[a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}";
    private static readonly (string Tag, string Shape, string Output)[] Fields =
    [
        ("EndMission", $@"MissionId\[({Id})\].*?CompletionType\[([A-Za-z]{{1,20}})\] Reason\[([A-Za-z ]{{0,40}})\]", "MissionId[$1] CompletionType[$2] Reason[$3]"),
        ("MissionEnded", $@"mission_id ({Id}) - mission_state (MISSION_STATE_[A-Z_]{{1,30}})", "mission_id $1 - mission_state $2"),
        ("Update Inventory Location", @"Landing \[([0-9]{1,20})\] -> \[([0-9]{1,20})\]", "Landing [$1] -> [$2]"),
        ("RequestLocationInventory", @"Location\[([A-Za-z0-9_.-]{1,100})\]", "Location[$1]"),
        ("Player Selected Quantum Target - Local", @"selected point ([A-Za-z0-9_.-]{1,120}) as their destination", "Player has selected point $1 as their destination"),
        ("Calculate Route", @"Projected Start Location is ([A-Za-z0-9 _.'()-]{1,120}?) for route to destination ([A-Za-z0-9_.-]{1,120})", "Projected Start Location is $1 for route to destination $2"),
        ("Join PU", @"shard\[([A-Za-z0-9_-]{1,80})\]", "shard[$1]"),
        ("Legacy login response", @"Handle\[([A-Za-z0-9_-]{1,60})\]", "Handle[$1]")
    ];

    public static string? Filter(string line)
    {
        if (line.Length > 4096 || Match(line, Timestamp) is not { Success: true } stamp) return null;
        string prefix = $"<{stamp.Groups[1].Value}> ";
        string Notice(string tag, string fields = "") => $"{prefix}[Notice] <{tag}>{fields}";

        var notification = Match(line, "<SHUDEvent_OnNotification> Added notification \"([^\"]*)");
        if (notification.Success)
        {
            const string accepted = @"^(Entering Armistice Zone|Leaving Armistice Zone|Entered Monitored Space|Exited Monitored Space|Entered .{1,60}? Jurisdiction|Incapacitated|Medical Bed: The bed has restored|Contract (Accepted|Complete|Completed|Failed|Shared|Abandoned|Withdrawn):|New Objective:|Objective (Complete|Withdrawn|Failed):)";
            string text = Regex.Replace(Regex.Replace(notification.Groups[1].Value, "<[^>]+>", ""), @"\s+", " ").TrimEnd(':', ' ').Trim();
            text = string.Concat(text.Where(ch => ch is not ('"' or '<' or '>') && !char.IsControl(ch)));
            text = text[..Math.Min(text.Length, 200)];
            if (!Match(text, accepted, RegexOptions.IgnoreCase).Success &&
                !text.StartsWith("You have joined channel '", StringComparison.Ordinal) &&
                !text.StartsWith("You have left the channel '", StringComparison.Ordinal)) return null;
            var mission = Match(line, $@"MissionId: \[({Id})\]", RegexOptions.IgnoreCase);
            var objective = Match(line, $@"ObjectiveId: \[({Id})\]", RegexOptions.IgnoreCase);
            string ids = "";
            if (Match(text, "^(Contract |New Objective:|Objective )", RegexOptions.IgnoreCase).Success &&
                mission.Success && Guid.Parse(mission.Groups[1].Value) != Guid.Empty)
            {
                ids = $" MissionId: [{mission.Groups[1].Value.ToLowerInvariant()}]";
                if (objective.Success && Guid.Parse(objective.Groups[1].Value) != Guid.Empty)
                    ids += $", ObjectiveId: [{objective.Groups[1].Value.ToLowerInvariant()}]";
            }
            return Notice("SHUDEvent_OnNotification", $" Added notification \"{text}\"{ids}");
        }

        foreach (var (tag, shape, format) in Fields)
        {
            if (!line.Contains($"<{tag}>", StringComparison.Ordinal)) continue;
            bool mission = tag is "EndMission" or "MissionEnded";
            var match = Match(line, shape, mission ? RegexOptions.IgnoreCase : RegexOptions.None);
            if (!match.Success) return null;
            string fields = match.Result(format);
            if (mission) fields = fields.Replace(match.Groups[1].Value, match.Groups[1].Value.ToLowerInvariant(), StringComparison.Ordinal);
            return Notice(tag, " " + fields);
        }

        if (line.Contains("<Quantum Drive Arrived", StringComparison.Ordinal)) return Notice("Quantum Drive Arrived");
        if (line.Contains("<Channel Disconnected>", StringComparison.Ordinal))
            return line.Contains("gamerules=\"SC_Frontend\"", StringComparison.Ordinal) ? null : Notice("Channel Disconnected");
        if (Match(line, "<Context Establisher Done>.*gamerules=\"SC_Frontend\"").Success)
            return Notice("Context Establisher Done", " gamerules=\"SC_Frontend\"");
        var version = Match(line, @"^<[^>]+> FileVersion: ([0-9][0-9.]{0,30})\s*$");
        return version.Success ? prefix + "FileVersion: " + version.Groups[1].Value : null;
    }

    internal static long? LineTimeMs(string line) =>
        DateTimeOffset.TryParse(Match(line, Timestamp).Groups[1].Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date) ? date.ToUnixTimeMilliseconds() : null;

    private static Match Match(string line, string pattern, RegexOptions options = RegexOptions.None) =>
        Regex.Match(line, pattern, options | RegexOptions.CultureInvariant, MatchLimit);
}
