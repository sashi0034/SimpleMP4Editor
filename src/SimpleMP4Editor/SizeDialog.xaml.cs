using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace SimpleMP4Editor;

public partial class SizeDialog : Window
{
    private readonly IReadOnlyList<Clip> clips;
    internal SizeOptions Options { get; private set; }

    internal SizeDialog(IReadOnlyList<Clip> clips, SizeOptions initial)
    {
        this.clips = clips;
        Options = initial;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        var source = ExportFormat.Choose(clips, null);
        SourceSummary.Text = $"編集後  {source.Width} × {source.Height}   ·   {source.Fps:0.###} fps   ·   {Output.Clock(source.Duration)}";
        SizeBox.Text = (initial.MaxBytes / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
        TwoPass.IsChecked = initial.TwoPass;
        Fast.IsChecked = !initial.TwoPass;
        Configure(Resolution, initial.ShortEdge, "元のサイズ", "p", [1080, 720, 540, 480, 360, 240]);
        Configure(FrameRate, initial.Fps, "元の fps", " fps", [60, 30, 24, 20, 15, 10]);
        Configure(Audio, initial.AudioKbps, "なし", " kbps", [128, 96, 64]);
        Audio.IsEnabled = source.AudioKbps > 0;
        Details.IsExpanded = initial.ShortEdge != null || initial.Fps != null || initial.AudioKbps != null;
        SizeBox.TextChanged += (_, _) => Refresh();
        Loaded += (_, _) => { SizeBox.Focus(); SizeBox.SelectAll(); };
        Refresh();
    }

    private void Configure(ComboBox box, int? value, string zero, string unit, int[] choices)
    {
        box.Items.Add(new ComboBoxItem { Content = "自動" });
        box.Items.Add(new ComboBoxItem { Content = zero, Tag = 0 });
        foreach (int choice in choices)
            box.Items.Add(new ComboBoxItem { Content = $"{choice}{unit}", Tag = choice });
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().First(item => (int?)item.Tag == value);
        box.SelectionChanged += (_, _) => Refresh();
    }

    private void Preset(object sender, RoutedEventArgs e) => SizeBox.Text = (string)((Button)sender).Tag;

    private void Refresh()
    {
        static int? Setting(ComboBox box) => (int?)((ComboBoxItem)box.SelectedItem).Tag;
        AcceptButton.IsEnabled = false;
        Warning.Visibility = Visibility.Visible;
        Target.Text = "";
        Summary.Visibility = Visibility.Collapsed;
        if (!decimal.TryParse(SizeBox.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal mb)
            || mb < .000001m || mb > long.MaxValue / 1_000_000m)
        {
            Warning.Text = "上限を正の数値で入力してください。例  9.5";
            return;
        }
        Options = new((long)(mb * 1_000_000), TwoPass.IsChecked == true, Setting(Resolution), Setting(FrameRate), Setting(Audio));
        var format = ExportFormat.Choose(clips, Options);
        if (format.VideoKbps < ExportFormat.MinVideoKbps)
        {
            Warning.Text = ExportFormat.TooSmall;
            return;
        }
        Summary.Visibility = Visibility.Visible;
        Target.Text = $"目標  約 {Options.MaxBytes * .97 / 1_000_000:0.####} MB";
        Picture.Text = $"{format.Width} × {format.Height}   ·   {format.Fps:0.###} fps";
        string audio = format.AudioKbps == 0 ? "なし" : $"{format.AudioKbps} kbps";
        Rates.Text = $"映像  {format.VideoKbps / 1000.0:0.###} Mbps     音声  {audio}";
        Warning.Text = "画質が低下する可能性があります。上限を増やすか、解像度や fps を下げてください。";
        Warning.Visibility = format.LowQuality ? Visibility.Visible : Visibility.Collapsed;
        AcceptButton.IsEnabled = true;
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        Refresh();
        if (AcceptButton.IsEnabled) DialogResult = true;
    }
}
