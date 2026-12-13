using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Velocity;

internal static class Streamer
{
    public static async Task<string> ProbeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var engine = new Process
        {
            StartInfo = new(Path.Combine(AppContext.BaseDirectory, "Velocity.Streamer.exe"))
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            }
        };
        engine.Start();
        try
        {
            var input = engine.StandardInput;
            await input.WriteLineAsync("""{"id":"init","type":"hello","protocolVersion":8}""");
            await input.WriteLineAsync("""{"id":"burst","type":"velocity-probe"}""");
            await input.WriteLineAsync("""{"id":"close","type":"shutdown"}""");
            input.Close();
            string? capabilities = null, burst = null;
            while (await engine.StandardOutput.ReadLineAsync(token) is string line)
            {
                using var message = JsonDocument.Parse(line);
                var root = message.RootElement;
                switch (root.GetProperty("type").GetString())
                {
                    case "ready":
                        var info = root.GetProperty("capabilities");
                        string State(string key) => info.GetProperty(key).GetBoolean() ? "available" : "unavailable";
                        capabilities = $"Video decode {State("supportsVideoDecode")}   •   Audio {State("supportsAudioOutput")}   •   Input {State("supportsInput")}";
                        break;
                    case "velocity-probe":
                        var count = root.GetProperty("reports").GetInt32();
                        if (!root.GetProperty("preserved").GetBoolean() || count is <= 0 or >= 128)
                            throw new InvalidDataException("Motion replay failed. Check the engine build.");
                        burst = $"128 synthetic movements → {count} queued reports. Total movement preserved.";
                        break;
                }
            }
            await engine.WaitForExitAsync(token);
            if (engine.ExitCode != 0 || capabilities == null || burst == null)
                throw new InvalidDataException($"Native engine check incomplete (exit {engine.ExitCode}).");
            return $"{capabilities}\n\n{burst}";
        }
        finally
        {
            if (!engine.HasExited) engine.Kill();
        }
    }
}
