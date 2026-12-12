using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SimpleMP4Editor;

internal static class MediaTools
{
    internal static async Task<byte[]> RunAsync(string name, IEnumerable<string> args, CancellationToken token,
        Action<string>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "tools", name + ".exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"{name} を起動できません。");
        using var stop = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        using var result = new MemoryStream();
        var errors = process.StandardError.ReadToEndAsync();
        if (progress == null)
            await process.StandardOutput.BaseStream.CopyToAsync(result).ConfigureAwait(false);
        else
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) progress(line);
        await process.WaitForExitAsync().ConfigureAwait(false);
        string message = (await errors.ConfigureAwait(false)).Trim();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new IOException(message.Length > 1600 ? message[^1600..] : message.Length > 0 ? message : $"{name} が終了コード {process.ExitCode} を返しました。");
        return result.ToArray();
    }

    private static double Value(JsonElement node, string key, double fallback = 0) =>
        node.TryGetProperty(key, out var item) && double.TryParse(item.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) ? value : fallback;

    private static double Ratio(string? text, char separator, double fallback)
    {
        string[]? parts = text?.Split(separator);
        return parts?.Length == 2 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var a)
            && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var b) && a > 0 && b > 0 ? a / b : fallback;
    }

    internal static async Task<MediaInfo> ProbeAsync(string path, CancellationToken token)
    {
        byte[] data = await RunAsync("ffprobe", ["-v", "error", "-show_streams", "-show_format", "-of", "json", path], token);
        using var json = JsonDocument.Parse(data);
        var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToList();
        var video = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "video"
            && (!s.TryGetProperty("disposition", out var d) || Value(d, "attached_pic") == 0));
        if (video.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("映像トラックがありません。");
        var audio = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "audio");
        var format = json.RootElement.GetProperty("format");
        int videoIndex = (int)Value(video, "index");
        double videoStart = Value(video, "start_time");
        double offset = videoStart - Value(format, "start_time");
        double fps = Math.Clamp(Ratio(video.GetProperty("avg_frame_rate").GetString(), '/', 30), 1, 240);
        double duration = Value(video, "duration", Value(format, "duration") - offset);
        if (duration <= 0 && Path.GetExtension(path).Equals(".webm", StringComparison.OrdinalIgnoreCase))
            duration = await ReadPacketDurationAsync(path, videoIndex, videoStart, fps, token);
        int width = (int)Value(video, "width"), height = (int)Value(video, "height");
        double sar = Ratio(video.TryGetProperty("sample_aspect_ratio", out var ratio) ? ratio.GetString() : null, ':', 1);
        width = (int)Math.Round(width * sar);
        int angle = 0;
        if (video.TryGetProperty("side_data_list", out var side))
            foreach (var entry in side.EnumerateArray())
                if (entry.TryGetProperty("rotation", out _)) angle = (int)Math.Round(Value(entry, "rotation"));
        if (Math.Abs(angle) % 180 == 90) (width, height) = (height, width);
        if (width < 1 || height < 1 || duration <= 0) throw new InvalidDataException("映像のサイズまたは長さを取得できません。");
        bool hasAudio = audio.ValueKind != JsonValueKind.Undefined;
        return new(Path.GetFullPath(path), width, height, duration, fps, hasAudio,
            angle != 0 || sar != 1 || Math.Abs(offset) > 0.001 || video.GetProperty("codec_name").GetString() != "h264",
            videoIndex, hasAudio ? (int)Value(audio, "index") : -1, offset);
    }

    // Browser recordings can omit both the stream and container duration.
    private static async Task<double> ReadPacketDurationAsync(string path, int videoIndex, double start, double fps, CancellationToken token)
    {
        double duration = 0;
        await RunAsync("ffprobe", ["-v", "error", "-select_streams", videoIndex.ToString(CultureInfo.InvariantCulture),
            "-show_entries", "packet=pts_time,duration_time", "-of", "csv=p=0", path], token, line =>
        {
            var fields = line.Split(',');
            if (!double.TryParse(fields[0], CultureInfo.InvariantCulture, out var pts) || !double.IsFinite(pts)) return;
            double length = fields.Length > 1 && double.TryParse(fields[1], CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds) && seconds > 0 ? seconds : 1 / fps;
            duration = Math.Max(duration, pts + length - start);
        });
        return duration;
    }

    // FFmpeg autorotates before this filter. All editing coordinates use square display pixels.
    private static string DisplayScale(MediaInfo m) => $"scale={m.Width}:{m.Height},setsar=1";

    internal static async Task<byte[]> StillAsync(MediaInfo media, double position, int? maxSide, CancellationToken token)
    {
        double seek = Math.Clamp(position, 0, Math.Max(0, media.Duration - 1 / media.Fps));
        string filter = DisplayScale(media);
        if (maxSide is int limit)
            filter += $",scale='min(iw,{limit})':'min(ih,{limit})':force_original_aspect_ratio=decrease";
        string[] encoding = maxSide.HasValue ? ["-c:v", "mjpeg", "-q:v", "3"]
            : ["-c:v", "png", "-compression_level", "1", "-pix_fmt", "rgb24"];
        return await RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-ss", Output.Number(Math.Max(0, seek + media.VideoOffset)),
            "-i", media.Path, "-map", $"0:{media.VideoIndex}", "-frames:v", "1", "-vf", filter, "-f", "image2pipe", .. encoding, "pipe:1"], token);
    }

    internal static async Task MakeProxyAsync(MediaInfo media, string file, CancellationToken token)
    {
        string filter = $"{DisplayScale(media)},scale='min(iw,1280)':'min(ih,1280)':force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1";
        var args = new List<string> { "-v", "error", "-nostdin", "-y", "-ss", Output.Number(Math.Max(0, media.VideoOffset)),
            "-i", media.Path, "-map", $"0:{media.VideoIndex}" };
        if (media.HasAudio) args.AddRange(["-map", $"0:{media.AudioIndex}"]);
        args.AddRange(["-t", Output.Number(media.Duration), "-vf", filter, "-c:v", "libx264", "-preset", "ultrafast",
            "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", file]);
        await RunAsync("ffmpeg", args, token);
    }

    internal static async Task ExportAsync(IReadOnlyList<Clip> clips, bool contain, string destination,
        IProgress<ExportProgressInfo>? progress, CancellationToken token, bool overwrite = false, SizeOptions? options = null)
    {
        if (clips.Count == 0) throw new InvalidOperationException("クリップを追加してください。");
        destination = Path.GetFullPath(destination);
        if (clips.Any(c => string.Equals(c.Media.Path, destination, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("入力動画と異なる保存先を選んでください。");
        var format = ExportFormat.Choose(clips, options);
        if (options != null && format.VideoKbps < ExportFormat.MinVideoKbps)
            throw new InvalidOperationException(ExportFormat.TooSmall);
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, $".simplemp4-{Guid.NewGuid():N}.mp4");
        var args = BuildExportArgs(clips, contain, format);
        DirectoryInfo? logs = null;
        try
        {
            if (options?.TwoPass == true) logs = Directory.CreateTempSubdirectory("simplemp4-pass-");
            for (int attempt = 0; ; attempt++)
            {
                string retry = attempt == 0 ? "" : $"容量を再調整中（{attempt}/2）  ";
                async Task EncodeAsync(string stage, string[] encoding, double start = 0, double span = 1)
                {
                    void Report(double value) => progress?.Report(new(retry + stage, start + span * value));
                    Report(0);
                    await RunAsync("ffmpeg", [.. args, .. encoding], token, line =>
                    {
                        if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out long us))
                            Report(Math.Clamp(us / 1e6 / format.Duration, 0, 1));
                    });
                }

                string[] sound = format.AudioKbps > 0
                    ? ["-map", "[audio]", "-c:a", "aac", "-b:a", $"{format.AudioKbps}k"] : [];
                string[] output = [.. sound, "-movflags", "+faststart", temp];
                if (options == null)
                    await EncodeAsync("書き出し中", ["-preset", "veryfast", "-crf", "18", .. output]);
                else if (logs != null)
                {
                    string[] settings = ["-preset", "medium", "-b:v", $"{format.VideoKbps}k",
                        "-passlogfile", Path.Combine(logs.FullName, $"pass{attempt}")];
                    // Consume the same concat outputs on both passes so their frame timelines agree.
                    string[] sink = format.AudioKbps > 0 ? ["-map", "[audio]", "-c:a", "pcm_s16le"] : [];
                    await EncodeAsync("映像を解析中", [.. settings, "-pass", "1", .. sink, "-f", "null", "-"], 0, .4);
                    await EncodeAsync("圧縮中", [.. settings, "-pass", "2", .. output], .4, .6);
                }
                else
                    await EncodeAsync("圧縮中", ["-preset", "veryfast", "-b:v", $"{format.VideoKbps}k", .. output]);

                token.ThrowIfCancellationRequested();
                long bytes = new FileInfo(temp).Length;
                if (options == null || bytes <= options.MaxBytes)
                {
                    File.Move(temp, destination, overwrite);
                    return;
                }
                if (attempt >= 2)
                    throw new IOException("指定容量を超えたため保存しませんでした。" + ExportFormat.TooSmall);
                format = RetryFormat(format, options.MaxBytes, bytes);
                File.Delete(temp);
            }
        }
        catch (IOException ex) when (options != null && ex.Message.Contains("requested bitrate is too low"))
        {
            throw new IOException(ExportFormat.TooSmall, ex);
        }
        finally
        {
            File.Delete(temp);
            logs?.Delete(true);
        }
    }

    internal static ExportFormat RetryFormat(ExportFormat format, long limit, long actual)
    {
        // Only the video rate can shrink. Account for audio when reducing the total rate.
        double ratio = .98 * limit / actual;
        int video = (int)Math.Floor((format.VideoKbps + format.AudioKbps) * ratio - format.AudioKbps);
        if (video < ExportFormat.MinVideoKbps) throw new InvalidOperationException(ExportFormat.TooSmall);
        return format with { VideoKbps = video };
    }

    private static List<string> BuildExportArgs(IReadOnlyList<Clip> clips, bool contain, ExportFormat format)
    {
        var (width, height, fps, _, _, _) = format;
        string rate = Output.Number(fps);
        bool audio = format.AudioKbps > 0;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-progress", "pipe:1" };
        var filters = new List<string>();
        var join = new StringBuilder();
        long totalFrames = 0;
        for (int i = 0; i < clips.Count; i++)
        {
            Clip c = clips[i];
            var m = c.Media;
            // Keep a frame before the cut, including cuts made inside the last frame.
            double from = Math.Max(0, c.Start - Math.Max(1, 2 / m.Fps));
            double seek = Math.Max(0, from + m.VideoOffset);
            double lead = c.Start + m.VideoOffset - seek;
            args.AddRange(["-ss", Output.Number(seek), "-t", Output.Number(lead + c.Length + 1 / m.Fps), "-i", m.Path]);
            long frames = ExportFormat.Frames(c, fps);
            long samples = (long)Math.Round((totalFrames + frames) * 48000 / fps) - (long)Math.Round(totalFrames * 48000 / fps);
            totalFrames += frames;
            string scale = contain ? $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2"
                : $"scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height}:exact=1";
            var r = c.Crop;
            // Crop in full chroma resolution so odd border positions are respected.
            filters.Add($"[{i}:{m.VideoIndex}]{DisplayScale(m)},format=yuv444p,crop={r.Width}:{r.Height}:{r.Left}:{r.Top}:exact=1," +
                $"{scale},setsar=1,setpts=PTS-{Output.Number(lead)}/TB,tpad=stop_mode=clone:stop_duration=1," +
                $"fps={rate}:start_time=0:round=near,trim=end_frame={frames},setpts=N/({rate}*TB),format=yuv420p[v{i}]");
            join.Append($"[v{i}]");
            if (audio)
            {
                string source = m.HasAudio
                    ? $"[{i}:{m.AudioIndex}]asetpts=PTS-{Output.Number(lead)}/TB,aresample=48000:async=1:first_pts=0,aformat=channel_layouts=stereo,apad"
                    : "anullsrc=r=48000:cl=stereo";
                filters.Add($"{source},atrim=end_sample={samples},asetpts=N/SR/TB[a{i}]");
                join.Append($"[a{i}]");
            }
        }
        filters.Add($"{join}concat=n={clips.Count}:v=1:a={(audio ? 1 : 0)}[video]{(audio ? "[audio]" : "")}");
        args.AddRange(["-filter_complex", string.Join(";", filters), "-map", "[video]"]);
        args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", "-r", rate]);
        return args;
    }
}
