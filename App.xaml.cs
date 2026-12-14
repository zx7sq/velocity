using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Velocity;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!e.Args.Contains("--smoke-test"))
        {
            new MainWindow().Show();
            return;
        }

        var folder = Path.Combine(Path.GetTempPath(), "Velocity-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        try
        {
            var window = new MainWindow(Path.Combine(folder, "profiles.json"));
            window.Left = -10000;
            window.Top = -10000;
            window.ShowInTaskbar = false;
            window.Show();
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(folder, "home.png"));
            png.Save(output);
            window.Verify();
            var queueWindow = new PlayWindow(0) {
                WindowStartupLocation=WindowStartupLocation.Manual, Left=-10000, Top=-10000,
                ShowInTaskbar=false, ShowActivated=false
            };
            queueWindow.Show();
            await queueWindow.PreviewQueue();
            queueWindow.UpdateLayout();
            await Task.Delay(1400);
            var screen = new RenderTargetBitmap(720,650,96,96,PixelFormats.Pbgra32);
            screen.Render(queueWindow);
            var preview = new PngBitmapEncoder();
            preview.Frames.Add(BitmapFrame.Create(screen));
            using (var file = File.Create(Path.Combine(folder, "queue.png"))) preview.Save(file);
            queueWindow.Close();
            if (e.Args.Contains("--test-surface"))
            {
                using var stop = new CancellationTokenSource();
                var host = new StreamWindow(stop) {
                    WindowStartupLocation=WindowStartupLocation.Manual, Left=-10000, Top=-10000,
                    ShowInTaskbar=false, ShowActivated=false
                };
                host.Show();
                host.UpdateLayout();
                try
                {
                    host.Opacity = 0;
                    host.VerifyFullscreen();
                    var report = new FrameReport(true);
                    report.Observe(System.Text.Json.Nodes.JsonNode.Parse(
                        """{"presentedFramesPerSecond":60,"generatedFramesPerSecond":42}""")!);
                    if (!report.Live.Contains("102 FPS") || !report.Live.Contains("FG active"))
                        throw new InvalidDataException("Frame counter mismatch");
                    host.ShowFrameRate(report.Live);
                    host.Opacity = 1;
                    var deps = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                        "../Engine/native/opennow-streamer/target/release/deps"));
                    var test = Directory.GetFiles(deps,"opennow_streamer_platform-*.exe")
                        .OrderByDescending(File.GetLastWriteTimeUtc).First();
                    var start = new System.Diagnostics.ProcessStartInfo(test,"--ignored velocity_attach_wpf_surface")
                    {
                        CreateNoWindow=true, UseShellExecute=false, RedirectStandardOutput=true
                    };
                    foreach (var width in new[] { 1296, 1920 })
                    {
                        if (width == 1920)
                        {
                            host.WindowStyle = WindowStyle.None;
                            host.ResizeMode = ResizeMode.NoResize;
                        }
                        host.Width = width;
                        host.Height = width == 1296 ? 759 : 1080;
                        host.UpdateLayout();
                        var surface = System.Text.Json.JsonSerializer.Serialize(host.Surface());
                        start.Environment["VELOCITY_TEST_SURFACE"] = surface;
                        using var child = System.Diagnostics.Process.Start(start)!;
                        var result = child.StandardOutput.ReadToEndAsync();
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                        File.AppendAllText(Path.Combine(folder,"attachment.txt"),surface+"\n"+await result);
                        if (child.ExitCode!=0 || !(await result).Contains("1 passed"))
                            throw new InvalidOperationException(await result);
                    }
                }
                finally { host.Release(); }
            }
            var probe = Task.Run(Streamer.ProbeAsync).GetAwaiter().GetResult();
            var cloud = Task.Run(async () => {
                await TestRecovery();
                var cadence = new QueueCadence();
                var queue = new System.Text.Json.Nodes.JsonObject { ["queuePosition"] = 20 };
                if (cadence.DelayMs(queue,false) != 2500) throw new InvalidDataException("Long queue polling");
                queue["queuePosition"] = 1;
                if (cadence.DelayMs(queue,true) != 2500 || cadence.DelayMs(queue,false) != 500)
                    throw new InvalidDataException("Queue transition");
                for (int i=0; i<12; i++) cadence.DelayMs(queue,false);
                if (cadence.DelayMs(queue,false) != 2500) throw new InvalidDataException("Missing backoff");
                queue["retryAfterMs"] = 5000;
                if (cadence.DelayMs(queue,false) != 5000) throw new InvalidDataException("Server retry hint");
                await using var service = new CloudSession(Path.Combine(folder,"Cloud"));
                await service.Initialize(default);
                await service.Configure(0,default);
                var settings = (await service.Call("settings.get",null,default))["settings"]!;
                if (settings["fps"]?.ToString() != "60" || settings["maxBitrateMbps"]?.ToString() != "25"
                    || settings["codec"]?.ToString() != "h264") throw new InvalidDataException("Stream profile mismatch");
                return "Queue timing, session recovery and service checks passed.";
            }).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(folder, "result.txt"), "Passed\n" + probe + "\n" + cloud);
            window.Close();
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(folder, "result.txt"), error.ToString());
            Shutdown(1);
        }
    }
    static async Task TestRecovery()
    {
        const string blocked = "session_allocation_recovery_required";
        foreach (var (code, list, succeeds, expectedCalls, expectedChecks) in new[]
        {
            (blocked, "[]", true, 2, 1),
            (blocked, "[]", false, 2, 1),
            (blocked, "[{}]", false, 1, 1),
            (blocked, "null", false, 1, 1),
            ("session_allocation_unresolved", "[]", false, 1, 0)
        })
        {
            int calls = 0, checks = 0;
            bool completed = false;
            try
            {
                await CloudSession.RecoverOnce(() =>
                {
                    if (++calls == 2 && succeeds)
                        return Task.FromResult<System.Text.Json.Nodes.JsonNode>(new System.Text.Json.Nodes.JsonObject());
                    throw new CloudSession.CloudError(code, "Test refusal");
                }, () =>
                {
                    checks++;
                    return Task.FromResult(System.Text.Json.Nodes.JsonNode.Parse(list) as System.Text.Json.Nodes.JsonArray);
                }, _ => { }, false, _ => throw new InvalidDataException("Unexpected claim"));
                completed = true;
            }
            catch (IOException) when (!succeeds) { }
            if (completed != succeeds || calls != expectedCalls || checks != expectedChecks)
                throw new InvalidDataException($"Unexpected recovery for {code} with {list}");
        }
        foreach (var (interrupted, conflict) in new[] { (false,false), (true,false), (false,true) })
        {
            int creates = 0, lookups = 0, claims = 0;
            var result = await CloudSession.RecoverOnce(() => {
                creates++;
                if (conflict) throw new CloudSession.CloudError("session_conflict", "Active session");
                return Task.FromResult<System.Text.Json.Nodes.JsonNode>(new System.Text.Json.Nodes.JsonObject());
            }, () => {
                lookups++;
                return Task.FromResult<System.Text.Json.Nodes.JsonArray?>(new System.Text.Json.Nodes.JsonArray(
                    new System.Text.Json.Nodes.JsonObject { ["sessionId"]="fixture", ["appId"]=CloudSession.Fortnite }));
            }, _ => { }, interrupted, id => {
                if (id != "fixture") throw new InvalidDataException("Wrong seat");
                claims++;
                return Task.FromResult<System.Text.Json.Nodes.JsonNode>(new System.Text.Json.Nodes.JsonObject());
            });
            if (creates != (interrupted ? 0 : 1) || lookups != (conflict || interrupted ? 1 : 0) || claims != lookups)
                throw new InvalidDataException("Unexpected session request counts");
        }
    }
}
