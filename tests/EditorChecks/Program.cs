using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SimpleMP4Editor;

namespace EditorChecks;

internal static class Program
{
    private static readonly CancellationToken Token = CancellationToken.None;

    [STAThread]
    private static int Main(string[] args)
    {
        var folder = Directory.CreateTempSubdirectory("simplemp4-check-");
        try
        {
            CheckGeometry();
            CheckSizeOptions();
            var sample = CheckVideosAsync(folder.FullName).GetAwaiter().GetResult();
            CheckWindow(sample, args.Length == 1 ? args[0] : null);
            Console.WriteLine("PASS  crop geometry, WebM input, decoded MP4 output, size limits, audio, file handling, WPF layout");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { folder.Delete(true); }
    }

    private static void Check(bool condition, string name)
    { if (!condition) throw new InvalidOperationException(name); }

    private static void CheckGeometry()
    {
        var r = new PixelRect(10, 20, 80, 60);
        Check(r.Adjust(Grip.Left, 1, 9, 100, 80, false) == r with { Left = 11 }, "single left edge");
        Check(r.Adjust(Grip.Right, -10, 0, 100, 80, true) == new PixelRect(20, 20, 70, 60), "mirror horizontally");
        Check(r.Adjust(Grip.Left|Grip.Bottom, -100, 100, 100, 80, true) == new PixelRect(0, 0, 90, 80), "corner mirror at bounds");
        Check(r.Adjust(Grip.Top, 0, 1, 100, 80, false) == r with { Top = 21 }, "single top edge");
        Check(r.Adjust(Grip.Top, 0, 1000, 100, 80, true).Height == 2, "prevent inversion");
        Check(r.Adjust(Grip.Move, -100, 100, 100, 80, false) == new PixelRect(0, 40, 70, 80), "move clamped");
    }

    private static void CheckSizeOptions()
    {
        var media = new MediaInfo("sample.mp4", 1920, 1080, 30, 60, true, false, 0, 1, 0);
        var auto = new SizeOptions();
        var standard = ExportFormat.Choose([new Clip(media)], auto);
        Check(standard == new ExportFormat(1280, 720, 30, 30, 96, 2490), "10 MB at 30 seconds");
        var vertical = ExportFormat.Choose([new Clip(media with { Width = 1080, Height = 1920, Duration = 60 })], auto);
        Check(vertical is { Width: 540, Height: 960, Fps: 30, AudioKbps: 96 }, "portrait scaling");
        var ntsc = ExportFormat.Choose([new Clip(media with { Fps = 60000d / 1001 })], auto);
        Check(Math.Abs(ntsc.Fps - 30000d / 1001) < .00001, "even frame decimation");
        var manual = ExportFormat.Choose([new Clip(media)], auto with { Fps = 0, ShortEdge = 0, AudioKbps = 0 });
        Check(manual is { Width: 1920, Height: 1080, Fps: 60, AudioKbps: 0, LowQuality: true }, "fixed settings and warning");
        var quiet = ExportFormat.Choose([new Clip(media with { HasAudio = false, Duration = 5 })], auto);
        Check(quiet is { Width: 1920, Fps: 60, AudioKbps: 0 }, "preserve high fps and no audio");
        Check(MediaTools.RetryFormat(standard, 10_000_000, 11_000_000).VideoKbps == 2207, "overshoot correction");
    }

    private static Task<byte[]> Ffmpeg(params string[] args) =>
        MediaTools.RunAsync("ffmpeg", ["-nostdin", "-v", "error", .. args], Token);

    private static async Task<byte[]> Pixels(string path) =>
        await Ffmpeg("-i", path, "-an", "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1");

    private static void Color(byte[] rgb, int w, int h, int frame, int x, int y, int red, int green, int blue)
    {
        int p = ((frame * h + y) * w + x) * 3;
        Check(Math.Abs(rgb[p] - red) < 30 && Math.Abs(rgb[p+1] - green) < 30 && Math.Abs(rgb[p+2] - blue) < 30,
            $"Frame {frame} ({x},{y}) expected RGB({red},{green},{blue}), got ({rgb[p]},{rgb[p+1]},{rgb[p+2]})");
    }

    private static async Task<Clip> CheckVideosAsync(string dir)
    {
        string source = Path.Combine(dir, "日本語 テスト映像.mp4"), tall = Path.Combine(dir, "縦.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "color=red:s=96x64:r=12:d=2,drawbox=x=48:y=0:w=48:h=32:c=lime:t=fill,drawbox=x=0:y=32:w=48:h=32:c=white:t=fill,drawbox=x=48:y=32:w=48:h=32:c=blue:t=fill",
            "-f", "lavfi", "-i", "sine=f=500:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", source);
        await Ffmpeg("-f", "lavfi", "-i", "color=yellow:s=40x80:r=25:d=1", "-c:v", "libx264", "-pix_fmt", "yuv420p", tall);
        var first = new Clip(await MediaTools.ProbeAsync(source, Token)) { Crop = new(1, 0, 49, 32) };
        first.SetBoundary(true, .5); first.SetBoundary(false, 1.5);
        var second = new Clip(await MediaTools.ProbeAsync(tall, Token));
        second.SetBoundary(false, .5);
        var last = first.Copy(); last.Crop = new(48, 32, 96, 64); last.SetBoundary(true, 1.25);
        Check(first.Length == 1 && last.Length == .25 && first.Crop != last.Crop, "independent duplicate");
        Clip[] sequence = [first, second, last];
        string outFile = Output.DefaultPath(sequence);
        Check(outFile.Contains("_ほか2本_結合"), "join filename");
        Check(Output.DefaultPath([first]).Contains("00m00s-00m01s"), "range filename");
        foreach (bool contain in new[] { true, false })
        {
            await MediaTools.ExportAsync(sequence, contain, outFile, null, Token, overwrite: !contain);
            var info = await MediaTools.ProbeAsync(outFile, Token);
            Check(info.Width == 48 && info.Height == 32 && info.HasAudio, "output dimensions and audio");
            var pixels = await Pixels(outFile);
            Check(pixels.Length == 21 * 48 * 32 * 3, "exact length at mixed fps");
            for (int i = 0; i < 21; i++)
            {
                if (i < 12) Color(pixels, 48, 32, i, 20, 12, 255, 0, 0);
                else if (i < 18) Color(pixels, 48, 32, i, 20, 12, 255, 255, 0);
                else Color(pixels, 48, 32, i, 20, 12, 0, 0, 255);
            }
            Color(pixels, 48, 32, 12, 2, 10, contain ? 0 : 255, contain ? 0 : 255, 0);
            var pcm = await Ffmpeg("-i", outFile, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", "pipe:1");
            Check(MeanVolume(pcm, .25) > 500 && MeanVolume(pcm, 1.1) < 30 && MeanVolume(pcm, 1.55) > 500, "audio alignment across silent clip");
        }

        string rotated = Path.Combine(dir, "回転.mp4");
        await Ffmpeg("-display_rotation:v:0", "90", "-i", source, "-c", "copy", rotated);
        var rot = new Clip(await MediaTools.ProbeAsync(rotated, Token));
        Check(rot.Media.Width == 64 && rot.Media.Height == 96, "rotation metadata");
        rot.Crop = new(32, 0, 64, 48); rot.SetBoundary(false, .5);
        string rotOut = Output.DefaultPath([rot]);
        await MediaTools.ExportAsync([rot], false, rotOut, null, Token);
        var rotatedPixels = await Pixels(rotOut);
        Color(rotatedPixels, 32, 48, 0, 16, 24, 0, 0, 255);
        Check((await MediaTools.StillAsync(rot.Media, 0, 128, Token)).Length > 0, "rotation preview");
        string proxy = Path.Combine(dir, "proxy.mp4");
        await MediaTools.MakeProxyAsync(rot.Media, proxy, Token);
        var proxyInfo = await MediaTools.ProbeAsync(proxy, Token);
        Check(proxyInfo.Width == 64 && proxyInfo.Height == 96 && !proxyInfo.NeedsProxy, "playback proxy orientation");

        // A one-pixel white column and a change halfway through distinguish the exact
        // crop origin and the chosen time interval from a rounded or untrimmed export.
        string stripe = Path.Combine(dir, "pixel-and-time.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "color=black:s=48x32:r=10:d=2,format=yuv444p,drawbox=x=7:y=0:w=1:h=32:c=white:t=fill:enable='gte(t,1)'",
            "-c:v", "libx264", "-crf", "0", stripe);
        var edge = new Clip(await MediaTools.ProbeAsync(stripe, Token)) { Crop = new(7, 0, 23, 16) };
        edge.SetBoundary(true, 1); edge.SetBoundary(false, 1.5);
        var detail = await MediaTools.StillAsync(edge.Media, edge.Start, null, Token);
        using (var stream = new MemoryStream(detail))
        {
            var png = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var pixels = new FormatConvertedBitmap(png, PixelFormats.Rgb24, null, 0);
            Check(pixels.PixelWidth == 48 && pixels.PixelHeight == 32, "magnifier keeps source dimensions");
            var row = new byte[48 * 3];
            pixels.CopyPixels(new Int32Rect(0, 8, 48, 1), row, row.Length, 0);
            Color(row, 48, 1, 0, 6, 0, 0, 0, 0);
            Color(row, 48, 1, 0, 7, 0, 255, 255, 255);
            Color(row, 48, 1, 0, 8, 0, 0, 0, 0);
        }
        string stripeOut = Output.DefaultPath([edge]);
        await MediaTools.ExportAsync([edge], false, stripeOut, null, Token);
        var columns = await Pixels(stripeOut);
        Check(columns.Length == 5 * 16 * 16 * 3, "exact trimmed interval");
        for (int frame = 0; frame < 5; frame++)
        {
            Color(columns, 16, 16, frame, 0, 8, 255, 255, 255);
            Color(columns, 16, 16, frame, 1, 8, 0, 0, 0);
        }

        Check(Output.DefaultPath(sequence).EndsWith("_2.mp4"), "collision naming");
        try { await MediaTools.ExportAsync([first], true, source, null, Token, overwrite: true); throw new Exception("input overwritten"); }
        catch (IOException) { }
        byte[] previous = await File.ReadAllBytesAsync(outFile);
        using var stop = new CancellationTokenSource();
        var interrupted = MediaTools.ExportAsync(sequence, true, outFile, null, stop.Token, overwrite: true);
        stop.Cancel();
        try { await interrupted; throw new Exception("cancel ignored"); } catch (OperationCanceledException) { }
        byte[] retained = await File.ReadAllBytesAsync(outFile);
        Check(previous.SequenceEqual(retained), "existing file preserved");
        Check(!Directory.EnumerateFiles(dir, ".simplemp4-*").Any(), "partial file cleaned");
        await CheckWebMAsync(dir, second);
        await CheckLimitedAsync(dir, second);
        return first;
    }

    private sealed class Stages : IProgress<ExportProgressInfo>
    {
        internal readonly HashSet<string> Seen = [];
        public void Report(ExportProgressInfo value) => Seen.Add(value.Stage);
    }

    private static async Task CheckLimitedAsync(string dir, Clip silent)
    {
        string input = Path.Combine(dir, "動き 60fps.mp4"), output = Path.Combine(dir, "容量指定.mp4");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=640x360:r=60:d=3", "-f", "lavfi", "-i", "sine=d=3",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", input);
        var clip = new Clip(await MediaTools.ProbeAsync(input, Token));
        foreach (var options in new SizeOptions[] {
            new(5_000_000), new(10_000_000, false), new(25_000_000),
            new(250_000, true, 240, 30), new(250_000, false, 240, 30, 0),
            new(150_000), new(150_000, false), new(120_000), new(120_000, false) })
        {
            var stages = new Stages();
            await MediaTools.ExportAsync([clip], false, output, stages, Token, true, options);
            var info = await MediaTools.ProbeAsync(output, Token);
            Check(new FileInfo(output).Length <= options.MaxBytes, "file size cap");
            Check(stages.Seen.Contains("映像を解析中") == options.TwoPass && stages.Seen.Contains("圧縮中"), "pass selection");
            Check(info.HasAudio == (options.AudioKbps != 0) && Math.Abs(info.Duration - 3) < .01, "duration and audio selection");
            if (options.MaxBytes < 1_000_000)
            {
                if (options.MaxBytes == 150_000)
                    Check(info is { Width: 640, Height: 360, Fps: 15 }, "automatic frame decimation before 240p");
                else
                    Check(info is { Width: 426, Height: 240, Fps: 30 }, "manual and automatic scale and fps");
                Check(new FileInfo(output).Length < new FileInfo(input).Length, "smaller than source");
            }
        }

        clip.Crop = new(1, 1, 320, 360);
        clip.SetBoundary(false, 1);
        await MediaTools.ExportAsync([clip, silent, clip], true, output, null, Token, true, new(500_000, true, 240, 30));
        var joined = await MediaTools.ProbeAsync(output, Token);
        Check(joined is { Width: 240, Height: 270, Fps: 30 } && Math.Abs(joined.Duration - 2.5) < .01, "odd portrait crop and mixed fps");
        var samples = await Ffmpeg("-i", output, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", "pipe:1");
        Check(MeanVolume(samples, .9) > 500 && MeanVolume(samples, 1.1) < 30 && MeanVolume(samples, 1.55) > 500, "30 fps audio alignment");

        var previous = await File.ReadAllBytesAsync(output);
        var tiny = silent.Copy();
        tiny.SetBoundary(false, .04);
        foreach (bool twoPass in new[] { false, true })
        {
            var stages = new Stages();
            try
            {
                await MediaTools.ExportAsync([tiny], false, output, stages, Token, true, new(1450, twoPass));
                throw new Exception("impossible cap ignored");
            }
            catch (IOException ex) when (ex.Message.Contains("指定容量")) { }
            Check(stages.Seen.Any(s => s.Contains("2/2")), "limited retries");
            Check((await File.ReadAllBytesAsync(output)).SequenceEqual(previous), "oversize output preserves existing file");
        }
        using var stop = new CancellationTokenSource();
        var job = MediaTools.ExportAsync([clip], false, output, null, stop.Token, true, new(500_000));
        stop.Cancel();
        try { await job; throw new Exception("analysis cancellation ignored"); } catch (OperationCanceledException) { }
        Check((await File.ReadAllBytesAsync(output)).SequenceEqual(previous), "cancelled analysis preserves previous output");
        Check(!Directory.EnumerateFiles(dir, ".simplemp4-*").Any(), "size export cleaned up");
    }

    private static async Task CheckWebMAsync(string dir, Clip silentMp4)
    {
        string source = Path.Combine(dir, "画面録画 テスト.WEBM");
        await Ffmpeg("-f", "lavfi", "-i", "color=red:s=64x32:r=12:d=2,drawbox=x=32:y=0:w=32:h=32:c=lime:t=fill",
            "-f", "lavfi", "-i", "sine=f=700:d=2", "-c:v", "libvpx-vp9", "-c:a", "libopus", "-live", "1", source);
        var media = await MediaTools.ProbeAsync(source, Token);
        Check(media.NeedsProxy && media.HasAudio && Math.Abs(media.Duration - 2) < .02, "WebM recording without header duration");
        Check((await MediaTools.StillAsync(media, .5, 128, Token)).Length > 0, "WebM seek preview");
        string proxy = Path.Combine(dir, "webm-preview.mp4");
        await MediaTools.MakeProxyAsync(media, proxy, Token);
        var preview = await MediaTools.ProbeAsync(proxy, Token);
        Check(!preview.NeedsProxy && preview.HasAudio, "WebM playback proxy");

        var clip = new Clip(media) { Crop = new(32, 0, 64, 32) };
        clip.SetBoundary(true, 1.25); clip.SetBoundary(false, 1.75);
        Clip[] mixed = [clip, silentMp4];
        string output = Output.DefaultPath(mixed);
        Check(Path.GetExtension(output) == ".mp4", "WebM default export extension");
        await MediaTools.ExportAsync(mixed, false, output, null, Token);
        var pixels = await Pixels(output);
        Check(pixels.Length == 12 * 32 * 32 * 3, "trimmed WebM and MP4 duration");
        Color(pixels, 32, 32, 5, 16, 16, 0, 255, 0);
        Color(pixels, 32, 32, 6, 16, 16, 255, 255, 0);
        var pcm = await Ffmpeg("-i", output, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", "pipe:1");
        Check(MeanVolume(pcm, .25) > 500 && MeanVolume(pcm, .75) < 30, "WebM audio followed by silent MP4");
        await MediaTools.ExportAsync(mixed, false, output, null, Token, true, new(100_000));
        Check(new FileInfo(output).Length <= 100_000 && (await Pixels(output)).Length == pixels.Length, "limited WebM join");
    }

    private static double MeanVolume(byte[] pcm, double second)
    {
        int start = (int)(second * 48000);
        return Enumerable.Range(start, 1000).Average(i => Math.Abs((int)BitConverter.ToInt16(pcm, i * 2)));
    }

    private static void CheckWindow(Clip sample, string? screenshot)
    {
        var app = new App();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        app.InitializeComponent();
        var window = new MainWindow();
        window.ApplyTemplate();
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(1140, 760)); content.Arrange(new Rect(0, 0, 1140, 760)); content.UpdateLayout();
        var list = (ListBox)window.FindName("ClipList");
        var items = (System.Collections.ObjectModel.ObservableCollection<Clip>)list.ItemsSource;
        items.Add(sample); list.SelectedIndex = 0;
        window.UpdateLayout();
        Check(((TextBlock)window.FindName("CropLabel")).Text == "48 × 32 px", "selection details");
        Check(((Button)window.FindName("ExportButton")).IsEnabled, "export enabled");
        Check(((Button)window.FindName("SizeButton")).IsEnabled, "size export enabled");
        CheckSizeDialog(sample, screenshot);
        var preview = (CheckBox)window.FindName("ResultMode");
        preview.IsChecked = true; preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(((CropOverlay)window.FindName("Overlay")).Visibility == Visibility.Collapsed, "result preview");
        if (screenshot != null)
        {
            var image = new BitmapImage();
            using var stream = new MemoryStream(Task.Run(() => MediaTools.StillAsync(sample.Media, 0, 1280, Token)).GetAwaiter().GetResult());
            image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit();
            ((Image)window.FindName("Still")).Source = image;
            preview.IsChecked = false; preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            content.Measure(new Size(1140, 760)); content.Arrange(new Rect(0, 0, 1140, 760)); content.UpdateLayout();
            var bmp = new RenderTargetBitmap(1140, 760, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using var output = File.Create(screenshot); png.Save(output);
        }
        app.Shutdown();
    }

    private static void CheckSizeDialog(Clip sample, string? screenshot)
    {
        var clip = new Clip(sample.Media with { Width = 1920, Height = 1080, Duration = 30, Fps = 60 });
        var dialog = new SizeDialog([clip], new());
        var box = (TextBox)dialog.FindName("SizeBox");
        var save = (Button)dialog.FindName("AcceptButton");
        Check(save.IsEnabled && ((TextBlock)dialog.FindName("Picture")).Text.Contains("1280 × 720"), "initial recommendation");
        box.Text = "0.01";
        Check(!save.IsEnabled, "too small budget");
        box.Text = "-1";
        Check(!save.IsEnabled, "invalid size");
        box.Text = "9.5";
        ((ComboBox)dialog.FindName("FrameRate")).SelectedIndex = 1;
        Check(save.IsEnabled && dialog.Options is { MaxBytes: 9_500_000, Fps: 0 }, "manual fps and decimal MB");
        ((ComboBox)dialog.FindName("FrameRate")).SelectedIndex = 0;
        box.Text = "10";
        ((Expander)dialog.FindName("Details")).IsExpanded = true;
        var content = (FrameworkElement)dialog.Content;
        content.Measure(new Size(432, double.PositiveInfinity));
        content.Arrange(new Rect(content.DesiredSize));
        content.UpdateLayout();
        Check(content.DesiredSize.Width <= 432 && content.ActualHeight > 400, "settings fit");
        if (screenshot != null)
        {
            var bmp = new RenderTargetBitmap(432, (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using var output = File.Create(Path.ChangeExtension(screenshot, "settings.png"));
            png.Save(output);
        }
    }
}
