using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using Wpf.Ui.Controls;

namespace Velocity;

public partial class PlayWindow : FluentWindow
{
    readonly int profile;
    CancellationTokenSource? running;
    StreamWindow? gameWindow;
    void SwitchMode(object sender,RoutedEventArgs e)
    {
        if (gameWindow == null) return;
        gameWindow.ToggleFullscreen();
        gameWindow.Activate();
    }
    Uri? loginUrl;
    public string? LastFps { get; private set; }
    public string? Zone { get; private set; }
    public string? Summary { get; private set; }

    public PlayWindow(int profile)
    {
        InitializeComponent();
        Frames.Text = FrameReport.ReadLast();
        this.profile = profile;
        Details.Text = $"60 FPS    •    H.264    •    {profile switch {1=>"1080p / 40 Mbps",2=>"720p / 15 Mbps",_=>"1080p / 25 Mbps"}} maximum";
        State.Text = "Use these same streaming settings in the NVIDIA client for comparison.";
        Closing += (_,e) => { if (running != null) { e.Cancel = true; running.Cancel(); } };
    }

    void End(object sender,RoutedEventArgs e) { if (running != null) running.Cancel(); else Close(); }
    void OpenLogin(object sender,RoutedEventArgs e)
    {
        if (loginUrl != null)
            try { Process.Start(new ProcessStartInfo(loginUrl.AbsoluteUri){UseShellExecute=true})?.Dispose(); }
            catch { State.Text = $"Open {loginUrl.Host} using your default browser. Check your browser settings and retry."; }
    }

    async void SignOut(object sender,RoutedEventArgs e) => await Run(true);
    async void Connect(object sender,RoutedEventArgs e) => await Run(false);

