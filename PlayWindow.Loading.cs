using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Velocity;

public partial class PlayWindow
{
    readonly Stopwatch loadingClock = new();
    readonly DispatcherTimer loadingTick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    QueueProgress progress = new();
    ObjectAnimationUsingKeyFrames? animation;

    // The supplied GIF stores changes as offset rectangles, including 1px
    // hold frames. Composite those once and preserve the original frame delays.
    static ObjectAnimationUsingKeyFrames DecodeLoadingGif()
    {
        using var source = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/loading.gif")).Stream;
        var gif = new GifBitmapDecoder(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var timeline = new ObjectAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        var canvas = new RenderTargetBitmap(480,428,96,96,PixelFormats.Pbgra32);
        var time = TimeSpan.Zero;
        foreach (var frame in gif.Frames)
        {
            var metadata = (BitmapMetadata)frame.Metadata;
            int Read(string path) => Convert.ToInt32(metadata.GetQuery(path));
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawImage(frame, new Rect(Read("/imgdesc/Left"), Read("/imgdesc/Top"),
                    frame.PixelWidth, frame.PixelHeight));
            }
            canvas.Render(visual);
            // Downsample after compositing so transparent delta edges don't leave trails.
            var scaled = new TransformedBitmap(canvas, new ScaleTransform(0.5,0.5));
            var snapshot = new WriteableBitmap(scaled);
            snapshot.Freeze();
            timeline.KeyFrames.Add(new DiscreteObjectKeyFrame(snapshot, KeyTime.FromTimeSpan(time)));
            time += TimeSpan.FromMilliseconds(Math.Max(20, Read("/grctlext/Delay") * 10));
        }
        timeline.Duration = time;
        timeline.Freeze();
        return timeline;
    }

    void StartLoading()
    {
        Frames.Visibility = Visibility.Collapsed;
        progress = new QueueProgress();
        loadingClock.Restart();
        QueueFill.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        QueueFill.ScaleX = 0;
        loadingTick.Tick += RefreshLoading;
        DisplayLoading(true);
    }

    void DisplayLoading(bool visible)
    {
        if (visible)
        {
            LoadingPanel.Visibility = Visibility.Visible;
            animation ??= DecodeLoadingGif();
            LoadingGif.BeginAnimation(Image.SourceProperty, animation);
            RefreshLoading(null, EventArgs.Empty);
            loadingTick.Start();
        }
        else
        {
            loadingTick.Stop();
            LoadingGif.BeginAnimation(Image.SourceProperty, null);
            LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    void StopLoading()
    {
        DisplayLoading(false);
        loadingClock.Stop();
        loadingTick.Tick -= RefreshLoading;
        animation = null;
        Frames.Visibility = Visibility.Visible;
    }

    void RefreshLoading(object? sender, EventArgs args)
    {
        var view = progress.Read(loadingClock.Elapsed.TotalSeconds);
        QueueLabel.Text = view.Label;
        QueueEta.Text = view.Estimate;
        QueueDetail.Text = view.Detail;
        QueueFill.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(QueueFill.ScaleX, view.Fill, TimeSpan.FromMilliseconds(900)));
    }

    internal async Task PreviewQueue()
    {
        Start.Visibility = Logout.Visibility = Consent.Visibility = Visibility.Collapsed;
        Cancel.Content = "Cancel";
        State.Text = "Waiting for a cloud PC";
        StartLoading();
        progress.Observe(40, -60);
        progress.Observe(24, 0);
        RefreshLoading(null, EventArgs.Empty);
        if (animation?.KeyFrames.Count != 19 || QueueEta.Text != "About 2 min")
            throw new InvalidOperationException("Queue estimate or animation failed.");
        var initial = LoadingGif.Source;
        await Task.Delay(220);
        if (LoadingGif.Source == null || ReferenceEquals(initial,LoadingGif.Source))
            throw new InvalidOperationException("Loading animation did not advance.");
        DisplayLoading(false);
        if (loadingTick.IsEnabled || LoadingPanel.IsVisible)
            throw new InvalidOperationException("Loading panel still active during ads.");
        DisplayLoading(true);
        if (progress.Read(45).Estimate != "Recalculating…" || progress.Read(45).Fill >= 1)
            throw new InvalidOperationException("Stalled queue displayed a false completion.");
        Closed += (_,_) => StopLoading();
    }
}
