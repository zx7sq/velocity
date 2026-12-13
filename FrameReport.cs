using System.IO;
using System.Text.Json.Nodes;

namespace Velocity;

internal sealed class FrameReport(bool requested)
{
    static readonly string FileName = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Velocity", "last-frames.txt");
    int peak = -1;
    public bool Changed { get; private set; }
    public string Live { get; private set; } = requested ? "FG waiting for data" : "FG off";

    public void Observe(JsonNode stats)
    {
        Changed = false;
        if (stats["presentedFramesPerSecond"]?.GetValue<double>() is not double real ||
            stats["generatedFramesPerSecond"]?.GetValue<double>() is not double generated) return;
        string state = generated > 0 ? "FG active" : requested ? "FG idle" : "FG off";
        Live = $"{state}   {real + generated:0} FPS   ·   {real:0} real + {generated:0} generated";
        if (generated <= peak) return;
        peak = (int)generated;
        Changed = true;
    }

    public async Task SaveAsync()
    {
        string result = peak > 0 ? $"Peak generated rate was {peak} FPS" :
            !requested ? "Frame generation was off" :
            peak == 0 ? "No generated frames reported" : "Frame data unavailable";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
            await File.WriteAllTextAsync(FileName, "Last stream   ·   " + result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string ReadLast()
    {
        try { return File.ReadAllText(FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
