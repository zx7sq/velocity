using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace Velocity;

public partial class MainWindow : FluentWindow
{
    readonly string path;
    readonly List<Game> games;
    readonly MouseTest mouse;
    readonly bool readOnly;
    CancellationTokenSource? testing;
    Game Current => (Game)Games.SelectedItem;
    static readonly string[] Modes = ["Competitive", "Clear motion", "Unstable connection"];
    static readonly string[] Tips = [
        "Start with automatic bitrate. If fast turns hitch, compare 720p at 60 FPS on the same Creative route.",
        "If turns look blurry with little loss, raise the manual bitrate cap by 5 Mbps if available. Revert if delay increases.",
        "Enable adjustment for poor network conditions if available. Compare Ethernet and Wi-Fi if loss persists."
    ];

    public MainWindow(string? dataFile = null)
    {
        InitializeComponent();
        mouse = new(this);
        path = dataFile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Velocity", "profiles.json");
        try { games = Library.Read(path); }
        catch (Exception ex)
        {
            readOnly = true;
            games = [new()];
            System.Windows.MessageBox.Show($"Could not load {path}. Saving is disabled to preserve the file.\n{ex.Message}", "Velocity");
        }
        Profiles.ItemsSource = Modes;
        Games.ItemsSource = games;
        Games.SelectedIndex = 0;
        Deactivated += (_, _) => { if (Tabs.SelectedIndex == 1) testing?.Cancel(); };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) testing?.Cancel(); };
        Closed += (_, _) => { testing?.Cancel(); mouse.Dispose(); };
    }

    void Attempt(Action action)
    {
        try { action(); }
        catch (Exception error) { Status.Text = error.Message; }
    }

    void Save()
    {
        if (readOnly) { Status.Text = "Changes are temporary. Profile storage is unavailable."; return; }
        Attempt(() => Library.Save(path, games));
    }

    void RefreshGame()
    {
        GameTitle.Text = Current.Name;
        HistoryTitle.Text = Current.Name + " sessions";
        History.ItemsSource = Current.Sessions;
        History.Items.Refresh();
        Comparison.Text = Session.Compare(Current.Sessions,Modes[Current.Profile]);
        ClearLink.IsEnabled = Current.Shortcut != null;
        var recent = Current.Sessions.Where(s => s.Profile == Modes[Current.Profile]).Take(2).ToArray();
        Recent.Text = recent.Length == 0 ? "No sessions recorded for this profile yet."
            : $"Last session   {recent[0].Time:g}    •    {recent[0].Client}    •    {recent[0].Fps?.ToString() ?? "—"} FPS    •    {recent[0].Region}";
        bool linked = Current.Shortcut != null && GameLauncher.IsInstalled;
        NativePlay.Visibility = IsFortnite ? Visibility.Visible : Visibility.Collapsed;
        Play.Content = !GameLauncher.IsInstalled ? "Open web player" : IsFortnite || linked ? "Play with NVIDIA" : "Open GeForce NOW";
        Route.Text = linked ? $"Linked to {Path.GetFileNameWithoutExtension(Current.Shortcut)}"
            : "Search for the game after opening, or link a GeForce NOW desktop shortcut for direct play.";
        if (IsFortnite) Route.Text = "First test game for Velocity’s custom streamer. Try sharpening and extra frames on your PC, or compare with NVIDIA’s client.";
        Status.Text = $"{NetworkTest.Connection}    •    Free plan    •    Match the profile manually in the NVIDIA client.";
        Target.Text = Current.Profile == 2 ? "720p   /   60 FPS   ·   15 Mbps connection" : "1080p   /   60 FPS   ·   25 Mbps connection";
        Advice.Text = Tips[Current.Profile];
        if (IsFortnite)
        {
            Target.Text = $"{(Current.Profile == 2 ? "720p" : "1080p")}   /   60 FPS   ·   {Current.Profile switch {1=>40,2=>15,_=>25}} Mbps cap";
            Advice.Text = "Velocity requests H.264. For a fair test, match resolution, frame rate, bitrate and server in both clients.";
        }
    }

    void GameChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Games.SelectedItem == null) return;
        Profiles.SelectedIndex = Current.Profile;
        ClearMeasurements();
        RefreshGame();
    }

    void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Games.SelectedItem == null || Profiles.SelectedIndex < 0 || Current.Profile == Profiles.SelectedIndex) return;
        Current.Profile = Profiles.SelectedIndex;
        RefreshGame();
        Save();
    }

    void AddGame(object sender, RoutedEventArgs e)
    {
        var name = Microsoft.VisualBasic.Interaction.InputBox("Game name", "Add game").Trim();
        if (name.Length == 0) return;
        if (name.Length > 60) { Status.Text = "Use a game name up to 60 characters."; return; }
        var game = games.Find(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (game == null)
        {
            game = new Game { Name = name };
            games.Add(game);
            Games.Items.Refresh();
        }
        Games.SelectedItem = game;
        Save();
    }

    void Link(object sender, RoutedEventArgs e) => Attempt(() =>
    {
        var picker = new OpenFileDialog { Filter = "GeForce NOW game shortcuts|*.lnk", DereferenceLinks = false,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
        if (picker.ShowDialog(this) != true) return;
        GameLauncher.Validate(picker.FileName);
        Current.Shortcut = picker.FileName;
        RefreshGame();
        Save();
    });

    void Unlink(object sender, RoutedEventArgs e)
    {
        Current.Shortcut = null;
        RefreshGame();
        Save();
    }

    bool IsFortnite => Current.Name.Equals("Fortnite",StringComparison.OrdinalIgnoreCase);
    void ClearMeasurements()
    {
        Fps.Clear(); Ping.Clear(); Loss.Clear(); Note.Clear(); Clarity.Clear(); Delay.Clear(); Region.Clear();
    }

    void LaunchVelocity(object sender, RoutedEventArgs e) => Attempt(() =>
    {
        testing?.Cancel();
        var player = new PlayWindow(Current.Profile) { Owner=this };
        player.ShowDialog();
        if (player.Summary == null) return;
        ClearMeasurements();
        Client.SelectedIndex = 0;
        Fps.Text = player.LastFps ?? "";
        Region.Text = player.Zone ?? "";
        Note.Text = player.Summary;
        Tabs.SelectedIndex = 3;
    });

    void Launch(object sender, RoutedEventArgs e) => Attempt(() =>
    {
        testing?.Cancel();
        GameLauncher.Launch(Current.Shortcut,IsFortnite);
        ClearMeasurements();
        Client.SelectedIndex = 1;
        WindowState = WindowState.Minimized;
    });

    void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Tabs) testing?.Cancel();
    }

    async void RunMouse(object sender, RoutedEventArgs e) => await Diagnose(true);
    async void RunNetwork(object sender, RoutedEventArgs e) => await Diagnose(false);

    async Task Diagnose(bool localMouse)
    {
        if (testing != null) { testing.Cancel(); return; }
        using var source = new CancellationTokenSource();
        testing = source;
        var button = localMouse ? MouseButton : NetworkButton;
        var result = localMouse ? MouseResult : NetworkResult;
        var bar = localMouse ? MouseProgress : NetworkProgress;
        button.Content = "Cancel";
        bar.Visibility = Visibility.Visible;
        bar.IsIndeterminate = !localMouse;
        bar.Value = 0;
        try
        {
            if (localMouse)
            {
                mouse.Start();
                result.Text = "Move continuously in circles for 10 seconds.";
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed.TotalSeconds < 10)
                {
                    await Task.Delay(100, source.Token);
                    bar.Value = Math.Min(100, watch.Elapsed.TotalSeconds * 10);
                }
                result.Text = mouse.Stop();
            }
            else
            {
                result.Text = "Checking your router…";
                result.Text = await NetworkTest.RunAsync(source.Token);
            }
        }
        catch (OperationCanceledException) { result.Text = "Test cancelled."; }
        catch (Exception ex) { result.Text = ex.Message; }
        finally
        {
            if (localMouse) mouse.Stop();
            button.Content = "Start test";
            bar.IsIndeterminate = false;
            bar.Visibility = Visibility.Collapsed;
            testing = null;
        }
    }

    void ViewSessions(object sender, RoutedEventArgs e) => Tabs.SelectedIndex = 3;

    void Record(object sender, RoutedEventArgs e)
    {
        static double? Read(string s) => string.IsNullOrWhiteSpace(s) ? null :
            double.TryParse(s, out var n) && double.IsFinite(n) ? n : -1;
        var fps = Read(Fps.Text);
        var ping = Read(Ping.Text);
        var loss = Read(Loss.Text);
        var clarity = Read(Clarity.Text);
        var delay = Read(Delay.Text);
        if (fps is <= 0 or > 1000 || ping is < 0 or > 60000 || loss is < 0 or > 100 ||
            clarity is < 1 or > 5 || clarity % 1 > 0 || delay is <= 0 or > 60000 ||
            (fps ?? ping ?? loss ?? clarity ?? delay) == null)
        { Status.Text = "Check the numeric measurements. Leave unavailable fields empty. Clarity must be 1–5."; return; }
        Current.Sessions.Insert(0, new(DateTime.Now, Modes[Current.Profile], fps, ping, loss, Note.Text.Trim(),
            Client.SelectedIndex == 0 ? "Velocity" : "NVIDIA",(int?)clarity,delay,Region.Text.Trim()));
        ClearMeasurements();
        RefreshGame();
        Save();
    }

    void Delete(object sender, RoutedEventArgs e)
    {
        if (History.SelectedItem is not Session item) return;
        Current.Sessions.Remove(item);
        RefreshGame();
        Save();
    }

    void Export(object sender, RoutedEventArgs e) => Attempt(() =>
    {
        var dialog = new SaveFileDialog { Filter = "JSON|*.json", FileName = "Velocity-sessions.json" };
        if (dialog.ShowDialog(this) == true)
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(new { Current.Name, Current.Sessions }));
    });

    async void Probe(object sender, RoutedEventArgs e)
    {
        ProbeButton.IsEnabled = false;
        EngineResult.Text = "Starting the native engine…";
        try { EngineResult.Text = await Streamer.ProbeAsync(); }
        catch (Exception ex) { EngineResult.Text = ex.Message; }
        finally { ProbeButton.IsEnabled = true; }
    }

    internal void Verify()
    {
        var dialog = new PlayWindow(0);
        dialog.Close();
        Session v = new(DateTime.Now, "Competitive", 60, null, null, "", "Velocity", 4, 42, "EU");
        var n = v with { Client="NVIDIA", Delay=50, Clarity=3 };
        if (!Session.Compare([v,n],v.Profile).Contains("-8 ms") ||
            Session.Compare([v,n with {Region="US"}],v.Profile).Contains("-8 ms"))
            throw new InvalidDataException("Region or input delay comparison failed");
        Profiles.SelectedIndex = 2;
        foreach (var index in new[] { 1, 2, 4, 3 }) { Tabs.SelectedIndex = index; UpdateLayout(); }
        Fps.Text = "60"; Ping.Text = "25"; Loss.Text = "101";
        Record(this, new());
        if (Current.Sessions.Count != 0) throw new InvalidDataException("Loss validation");
        Loss.Text = "0";
        Record(this, new());
        if (Library.Read(path)[0] is not { Profile: 2, Sessions.Count: 1 }) throw new InvalidDataException("Save");
        History.SelectedIndex = 0;
        Delete(this, new());
        if (Library.Read(path)[0].Sessions.Count != 0) throw new InvalidDataException("Delete");
        try { GameLauncher.Validate("Fortnite.url"); throw new Exception("Invalid shortcut accepted"); }
        catch (InvalidDataException) { }
    }
}