    async Task Run(bool logout)
    {
        if (running != null) return;
        using var source = new CancellationTokenSource();
        var ct = source.Token;
        running = source;
        Start.Visibility = Logout.Visibility = Consent.Visibility = Visibility.Collapsed;
        Cancel.Content = "Cancel";
        State.Text = "Starting the session service…";
        try
        {
            if (!logout) StartLoading();
            await using var core = new CloudSession(priority: !logout && Priority.IsChecked == true,
                frameGeneration: !logout && FrameGen.IsChecked == true, sharpen: !logout && Sharpen.IsChecked == true);
            await core.Initialize(ct);
            if (logout)
            {
                await core.Call("auth.session.get",null,ct);
                await core.Call("auth.logout",null,ct);
                State.Text = "Signed out of Velocity.";
                return;
            }
            await core.Configure(profile,ct);
            State.Text = "Contacting NVIDIA…";
            await core.SignIn((message,url) => {
                State.Text = message;
                loginUrl = url;
                Login.Visibility = Visibility.Visible;
                OpenLogin(this,new());
            }, Remember.IsChecked == true,ct);
            Login.Visibility = Visibility.Collapsed;
            loginUrl = null;
            var launch = Stopwatch.StartNew();
            var session = await core.Allocate(ct, message => State.Text = message);
            var seatMs = launch.ElapsedMilliseconds;
            LastFps = Summary = Zone = null;
            var owner = new { sessionId=session["sessionId"]!.ToString(), streamingBaseUrl=session["streamingBaseUrl"]?.ToString() };
            bool started = false;
            try
            {
                var shown = new HashSet<string>();
                var polling = new QueueCadence();
                DateTime? awaitingConfirmation = null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (session["status"]?.ToString() == "7" || session["phase"]?.ToString() == "failed")
                        throw new IOException("NVIDIA ended the allocation. Check your account and try again.");
                    var current = session;
                    if (int.TryParse(session["queuePosition"]?.ToString(), out int position))
                        progress.Observe(position, loadingClock.Elapsed.TotalSeconds);
                    var ads = session["adState"];
                    bool required = ads?["sessionAdsRequired"]?.GetValue<bool>() == true || ads?["isAdsRequired"]?.GetValue<bool>() == true;
                    if (required && (ads?["sessionAds"] ?? ads?["ads"]) is JsonArray list)
                    {
                        foreach (var ad in list.OfType<JsonObject>())
                        {
                            string id = ad["adId"]?.ToString() ?? throw new IOException("Missing ad identifier.");
                            if (!shown.Add(id)) continue;
                            var confirmed = await ShowAd(core,owner.sessionId,ad,id,ct);
                            awaitingConfirmation = DateTime.UtcNow;
                            if (confirmed?["sessionId"]?.ToString() == owner.sessionId)
                            {
                                session = confirmed;
                                break;
                            }
                        }
                        // The final ad acknowledgement may already contain a
                        // ready seat. Re-evaluate the latest authoritative state.
                        if (!ReferenceEquals(current,session)) continue;
                    }
                    if (session["status"]?.ToString() is "2" or "3" && !required) break;
                    if (!required) awaitingConfirmation = null;
                    if (required && DateTime.UtcNow - (awaitingConfirmation ??= DateTime.UtcNow) > TimeSpan.FromSeconds(90))
                        throw new IOException("NVIDIA did not confirm ad playback. Try the NVIDIA client for this session.");
                    State.Text = required ? "Waiting for NVIDIA to confirm ad playback…" : "Waiting for a cloud PC";
                    RefreshLoading(null, EventArgs.Empty);
                    await Task.Delay(polling.DelayMs(session, required),ct);
                    session = (await core.Call("session.poll",owner,ct))["session"] ?? throw new IOException("The queue session ended.");
                }
                loadingTick.Stop();
                QueueFill.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                QueueFill.ScaleX = 1;
                QueueLabel.Text = "GEFORCE NOW FREE";
                QueueEta.Text = "Your PC is ready";
                QueueDetail.Text = "Starting the stream…";
                State.Text = $"Starting Velocity Streamer…   ·   Seat response {seatMs / 1000.0:0.0}s   ·   Ready {launch.Elapsed.TotalSeconds:0.0}s";
                gameWindow = new StreamWindow(source);
                gameWindow.Show();
                gameWindow.UpdateLayout();
                if (StartFullscreen.IsChecked == true) gameWindow.ToggleFullscreen();
                var report = new FrameReport(FrameGen.IsChecked == true);
                Frames.Text = report.Live;
                if (ShowFrames.IsChecked == true) gameWindow.ShowFrameRate(report.Live);
                ScreenMode.Visibility = Visibility.Visible;
                started = true;
                await core.Call("streamer.start",new {session, surface=gameWindow.Surface()},ct);
                StopLoading();
                await report.SaveAsync();
                Cancel.Content = "End session";
                long lastAction = 0;
                long nextStatsUpdate = 0;
                double fpsTotal = 0, bitrateTotal = 0;
                int fpsCount = 0, bitrateCount = 0;
                Zone = session["zone"]?.ToString();
                while (true)
                {
                    for (int tick=0;tick<4;tick++)
                    {
                        await Task.Delay(40,ct);
                        if (gameWindow.Changed)
                            await core.Call("streamer.surface.update",new {surface=gameWindow.Surface()},ct);
                    }
                    var stats = (await core.Call("streamer.status.get",null,ct))["streamer"]!;
                    var state = stats["status"]?.ToString();
                    if (state == "error") throw new IOException(stats["message"]?.ToString());
                    if (state == "stopped") break;
                    if (state != "streaming") { State.Text = stats["message"]?.ToString(); continue; }
                    var generation = stats["shortcutActionGeneration"]?.GetValue<long>() ?? 0;
                    if (generation > lastAction)
                    {
                        lastAction = generation;
                        var action = stats["shortcutAction"]?.ToString();
                        if (action == "stop-stream") break;
                        if (action == "toggle-fullscreen")
                        {
                            gameWindow.ToggleFullscreen();
                            await core.Call("streamer.surface.update",new {surface=gameWindow.Surface()},ct);
                        }
                    }
                    // Continue handling shortcuts on each poll. The renderer
                    // reports rates once a second, so limit dashboard redraws.
                    long now = Environment.TickCount64;
                    if (now < nextStatsUpdate) continue;
                    nextStatsUpdate = now + 450;
                    if (stats["framesPerSecond"]?.GetValue<double>() is double fps && fps > 0)
                    {
                        fpsTotal += fps;
                        LastFps = (fpsTotal / ++fpsCount).ToString("0.0");
                    }
                    if (stats["bitrateMbps"]?.GetValue<double>() is double bitrate && bitrate > 0)
                    {
                        bitrateTotal += bitrate;
                        bitrateCount++;
                    }
                    var mbps = bitrateCount == 0 ? "—" : (bitrateTotal/bitrateCount).ToString("0.0");
                    Summary = $"{mbps} Mbps avg  {stats["queueDropCount"]} queue drops";
                    report.Observe(stats);
                    Frames.Text = report.Live;
                    if (ShowFrames.IsChecked == true) gameWindow.ShowFrameRate(report.Live);
                    if (report.Changed) await report.SaveAsync();
                    State.Text = $"Velocity   •   {Zone}   •   {LastFps ?? "—"} FPS avg   •   {Summary}\n{core.PriorityStatus}\nF8 pointer lock    F11 fullscreen    Ctrl+Shift+Q end session";
                }
                State.Text = "Stream ended.";
            }
            finally
            {
                State.Text = "Releasing the GeForce NOW seat…";
                try { if (started) await core.Call("streamer.stop",new {reason="Velocity closed"},CancellationToken.None); }
                finally
                {
                    gameWindow?.Release();
                    gameWindow = null;
                    ScreenMode.Visibility = Visibility.Collapsed;
                    if (session["status"]?.ToString() != "7") await core.Call("session.stop",owner,CancellationToken.None);
                }
                if (started) Frames.Text = FrameReport.ReadLast();
                State.Text = "Session ended.";
            }
        }
        catch (OperationCanceledException) { State.Text = "Cancelled."; }
        catch (Exception ex) { State.Text = ex.Message; }
        finally
        {
            StopLoading();
            running = null;
            Login.Visibility = Visibility.Collapsed;
            loginUrl = null;
            Start.Visibility = Logout.Visibility = Consent.Visibility = Visibility.Visible;
            Cancel.Content = "Close";
        }
    }

    async Task<JsonNode?> ShowAd(CloudSession core,string sessionId,JsonObject ad,string adId,CancellationToken ct)
    {
        var file = (ad["adMediaFiles"] as JsonArray)?.OfType<JsonObject>()
            .Select(item => item["mediaFileUrl"]?.ToString()).FirstOrDefault(x=>!string.IsNullOrEmpty(x));
        if (!Uri.TryCreate(file ?? ad["adUrl"]?.ToString() ?? ad["mediaUrl"]?.ToString(),UriKind.Absolute,out var url)
            || url.Scheme != Uri.UriSchemeHttps) throw new IOException("No supported ad video was returned.");
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Ready(object? s,RoutedEventArgs e) => opened.TrySetResult();
        void Done(object? s,RoutedEventArgs e) => ended.TrySetResult();
        void Failed(object? s,ExceptionRoutedEventArgs e)
        {
            var err = new IOException("Unable to play the required NVIDIA ad. Check Windows media support.");
            if (!opened.TrySetException(err)) ended.TrySetException(err);
        }
        Task<JsonNode> Report(string action) => core.Call("session.ad.report",new {sessionId,adId,action,
            watchedTimeInMs=(long)Video.Position.TotalMilliseconds,pausedTimeInMs=0,
            clientTimestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds()},CancellationToken.None);
        State.Text = "GeForce NOW Free    •    Pre-session ad";
        Video.MediaOpened += Ready; Video.MediaEnded += Done; Video.MediaFailed += Failed;
        DisplayLoading(false);
        Video.Visibility = Visibility.Visible;
        try
        {
            Video.Source = url;
            Video.Play();
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(30),ct);
            await Report("start");
            try { await ended.Task.WaitAsync(TimeSpan.FromMinutes(3),ct); }
            catch { await Report("cancel"); throw; }
            return (await Report("finish"))["session"];
        }
        finally
        {
            Video.MediaOpened -= Ready; Video.MediaEnded -= Done; Video.MediaFailed -= Failed;
            Video.Close();
            Video.Visibility = Visibility.Collapsed;
            if (!ct.IsCancellationRequested) DisplayLoading(true);
        }
    }
}
