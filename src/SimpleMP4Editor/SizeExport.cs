namespace SimpleMP4Editor;

// null selects automatic adjustment, zero keeps the source size/rate or removes audio.
internal sealed record SizeOptions(long MaxBytes = 10_000_000, bool TwoPass = true,
    int? ShortEdge = null, int? Fps = null, int? AudioKbps = null);

internal readonly record struct ExportProgressInfo(string Stage, double Fraction);

internal sealed record ExportFormat(int Width, int Height, double Fps, double Duration, int AudioKbps, int VideoKbps)
{
    private const double MinBitsPerPixel = .075;
    internal const int MinVideoKbps = 50;
    internal const string TooSmall = "容量が足りません。上限を増やすか、区間を短くするか、音声を「なし」にしてください。";
    internal bool LowQuality => VideoKbps * 1000.0 < MinBitsPerPixel * Width * Height * Fps;

    internal static long Frames(Clip clip, double fps) => Math.Max(1, (long)Math.Round(clip.Length * fps));

    internal static ExportFormat Choose(IReadOnlyList<Clip> clips, SizeOptions? options)
    {
        var (width, height) = Output.Size(clips[0]);
        double sourceFps = clips[0].Media.Fps;
        bool audio = clips.Any(c => c.Media.HasAudio);
        double DurationAt(double fps) => clips.Sum(c => Frames(c, fps)) / fps;
        if (options == null)
            return new(width, height, sourceFps, DurationAt(sourceFps), audio ? 192 : 0, 0);

        ExportFormat Candidate(int shortEdge, int rate)
        {
            int edge = options.ShortEdge ?? shortEdge;
            int limit = options.Fps ?? rate;
            double fps = limit == 0 ? sourceFps : Math.Min(sourceFps, limit);
            // Prefer an exact divisor for 59.94 -> 29.97 and similar source rates.
            double divisor = Math.Round(sourceFps / fps);
            if (options.Fps == null && sourceFps / divisor <= fps && sourceFps / divisor >= fps * .998)
                fps = sourceFps / divisor;
            double scale = edge == 0 ? 1 : Math.Min(1, (double)edge / Math.Min(width, height));
            int Even(int side) => Math.Max(2, (int)Math.Round(side * scale / 2) * 2);
            double duration = DurationAt(fps);
            double budget = options.MaxBytes * .97 * 8 / duration / 1000;
            int sound = !audio ? 0 : options.AudioKbps ?? (budget >= 3000 ? 128 : budget >= 1000 ? 96 : 64);
            int video = (int)Math.Clamp(Math.Floor(budget - sound), 0, 1_000_000);
            return new(Even(width), Even(height), fps, duration, sound, video);
        }

        var format = Candidate(0, 0);
        if (!format.LowQuality && format.VideoKbps >= MinVideoKbps) return format;
        foreach (var (edge, rate) in new (int, int)[] {
            (0, 30), (1080, 30), (720, 30), (540, 30), (480, 30), (360, 30),
            (360, 24), (360, 20), (360, 15), (240, 30), (240, 24), (240, 20), (240, 15) })
        {
            format = Candidate(edge, rate);
            if (!format.LowQuality && format.VideoKbps >= MinVideoKbps) return format;
        }
        return format;
    }
}
