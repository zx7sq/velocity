using System.IO;
using System.Text.Json;

namespace Velocity;

internal sealed record Session(DateTime Time, string Profile, double? Fps, double? Ping, double? Loss, string Note,
    string Client = "Unknown", int? Clarity = null, double? Delay = null, string Region = "")
{
    public override string ToString() =>
        $"{Time:g}    {Client}    {Profile}    {Region}    {Fps?.ToString() ?? "—"} FPS    {Ping?.ToString() ?? "—"} ms ping    {Loss?.ToString() ?? "—"}% loss    {Clarity?.ToString() ?? "—"}/5    {Delay?.ToString() ?? "—"} ms input    {Note}";

    public static string Compare(IEnumerable<Session> records, string profile)
    {
        var rows = records.Where(r => r.Profile == profile && r.Client is "NVIDIA" or "Velocity").ToList();
        if (rows.FirstOrDefault() is not {} last || string.IsNullOrWhiteSpace(last.Region))
            return "Enter a region to compare the latest Velocity and NVIDIA runs for this profile.";
        var other = rows.Find(r => r.Client != last.Client && string.Equals(last.Region,r.Region,StringComparison.OrdinalIgnoreCase));
        if (other == null) return $"Record a run on the other client for {last.Region} to compare.";
        var (v,n) = last.Client == "Velocity" ? (last,other) : (other,last);
        string Diff(double? value,string unit) => value.HasValue ? $"{value:+0.##;-0.##;0} {unit}" : "—";
        return $"Velocity minus NVIDIA  •  {last.Region}  •  {profile}\nClarity {Diff(v.Clarity-n.Clarity,"points")}    Input {Diff(v.Delay-n.Delay,"ms")}    FPS {Diff(v.Fps-n.Fps,"")}    Ping {Diff(v.Ping-n.Ping,"ms")}";
    }
}

internal sealed class Game
{
    public string Name { get; init; } = "Fortnite";
    public string? Shortcut { get; set; }
    public int Profile { get; set; }
    public List<Session> Sessions { get; init; } = [];
    public override string ToString() => Name;
}

internal static class Library
{
    public static List<Game> Read(string path)
    {
        if (!File.Exists(path)) return [new()];
        var games = JsonSerializer.Deserialize<List<Game>>(File.ReadAllText(path));
        if (games is not { Count: > 0 } || games.Any(g => g is null || string.IsNullOrWhiteSpace(g.Name)
            || g.Profile is < 0 or > 2 || g.Sessions is null || g.Sessions.Contains(null!)))
            throw new InvalidDataException("Invalid profile data.");
        return games;
    }

    public static void Save(string path, List<Game> games)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid() + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(games));
        File.Move(temp, path, true);
    }
}
