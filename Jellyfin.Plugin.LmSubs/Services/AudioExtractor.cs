using System.Diagnostics;
using Jellyfin.Plugin.LmSubs.Configuration;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.LmSubs.Services;

public class AudioExtractor
{
    private readonly IMediaEncoder _mediaEncoder;

    public AudioExtractor(IMediaEncoder mediaEncoder)
    {
        _mediaEncoder = mediaEncoder;
    }

    // Jellyfin's resolved encoder (config, bundled jellyfin-ffmpeg, or PATH) — bare
    // "ffmpeg" is not on PATH inside the official container.
    public string ResolveFfmpegPath(PluginConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config.FfmpegPath))
        {
            return config.FfmpegPath;
        }

        var encoder = _mediaEncoder.EncoderPath;
        return string.IsNullOrWhiteSpace(encoder) ? "ffmpeg" : encoder;
    }

    private string ResolveFfprobePath(PluginConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(config.FfmpegPath))
        {
            var probe = _mediaEncoder.ProbePath;
            if (!string.IsNullOrWhiteSpace(probe))
            {
                return probe;
            }
        }

        var ffmpeg = ResolveFfmpegPath(config);
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? string.Empty,
            Path.GetFileName(ffmpeg).Replace("ffmpeg", "ffprobe", StringComparison.OrdinalIgnoreCase));
        return File.Exists(ffprobe) ? ffprobe : "ffprobe";
    }

    public async Task<double> GetDurationSecondsAsync(string mediaPath, PluginConfiguration config, CancellationToken ct)
    {
        var ffprobe = ResolveFfprobePath(config);

        try
        {
            var (code, stdout, _) = await RunAsync(ffprobe,
                $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{mediaPath}\"", ct).ConfigureAwait(false);
            if (code == 0)
            {
                var line = stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
                if (double.TryParse(line, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0)
                {
                    return d;
                }
            }
        }
        catch
        {
        }

        return 0;
    }

    public async Task ExtractAsync(
        string mediaPath,
        int? audioStreamIndex,
        double startSeconds,
        double durationSeconds,
        string outputPath,
        PluginConfiguration config,
        CancellationToken ct)
    {
        var ffmpeg = ResolveFfmpegPath(config);
        var map = audioStreamIndex.HasValue ? $"-map 0:{audioStreamIndex.Value} " : "-map 0:a:0 ";
        var start = startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var dur = durationSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var args = $"-hide_banner -loglevel error -y -ss {start} -i \"{mediaPath}\" -t {dur} {map}" +
                   $"-vn -sn -dn -ac 1 -ar 16000 -b:a {config.AudioBitrateKbps}k \"{outputPath}\"";

        var (code, _, err) = await RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
        if (code != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
        {
            throw new InvalidOperationException($"ffmpeg audio extraction failed (exit {code}): {err.Trim()}");
        }
    }

    // Loudness envelope (max RMS per 0.1s bucket). silencedetect with a fixed
    // dB floor cannot separate dialogue from background music, so the timeline
    // is derived from the envelope with an adaptive threshold instead.
    public async Task<List<(double Time, double Rms)>> AnalyzeEnvelopeAsync(
        string audioPath, PluginConfiguration config, CancellationToken ct)
    {
        try
        {
            var ffmpeg = ResolveFfmpegPath(config);
            var args = $"-hide_banner -nostats -i \"{audioPath}\" " +
                       "-af \"astats=metadata=1:reset=1:length=0.1,ametadata=print:key=lavfi.astats.Overall.RMS_level:file=-\" -f null -";
            var (code, stdout, _) = await RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return new List<(double, double)>();
            }

            return ParseEnvelope(stdout);
        }
        catch
        {
            return new List<(double, double)>();
        }
    }

    internal static List<(double Time, double Rms)> ParseEnvelope(string stdout)
    {
        var samples = new List<(double Time, double Rms)>();
        double? t = null;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            var pt = line.IndexOf("pts_time:", StringComparison.Ordinal);
            if (pt >= 0)
            {
                var rest = line.AsSpan(pt + 9).Trim();
                var sp = rest.IndexOf(' ');
                var num = sp > 0 ? rest[..sp] : rest;
                if (double.TryParse(num, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var ts))
                {
                    t = ts;
                }

                continue;
            }

            var rl = line.IndexOf("RMS_level=", StringComparison.Ordinal);
            if (rl >= 0 && t.HasValue)
            {
                var num = line.AsSpan(rl + 10).Trim();
                if (double.TryParse(num, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var rms))
                {
                    samples.Add((t.Value, rms));
                }
            }
        }

        // Collapse to one (max) sample per 0.1s bucket so a slow frame cannot
        // hide a short burst of speech.
        var buckets = new SortedDictionary<long, double>();
        foreach (var (time, rms) in samples)
        {
            var key = (long)Math.Round(time * 10);
            buckets[key] = buckets.TryGetValue(key, out var cur) ? Math.Max(cur, rms) : rms;
        }

        return buckets.Select(kv => (kv.Key / 10.0, kv.Value)).ToList();
    }

    // Speech ranges from a loudness envelope, with a threshold that adapts to
    // the recording instead of assuming a fixed noise floor.
    internal static List<(double Start, double End)> AdaptiveSpeechRanges(
        List<(double Time, double Rms)> envelope,
        double minSilence = 0.45,
        double maxRunSeconds = 10.0)
    {
        if (envelope.Count == 0)
        {
            return new List<(double, double)>();
        }

        var levels = envelope.Select(e => e.Rms).ToList();
        var noise = Percentile(levels, 0.20);
        var peak = Percentile(levels, 0.95);

        // Place the threshold in the widest gap between noise and speech in the
        // level histogram. A fixed offset from the noise floor can land inside a
        // music bed that sits between the two (dialogue at -22 dB over a -38 dB
        // bed is common), which silently classifies the dialogue as silence.
        var threshold = Math.Clamp(GapThreshold(levels, noise, peak), -50.0, -20.0);

        var runs = RunsAbove(envelope, threshold, minSilence);

        // A run far longer than a sentence is almost certainly music or noise
        // that never dropped below the global threshold. Re-split it with a
        // threshold derived from its own distribution.
        var result = new List<(double Start, double End)>();
        foreach (var (a, b) in runs)
        {
            if (b - a <= maxRunSeconds)
            {
                result.Add((a, b));
                continue;
            }

            var inner = envelope.Where(e => e.Time >= a && e.Time < b).ToList();
            if (inner.Count < 10)
            {
                result.Add((a, b));
                continue;
            }

            var innerThreshold = Math.Max(Percentile(inner.Select(e => e.Rms).ToList(), 0.60), threshold + 4.0);
            var sub = RunsAbove(inner, innerThreshold, Math.Min(minSilence, 0.3));
            var speech = sub.Sum(r => r.End - r.Start);
            if (sub.Count > 0 && speech > 0.2 * (b - a))
            {
                result.AddRange(sub);
            }
            else
            {
                result.Add((a, b));
            }
        }

        return result.Where(r => r.End - r.Start > 0.15).OrderBy(r => r.Start).ToList();
    }

    private static List<(double Start, double End)> RunsAbove(
        List<(double Time, double Rms)> envelope, double threshold, double minSilence)
    {
        var runs = new List<(double, double)>();
        double? open = null;
        var silence = 0.0;
        var step = envelope.Count > 1 ? Math.Max(0.01, envelope[1].Time - envelope[0].Time) : 0.1;
        foreach (var (time, rms) in envelope)
        {
            if (rms > threshold)
            {
                open ??= time;
                silence = 0;
                continue;
            }

            if (open is null)
            {
                continue;
            }

            silence += step;
            if (silence >= minSilence)
            {
                runs.Add((open.Value, time - silence));
                open = null;
            }
        }

        if (open.HasValue)
        {
            runs.Add((open.Value, envelope[^1].Time));
        }

        return runs.Where(r => r.Item2 > r.Item1).ToList();
    }

    // Split noise from speech on the level histogram. A fixed offset from the
    // noise floor can land inside a music bed that sits between the two
    // (dialogue at -22 dB over a -38 dB bed is common), which silently
    // classifies the dialogue as silence.
    //
    // Two passes: a high threshold finds the loud speech population, and the
    // final threshold is the widest empty band between the noise floor and the
    // lowest speech peak, so a bed lower than the speech stays silence.
    private static double GapThreshold(List<double> levels, double noise, double peak)
    {
        if (peak - noise < 6.0)
        {
            return Math.Min(peak, noise + 6.0);
        }

        // Loud pass: the top tail of the distribution is speech for sure.
        var loud = Math.Max(noise + 0.6 * (peak - noise), Percentile(levels, 0.75));
        var speechLevels = levels.Where(v => v >= loud).ToList();
        var speechFloor = speechLevels.Count > 0 ? speechLevels.Min() : loud;

        var threshold = FindGap(levels, noise, Math.Max(speechFloor, noise + 6.0));
        return threshold ?? noise + 0.45 * (peak - noise);
    }

    // Midpoint of the widest empty band in [lo, hi]; null when there is none.
    private static double? FindGap(List<double> levels, double lo, double hi)
    {
        if (hi - lo < 3.0)
        {
            return null;
        }

        const double bucket = 1.0;
        var buckets = (int)Math.Ceiling((hi - lo) / bucket) + 1;
        var counts = new int[buckets];
        foreach (var v in levels)
        {
            if (v < lo || v > hi)
            {
                continue;
            }

            counts[(int)((v - lo) / bucket)]++;
        }

        // A band must be genuinely empty, not just sparsely populated.
        var minCount = Math.Max(1, levels.Count / 200);

        var bestStart = -1;
        var bestLen = 0;
        var runStart = -1;
        for (var i = 0; i < buckets; i++)
        {
            if (counts[i] < minCount)
            {
                runStart = runStart < 0 ? i : runStart;
                continue;
            }

            if (runStart >= 0)
            {
                // Ignore a run that starts at the very bottom: that is the noise
                // population itself, not a separation between populations.
                if (i - runStart > bestLen && runStart > 0)
                {
                    bestLen = i - runStart;
                    bestStart = runStart;
                }

                runStart = -1;
            }
        }

        if (runStart >= 0 && runStart > 0 && buckets - runStart > bestLen)
        {
            bestStart = runStart;
            bestLen = buckets - runStart;
        }

        if (bestStart < 0 || bestLen < 2)
        {
            return null;
        }

        // Take the top of the band: it sits just below the speech population, so
        // a quieter bed underneath it still counts as silence.
        return lo + (bestStart + bestLen) * bucket - 0.5;
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
        {
            return -60;
        }

        var sorted = values.OrderBy(v => v).ToList();
        var idx = Math.Clamp((int)(p * sorted.Count), 0, sorted.Count - 1);
        return sorted[idx];
    }

    // Speech activity via ffmpeg silencedetect on the already-extracted chunk audio.
    // Returns segment-relative speech ranges; empty list = detection unavailable.
    public async Task<List<(double Start, double End)>> DetectSpeechRangesAsync(
        string audioPath, double durationSeconds, PluginConfiguration config, CancellationToken ct)
    {
        // Preferred path: adaptive loudness envelope. A fixed dB floor cannot
        // tell dialogue from background music, and mis-detecting a music bed as
        // 30s of continuous speech is what put subtitles tens of seconds early.
        try
        {
            var envelope = await AnalyzeEnvelopeAsync(audioPath, config, ct).ConfigureAwait(false);
            var adaptive = AdaptiveSpeechRanges(envelope);
            if (adaptive.Count > 0)
            {
                return adaptive;
            }
        }
        catch
        {
            // fall through to silencedetect
        }

        try
        {
            var ffmpeg = ResolveFfmpegPath(config);
            var noise = Math.Clamp(config.SilenceNoiseDb, -60, -10);
            var minSilence = Math.Clamp(config.SilenceMinSeconds, 0.1, 5.0)
                .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            var args = $"-hide_banner -nostats -i \"{audioPath}\" -af silencedetect=noise={noise}dB:d={minSilence} -f null -";
            var (code, _, err) = await RunAsync(ffmpeg, args, ct).ConfigureAwait(false);
            if (code != 0)
            {
                return new List<(double, double)>();
            }

            return ParseSpeechRanges(err, durationSeconds);
        }
        catch
        {
            return new List<(double, double)>();
        }
    }

    internal static List<(double Start, double End)> ParseSpeechRanges(string ffmpegStderr, double duration)
    {
        var silences = new List<(double Start, double End)>();
        double? openStart = null;
        foreach (var line in ffmpegStderr.Split('\n'))
        {
            var s = line.IndexOf("silence_start:", StringComparison.Ordinal);
            if (s >= 0 && double.TryParse(
                    line.AsSpan(s + 14).Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var st))
            {
                openStart = st;
                continue;
            }

            var e = line.IndexOf("silence_end:", StringComparison.Ordinal);
            if (e >= 0 && openStart.HasValue)
            {
                var rest = line.AsSpan(e + 12).Trim();
                var sp = rest.IndexOf(' ');
                var num = sp > 0 ? rest[..sp] : rest;
                if (double.TryParse(num, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var en))
                {
                    silences.Add((openStart.Value, en));
                    openStart = null;
                }
            }
        }

        // Trailing silence runs to the end of the audio.
        if (openStart.HasValue && openStart.Value < duration)
        {
            silences.Add((openStart.Value, duration));
        }

        var speech = new List<(double Start, double End)>();
        var t = 0.0;
        foreach (var (s, e) in silences.OrderBy(x => x.Start))
        {
            if (s > t)
            {
                speech.Add((t, Math.Min(s, duration)));
            }

            t = Math.Max(t, e);
        }

        if (t < duration)
        {
            speech.Add((t, duration));
        }

        return speech.Where(r => r.End - r.Start > 0.05).ToList();
    }

    private static async Task<(int Code, string StdOut, string StdErr)> RunAsync(string file, string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {file}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}