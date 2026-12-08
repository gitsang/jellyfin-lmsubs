using System.Collections.Concurrent;
using Jellyfin.Plugin.LmSubs.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LmSubs.Services;

// One ASR pass per item, shared by every target language. Translation jobs attach
// to the session and consume source cues chunk by chunk as they are produced.
public class AsrSession
{
    public Guid ItemId { get; init; }

    public string ItemName { get; set; } = string.Empty;

    public string Status { get; set; } = "queued";

    public string Stage { get; set; } = string.Empty;

    public double Progress { get; set; }

    public string? Error { get; set; }

    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    public int ChunkCount { get; set; }

    public List<SubtitleCue> Cues { get; } = new();

    // Number of chunks whose cues are fully appended to Cues.
    public int ChunksDone { get; private set; }

    // Cumulative cue count after each chunk (index i = cues produced through chunk i).
    public List<int> ChunkEndCounts { get; } = new();

    public CancellationTokenSource Cts { get; } = new();

    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Raised after each chunk is appended and when the session finishes.
    public event Action? ChunkReady;

    public void AppendChunk(List<SubtitleCue> cues)
    {
        lock (Cues)
        {
            Cues.AddRange(cues);
            ChunksDone++;
            ChunkEndCounts.Add(Cues.Count);
            Progress = ChunkCount > 0 ? (double)ChunksDone / ChunkCount : 0;
        }

        ChunkReady?.Invoke();
    }

    // Adopt a transcript that is already complete on disk (after a restart) so
    // translation can start immediately instead of re-running the whole ASR pass.
    public void AdoptTranscript(List<SubtitleCue> cues)
    {
        lock (Cues)
        {
            Cues.Clear();
            Cues.AddRange(cues);
            ChunkCount = 1;
            ChunksDone = 1;
            ChunkEndCounts.Clear();
            ChunkEndCounts.Add(Cues.Count);
            Progress = 1;
        }

        Status = "done";
        Stage = "Done";
        Completion.TrySetResult();
        ChunkReady?.Invoke();
    }

    public void NotifyFinished() => ChunkReady?.Invoke();

    public List<SubtitleCue> SnapshotCues()
    {
        lock (Cues)
        {
            return Cues.ToList();
        }
    }
}

// Per (item, language) job riding on the shared ASR session.
// Mode: source | bilingual. One translation job per language produces paired
// (src\ndst) cues; "translated" downloads are rendered views of the same data.
public class GenerationJob
{
    public Guid ItemId { get; init; }

    public string ItemName { get; set; } = string.Empty;

    public string Status { get; set; } = "queued";

    public string Stage { get; set; } = string.Empty;

    public double Progress { get; set; }

    public double AsrProgress { get; set; }

    public double TranslateProgress { get; set; }

    public string? Error { get; set; }

    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    public DateTime? FinishedUtc { get; set; }

    public string TargetLanguage { get; set; } = string.Empty;

    public string Mode { get; set; } = "bilingual";

    public bool Translate => Mode != "source";

    // Cache key: source or bi-<langslug> (paired src\ndst cues; translated SRTs
    // are rendered from these on demand).
    public string CacheKey => Mode == "source" ? "source" : "bi-" + SubtitleStore.LangSlug(TargetLanguage);

    public CancellationTokenSource Cts { get; } = new();

    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

// ASR runs once per item; each target language gets its own translation job that
// consumes the shared transcript. The final SRT is rendered only when complete —
// Jellyfin's SubtitleManager then saves/registers it like any downloaded subtitle.
public class SubtitleService
{
    private readonly ILibraryManager _libraryManager;
    private readonly MediaBrowser.Model.Globalization.ILocalizationManager _localization;
    private readonly SubtitleStore _store;
    private readonly OpenAiClient _openAi;
    private readonly AudioExtractor _extractor;
    private readonly LmLog _logger;

    private readonly ConcurrentDictionary<Guid, AsrSession> _sessions = new();
    private readonly ConcurrentDictionary<(Guid ItemId, string Lang), GenerationJob> _jobs = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _controlLocks = new();
    private readonly SemaphoreSlim _asrGate = new(1, 1);

    public SubtitleService(
        ILibraryManager libraryManager,
        MediaBrowser.Model.Globalization.ILocalizationManager localization,
        SubtitleStore store,
        OpenAiClient openAi,
        AudioExtractor extractor,
        ILogger<SubtitleService> logger)
    {
        _libraryManager = libraryManager;
        _localization = localization;
        _store = store;
        _openAi = openAi;
        _extractor = extractor;
        _logger = new LmLog(logger);
        _openAi.AttachLogger(_logger);
    }

    private static PluginConfiguration Config =>
        Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public SubtitleStore Store => _store;

    private Video GetVideo(Guid itemId) =>
        _libraryManager.GetItemById(itemId) as Video
        ?? throw new KeyNotFoundException($"Video item not found: {itemId}");

    public (string Path, double Duration) ResolveMedia(Guid itemId)
    {
        var video = GetVideo(itemId);
        var sources = video.GetMediaSources(true);
        var source = sources.FirstOrDefault() ?? throw new InvalidOperationException("Item has no usable MediaSource");
        var path = source.Path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            throw new FileNotFoundException($"Media file missing or not accessible to Jellyfin: {path}");
        }

        double duration = source.RunTimeTicks.HasValue ? TimeSpan.FromTicks(source.RunTimeTicks.Value).TotalSeconds : 0;
        return (path, duration);
    }

    public Guid FindItemIdByMediaPath(string? mediaPath)
    {
        if (string.IsNullOrEmpty(mediaPath))
        {
            return Guid.Empty;
        }

        var query = new InternalItemsQuery { Path = mediaPath, MediaTypes = new[] { Jellyfin.Data.Enums.MediaType.Video }, Recursive = true };
        var item = _libraryManager.GetItemList(query).FirstOrDefault();
        return item?.Id ?? Guid.Empty;
    }

    // Search dialog language (ISO code like "chi"/"zh" or a display name) -> prompt-friendly name.
    public static string NormalizeTargetLanguage(string? language)
    {
        var l = (language ?? string.Empty).Trim();
        if (l.Length == 0)
        {
            return "Chinese (Simplified)";
        }

        return l.ToLowerInvariant() switch
        {
            "chi" or "zho" or "zh" or "zh-cn" or "zh-hans" => "Chinese (Simplified)",
            "zh-tw" or "zh-hk" or "zh-hant" => "Chinese (Traditional)",
            "eng" or "en" => "English",
            "jpn" or "ja" => "Japanese",
            "kor" or "ko" => "Korean",
            "fre" or "fra" or "fr" => "French",
            "ger" or "deu" or "de" => "German",
            "spa" or "es" => "Spanish",
            "rus" or "ru" => "Russian",
            "ita" or "it" => "Italian",
            "por" or "pt" => "Portuguese",
            "ara" or "ar" => "Arabic",
            "tha" or "th" => "Thai",
            "vie" or "vi" => "Vietnamese",
            "und" => "Chinese (Simplified)",
            _ => l
        };
    }

    public static string ThreeLetterLanguage(string language)
    {
        var l = (language ?? string.Empty).ToLowerInvariant();
        if (l.Contains("chinese") || l.Contains("中文") || l.Contains("汉语") || l.Contains("漢"))
        {
            return "chi";
        }

        if (l.Contains("english") || l.Contains("英"))
        {
            return "eng";
        }

        if (l.Contains("japan") || l.Contains("日"))
        {
            return "jpn";
        }

        if (l.Contains("korean") || l.Contains("韩") || l.Contains("韓"))
        {
            return "kor";
        }

        if (l.Contains("french") || l.Contains("法"))
        {
            return "fre";
        }

        if (l.Contains("german") || l.Contains("德"))
        {
            return "ger";
        }

        if (l.Contains("spanish") || l.Contains("西班牙"))
        {
            return "spa";
        }

        if (l.Contains("russian") || l.Contains("俄"))
        {
            return "rus";
        }

        return "und";
    }

    public IReadOnlyList<GenerationJob> AllJobs() => _jobs.Values.ToList();

    public AsrSession? GetSession(Guid itemId) => _sessions.TryGetValue(itemId, out var s) ? s : null;

    public string? ItemName(Guid itemId) => _libraryManager.GetItemById(itemId)?.Name;

    // Best display name for the video's original language (metadata → ISO code → "Source").
    public string SourceLanguageName(Guid itemId)
    {
        var video = _libraryManager.GetItemById(itemId);
        var raw = video?.PreferredMetadataLanguage;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Source";
        }

        var culture = _localization.FindLanguageInfo(raw);
        return culture?.DisplayName?.Split(';')[0].Trim() ?? raw;
    }

    public string SourceLanguageCode(Guid itemId)
    {
        var video = _libraryManager.GetItemById(itemId);
        var raw = video?.PreferredMetadataLanguage;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "und";
        }

        var culture = _localization.FindLanguageInfo(raw);
        return culture?.ThreeLetterISOLanguageName ?? "und";
    }

    // Forget in-memory jobs/sessions for an item (after cancel) so the task list
    // and future searches don't resurrect deleted entries.
    public void Forget(Guid itemId, string? langSlug = null)
    {
        foreach (var key in _jobs.Keys.Where(k => k.ItemId == itemId && (langSlug == null || k.Lang == langSlug)).ToList())
        {
            _jobs.TryRemove(key, out _);
        }

        if (langSlug == null && _sessions.TryRemove(itemId, out var session))
        {
            session.Cts.Cancel();
        }
    }

    public GenerationJob? GetJob(Guid itemId, string? targetLanguage = null)
    {
        if (targetLanguage != null)
        {
            return _jobs.TryGetValue((itemId, SubtitleStore.LangSlug(targetLanguage)), out var j) ? j : null;
        }

        return _jobs.Where(kv => kv.Key.ItemId == itemId)
            .OrderByDescending(kv => kv.Value.StartedUtc)
            .Select(kv => kv.Value)
            .FirstOrDefault();
    }

    public bool Cancel(Guid itemId)
    {
        var cancelled = false;
        foreach (var kv in _jobs.Where(kv => kv.Key.ItemId == itemId && kv.Value.Status is "queued" or "running"))
        {
            kv.Value.Cts.Cancel();
            cancelled = true;
        }

        if (_sessions.TryGetValue(itemId, out var session) && session.Status is "queued" or "running")
        {
            session.Cts.Cancel();
            cancelled = true;
        }

        return cancelled;
    }

    public GenerationJob EnsureRunning(Guid itemId, bool translate = true, string? targetLanguage = null, bool restart = false) =>
        EnsureRunning(itemId, translate ? "translated" : "source", targetLanguage, restart);

    public GenerationJob EnsureRunning(Guid itemId, string mode, string? targetLanguage = null, bool restart = false) =>
        EnsureRunning(itemId, out _, mode, targetLanguage, restart);

    public GenerationJob EnsureRunning(Guid itemId, out bool created, string mode, string? targetLanguage = null, bool restart = false)
    {
        var lang = NormalizeTargetLanguage(targetLanguage);
        // translated and bilingual share one job: same translation, different render.
        var jobMode = mode == "source" ? "source" : "bilingual";
        var key = (itemId, jobMode == "source" ? "source" : "bi-" + SubtitleStore.LangSlug(lang));

        var controlLock = _controlLocks.GetOrAdd(itemId, _ => new SemaphoreSlim(1, 1));
        controlLock.Wait();
        try
        {
            created = false;

            // A complete cached result means no work: return a finished stub without
            // touching the ASR session (restart=true forces a real rerun).
            var cachedSrt = jobMode == "source"
                ? _store.EnsureSourceSrt(itemId)
                : _store.GetAnyTranslationSrt(itemId, SubtitleStore.LangSlug(lang));
            if (!restart && cachedSrt != null)
            {
                var cachedJob = new GenerationJob
                {
                    ItemId = itemId,
                    TargetLanguage = lang,
                    Mode = jobMode,
                    ItemName = ItemName(itemId) ?? itemId.ToString(),
                    Status = "done",
                    Progress = 1,
                    AsrProgress = 1,
                    TranslateProgress = 1,
                    Stage = "Cached"
                };
                cachedJob.Completion.TrySetResult();
                _jobs[key] = cachedJob;
                return cachedJob;
            }

            if (_jobs.TryGetValue(key, out var existing))
            {
                if (existing.Status is "queued" or "running")
                {
                    if (!restart)
                    {
                        return existing;
                    }

                    existing.Cts.Cancel();
                }
                else if (!restart && existing.Status == "done")
                {
                    return existing;
                }
            }

            var session = EnsureSession(itemId, restart);
            var job = new GenerationJob
            {
                ItemId = itemId,
                TargetLanguage = lang,
                Mode = jobMode,
                ItemName = session.ItemName
            };

            _jobs[key] = job;
            created = true;
            _ = Task.Run(() => RunJobAsync(job, session));
            return job;
        }
        finally
        {
            controlLock.Release();
        }
    }

    // Caller holds the item control lock.
    private AsrSession EnsureSession(Guid itemId, bool restart)
    {
        if (_sessions.TryGetValue(itemId, out var existing))
        {
            if (!restart && existing.Status is "queued" or "running" or "done")
            {
                return existing;
            }

            existing.Cts.Cancel();
        }

        var session = new AsrSession
        {
            ItemId = itemId,
            ItemName = GetVideo(itemId).Name ?? itemId.ToString()
        };

        // A finished cached transcript makes the ASR pass unnecessary: a
        // translation that failed half-way (provider timeout, moderation) is
        // retried against the existing cues instead of paying for transcription
        // again. source.srt only exists once ASR ran to completion, so a
        // half-transcribed item still gets a fresh pass.
        var transcript = !restart && _store.HasRenderedSourceSrt(itemId)
            ? _store.LoadSourceCues(itemId)
            : new List<SubtitleCue>();
        if (transcript.Count > 0)
        {
            _sessions[itemId] = session;
            session.AdoptTranscript(transcript);
            _logger.Info("LMSubs: reusing cached transcript for {Item} ({Count} cues)", session.ItemName, transcript.Count);
            return session;
        }

        _sessions[itemId] = session;
        _ = Task.Run(() => RunAsrAsync(session));
        return session;
    }

    private async Task RunAsrAsync(AsrSession session)
    {
        // One ffmpeg/ASR pass at a time server-wide; translation jobs run freely.
        try
        {
            await _asrGate.WaitAsync(session.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            FinishSession(session, "cancelled");
            return;
        }

        var config = Config;
        var tempDir = Path.Combine(Path.GetTempPath(), "lmsubs-" + session.ItemId.ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var ct = session.Cts.Token;
            session.Status = "running";

            var (path, duration) = ResolveMedia(session.ItemId);
            if (duration <= 0)
            {
                duration = await _extractor.GetDurationSecondsAsync(path, config, ct).ConfigureAwait(false);
            }

            if (duration <= 0)
            {
                throw new InvalidOperationException("Cannot determine media duration (ffprobe unavailable? set the ffmpeg path in plugin settings)");
            }

            // Chunk on speech activity, not on a fixed 600s clock. A provider
            // that returns no timestamps hands back one blob of text per chunk,
            // so timing has to be inferred from pauses; over 600s that guess is
            // off by tens of seconds. Shorter windows keep the error local.
            var chunk = Math.Clamp(config.ChunkSeconds, 30, 3600);
            var windows = await PlanWindowsAsync(path, duration, chunk, tempDir, config, ct).ConfigureAwait(false);
            session.ChunkCount = windows.Count;
            _logger.Debug("LMSubs: ASR start {Item}: {Duration:0}s, {Chunks} speech windows (max {Chunk}s)",
                session.ItemName, duration, session.ChunkCount, chunk);

            for (var i = 0; i < session.ChunkCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (cs, len) = windows[i];
                session.Stage = $"Transcribing {fmt(cs)}–{fmt(cs + len)} ({i + 1}/{session.ChunkCount})";

                var file = Path.Combine(tempDir, $"chunk_{i:0000}.mp3");
                await _extractor.ExtractAsync(path, null, cs, len, file, config, ct).ConfigureAwait(false);
                List<AsrSegment> segments;
                List<(double Start, double End)>? speechRanges = null;
                try
                {
                    segments = await _openAi.TranscribeAsync(file, cs, len, config, ct).ConfigureAwait(false);

                    // Timestamp-less provider (one segment spanning the whole chunk):
                    // derive the timeline from the loudness envelope.
                    if (segments.Count == 1 &&
                        segments[0].StartSeconds <= cs + 0.01 &&
                        segments[0].EndSeconds >= cs + len - 0.01)
                    {
                        var ranges = await _extractor.DetectSpeechRangesAsync(file, len, config, ct).ConfigureAwait(false);
                        if (ranges.Count > 0)
                        {
                            speechRanges = ranges.Select(r => (r.Start + cs, r.End + cs)).ToList();
                            _logger.Debug("LMSubs: chunk {Index}: {Ranges} speech ranges", i + 1, ranges.Count);
                        }
                        else
                        {
                            _logger.Debug("LMSubs: chunk {Index}: no speech ranges, proportional timing", i + 1);
                        }
                    }
                }
                finally
                {
                    try { File.Delete(file); } catch { /* best effort */ }
                }

                var chunkCues = SubtitleText.Normalize(segments, speechRanges: speechRanges);
                session.AppendChunk(chunkCues);
                _store.SaveSourceCues(session.ItemId, session.SnapshotCues());
                _logger.Debug("LMSubs: ASR chunk {Index}/{Total} of {Item}: {Cues} cues", i + 1, session.ChunkCount, session.ItemName, chunkCues.Count);
            }

            _store.Render(session.ItemId, translated: false, "source", session.SnapshotCues());
            _logger.Info("LMSubs: transcribed {Item} ({Chunks} chunks)", session.ItemName, session.ChunkCount);
            FinishSession(session, "done");
        }
        catch (OperationCanceledException) when (!session.Cts.IsCancellationRequested)
        {
            // A request timeout is not a user cancellation: say so, so the UI
            // does not report "Generation cancelled" for a stalled provider.
            _logger.Error(null, "LMSubs: ASR timed out for {Item}", session.ItemName);
            session.Error = $"ASR request timed out after {config.RequestTimeoutSeconds}s";
            FinishSession(session, "error");
        }
        catch (OperationCanceledException)
        {
            FinishSession(session, "cancelled");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "LMSubs: ASR failed for {Item}", session.ItemName);
            session.Error = ex.Message;
            FinishSession(session, "error");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { /* best effort */ }
            _asrGate.Release();
        }

        static string fmt(double s) => TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss");
    }

    // Split the media into ASR windows that respect speech boundaries. A probe
    // pass over the whole audio yields speech runs; consecutive runs are packed
    // up to `maxSeconds` so no window straddles a long pause, and a window is
    // cut early when the next run would make it too long.
    private async Task<List<(double Start, double Length)>> PlanWindowsAsync(
        string path, double duration, int maxSeconds, string tempDir, PluginConfiguration config, CancellationToken ct)
    {
        var fallback = new List<(double, double)>();
        for (var t = 0.0; t < duration; t += maxSeconds)
        {
            fallback.Add((t, Math.Min(maxSeconds, duration - t)));
        }

        try
        {
            // Probe at low bitrate: only the loudness envelope matters here.
            var probeAudio = Path.Combine(tempDir, "probe.mp3");
            await _extractor.ExtractAsync(path, null, 0, duration, probeAudio, config, ct).ConfigureAwait(false);
            var envelope = await _extractor.AnalyzeEnvelopeAsync(probeAudio, config, ct).ConfigureAwait(false);
            try { File.Delete(probeAudio); } catch { /* best effort */ }

            var runs = AudioExtractor.AdaptiveSpeechRanges(envelope);
            if (runs.Count == 0)
            {
                return fallback;
            }

            var windows = new List<(double, double)>();
            var start = Math.Max(0, runs[0].Start);
            var end = start;
            foreach (var (a, b) in runs)
            {
                if (a >= duration)
                {
                    break;
                }

                // Adding this run would overflow the window: cut before it, at the
                // preceding pause, so the boundary is real silence.
                if (a - start >= maxSeconds)
                {
                    windows.Add((start, Math.Max(1.0, end - start)));
                    start = a;
                    end = Math.Min(b, duration);
                    continue;
                }

                end = Math.Min(b, duration);
            }

            if (end > start)
            {
                windows.Add((start, Math.Max(1.0, end - start)));
            }

            // Guard against a pathological plan (e.g. silence-only audio).
            var covered = windows.Sum(w => w.Item2);
            if (windows.Count == 0 || covered < 0.05 * duration)
            {
                return fallback;
            }

            return windows;
        }
        catch
        {
            return fallback;
        }
    }

    private static void FinishSession(AsrSession session, string status)
    {
        session.Status = status;
        if (status == "done")
        {
            session.Progress = 1;
            session.Stage = "Done";
        }

        session.Completion.TrySetResult();
        session.NotifyFinished();
    }

    private async Task RunJobAsync(GenerationJob job, AsrSession session)
    {
        var config = Config;
        var context = new List<(string Src, string Dst)>();
        var ctxMax = Math.Clamp(config.ContextPairs, 0, 30);
        var finalCues = new List<SubtitleCue>();
        var translatedCount = 0;
        var consumedChunks = 0;

        try
        {
            var ct = job.Cts.Token;
            job.Status = "running";

            // Resume from the last persisted batch: cues are saved after every
            // batch, so a retry after a timeout must not re-translate (and
            // re-pay for) the prefix that already succeeded.
            if (job.Translate && TryResume(job, context, ctxMax, out var resumed))
            {
                finalCues = resumed;
                translatedCount = resumed.Count;
                job.TranslateProgress = 0;
                _logger.Info("LMSubs: resuming {Item} ({Lang}) from line {From}", job.ItemName, job.TargetLanguage, translatedCount + 1);
            }

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                List<SubtitleCue> snapshot;
                int chunksDone;
                int chunkCount;
                int fullyTranslatedChunks;
                lock (session.Cues)
                {
                    snapshot = session.Cues.ToList();
                    chunksDone = session.ChunksDone;
                    chunkCount = Math.Max(1, session.ChunkCount);
                    fullyTranslatedChunks = session.ChunkEndCounts.Count(end => end <= translatedCount);
                }

                var finished = session.Status is "done" or "error" or "cancelled";
                var baseP = (double)fullyTranslatedChunks / chunkCount;

                // Nothing new to do: wait for the next chunk instead of busy-looping.
                var hasWork = job.Translate
                    ? snapshot.Count > translatedCount
                    : consumedChunks < chunksDone;
                if (!hasWork && !finished)
                {
                    await WaitForChunkAsync(session, chunksDone, ct).ConfigureAwait(false);
                    continue;
                }

                if (job.Translate && snapshot.Count > translatedCount)
                {
                    var pending = snapshot.Skip(translatedCount).ToList();
                    job.Stage = $"Translating lines {translatedCount + 1}–{snapshot.Count}";
                    _logger.Debug("LMSubs: translate {Item} ({Lang}/{Mode}): lines {From}-{To}", job.ItemName, job.TargetLanguage, job.Mode, translatedCount + 1, snapshot.Count);

                    // Interpolate between the last fully translated chunk and ASR's position.
                    var span = (double)chunksDone / chunkCount - baseP;
                    // Checkpoint after every batch, not every ASR chunk: a
                    // timeout halfway through a long chunk must not throw away
                    // the lines that were already paid for.
                    var startCount = translatedCount;
                    var done = await TranslateCuesAsync(pending, job.TargetLanguage, context, ctxMax, ct,
                        fraction =>
                        {
                            job.AsrProgress = session.Progress;
                            job.TranslateProgress = Math.Min(1, baseP + Math.Max(0, span) * fraction);
                        }, bilingual: true,
                        onBatchTranslated: (batchCues, total) =>
                        {
                            finalCues.AddRange(batchCues);
                            translatedCount = startCount + total;
                            SaveQuietly(job, finalCues);
                        }).ConfigureAwait(false);
                    if (translatedCount < startCount + done.Count)
                    {
                        finalCues.AddRange(done.Skip(translatedCount - startCount));
                        translatedCount = startCount + done.Count;
                        SaveQuietly(job, finalCues);
                    }
                }

                consumedChunks = chunksDone;

                job.AsrProgress = session.Progress;
                if (job.Translate)
                {
                    lock (session.Cues)
                    {
                        fullyTranslatedChunks = session.ChunkEndCounts.Count(end => end <= translatedCount);
                    }

                    job.TranslateProgress = Math.Max(job.TranslateProgress, (double)fullyTranslatedChunks / chunkCount);
                    job.Progress = job.TranslateProgress;
                }
                else
                {
                    job.TranslateProgress = session.Progress;
                    job.Progress = session.Progress;
                }

                if (finished)
                {
                    break;
                }

                await WaitForChunkAsync(session, chunksDone, ct).ConfigureAwait(false);
            }

            if (session.Status != "done")
            {
                job.Error = session.Error ?? $"ASR {session.Status}";
                Finish(job, session.Status == "cancelled" ? "cancelled" : "error");
                return;
            }

            if (!job.Translate)
            {
                finalCues = session.SnapshotCues();
            }

            _store.RenderKeyed(job.ItemId, job.CacheKey, finalCues);
            _logger.Info("LMSubs: generated {Count} cues for {Item} ({Lang}/{Mode})",
                finalCues.Count, job.ItemName, job.TargetLanguage, job.Mode);
            Finish(job, "done");
        }
        catch (OperationCanceledException) when (!job.Cts.IsCancellationRequested)
        {
            _logger.Error(null, "LMSubs: translation timed out for {Item} ({Lang}) after {Seconds}s",
                job.ItemName, job.TargetLanguage, config.RequestTimeoutSeconds);
            job.Error = $"Translate request timed out after {config.RequestTimeoutSeconds}s (completed lines are cached)";
            Finish(job, "error");
        }
        catch (OperationCanceledException)
        {
            Finish(job, "cancelled");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "LMSubs: translation failed for {Item} ({Lang})", job.ItemName, job.TargetLanguage);
            job.Error = ex.Message;
            Finish(job, "error");
        }
    }

    // Load the persisted prefix of a previous run and rebuild a short context
    // window from it. Returns false when the cache does not line up with the
    // current transcript (re-transcribed item), so we start from scratch.
    private bool TryResume(GenerationJob job, List<(string Src, string Dst)> context, int ctxMax, out List<SubtitleCue> cues)
    {
        cues = new List<SubtitleCue>();
        var saved = _store.LoadCues(job.ItemId, job.CacheKey);
        if (saved.Count == 0)
        {
            return false;
        }

        var source = _store.LoadSourceCues(job.ItemId);
        if (source.Count < saved.Count)
        {
            return false;
        }

        // Only trust a prefix whose timings still match the transcript.
        for (var i = 0; i < saved.Count; i++)
        {
            if (Math.Abs(source[i].Start - saved[i].Start) > 0.001 || Math.Abs(source[i].End - saved[i].End) > 0.001)
            {
                return false;
            }
        }

        // A cache written before the leak fix can contain JSON wrappers or
        // verbatim echoes. Rewind to the first bad line so only that tail is
        // re-translated instead of trusting the whole file.
        var firstBad = -1;
        for (var i = 0; i < saved.Count; i++)
        {
            var text = saved[i].Text;
            var nl = text.IndexOf('\n');
            var dst = nl >= 0 ? text[(nl + 1)..] : text;
            var src = nl >= 0 ? text[..nl] : source[i].Text;
            if (OpenAiClient.IsLeakedLine(dst, src))
            {
                firstBad = i;
                break;
            }
        }

        if (firstBad == 0)
        {
            return false;
        }

        if (firstBad > 0)
        {
            saved = saved.Take(firstBad).ToList();
            _logger.Info("LMSubs: cached translation of {Item} ({Lang}) has an untranslated line at {Line}, re-translating from there", job.ItemName, job.TargetLanguage, firstBad + 1);
        }

        cues = saved;

        // Rebuild context as (src, dst) pairs from the paired "src\ndst" cues.
        for (var i = saved.Count - 1; i >= 0 && context.Count < ctxMax; i--)
        {
            var text = saved[i].Text;
            var nl = text.IndexOf('\n');
            if (nl > 0 && nl < text.Length - 1)
            {
                context.Insert(0, (text[..nl], text[(nl + 1)..]));
            }
        }

        return true;
    }

    private static async Task WaitForChunkAsync(AsrSession session, int chunksDone, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChunk() => tcs.TrySetResult();
        session.ChunkReady += OnChunk;
        try
        {
            // Re-check after subscribing to avoid a lost wakeup.
            if (session.Status is "queued" or "running" && session.ChunksDone == chunksDone)
            {
                using var reg = ct.Register(() => tcs.TrySetResult());
                await Task.WhenAny(tcs.Task, session.Completion.Task).ConfigureAwait(false);
            }
        }
        finally
        {
            session.ChunkReady -= OnChunk;
        }

        ct.ThrowIfCancellationRequested();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // Cache writes are best effort: a full disk must not abort a translation
    // that is otherwise making progress.
    private void SaveQuietly(GenerationJob job, List<SubtitleCue> cues)
    {
        try
        {
            _store.SaveCues(job.ItemId, job.CacheKey, cues);
        }
        catch (Exception ex)
        {
            _logger.Warn("LMSubs: could not checkpoint {Item} ({Lang}): {Error}", job.ItemName, job.TargetLanguage, ex.Message);
        }
    }

    private static void Finish(GenerationJob job, string status)
    {
        job.Status = status;
        job.FinishedUtc = DateTime.UtcNow;
        if (status == "done")
        {
            job.Progress = 1;
            job.TranslateProgress = 1;
            job.AsrProgress = 1;
            job.Stage = "Done";
        }

        job.Completion.TrySetResult();
    }

    // Rough token estimate: CJK ~1 token/char, everything else ~1 token/4 chars.
    internal static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var cjk = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80 && ch <= 0xFAFF)
            {
                cjk++;
            }
        }

        return cjk + (text.Length - cjk + 3) / 4;
    }

    private async Task<List<SubtitleCue>> TranslateCuesAsync(
        List<SubtitleCue> cues, string targetLanguage,
        List<(string Src, string Dst)> context, int ctxMax, CancellationToken ct,
        Action<double>? onBatch = null, bool bilingual = false,
        Action<List<SubtitleCue>, int>? onBatchTranslated = null)
    {
        var config = Config;
        var batchSize = Math.Clamp(config.TranslateBatchSize, 1, 100);
        var budget = Math.Max(0, config.ContextSize);
        var output = new List<SubtitleCue>(cues.Count);
        var offset = 0;

        while (offset < cues.Count)
        {
            ct.ThrowIfCancellationRequested();

            // Pack the batch under both the line cap and the estimated token budget.
            var fixedTokens = 400 + context.Sum(p => EstimateTokens(p.Src) + EstimateTokens(p.Dst));
            var count = 0;
            var batchTokens = 0;
            while (count < batchSize && offset + count < cues.Count)
            {
                var t = EstimateTokens(cues[offset + count].Text) + 8;
                if (budget > 0 && count > 0 && fixedTokens + batchTokens + t > budget)
                {
                    break;
                }

                batchTokens += t;
                count++;
            }

            var batch = cues.Skip(offset).Take(count).ToList();
            var texts = batch.Select(c => c.Text).ToList();
            var translations = await TranslateWithSplitAsync(texts, context, targetLanguage, config, ct).ConfigureAwait(false);
            offset += count;
            _logger.Debug("LMSubs: translate batch {From}-{To}/{Total} ({Lang}) ok, ~{Tokens} tokens", offset - count + 1, offset, cues.Count, targetLanguage, fixedTokens + batchTokens);
            onBatch?.Invoke((double)offset / cues.Count);

            var justTranslated = new List<SubtitleCue>(batch.Count);
            for (var i = 0; i < batch.Count; i++)
            {
                var src = batch[i].Text;
                var dst = i < translations.Count ? translations[i] : src;

                // Never store a wrapper or a verbatim echo: it would be rendered
                // into the subtitle and would poison the context window.
                if (OpenAiClient.IsLeakedLine(dst, src))
                {
                    _logger.Warn("LMSubs: line {Line} came back untranslated, keeping the source: {Text}", offset - count + i + 1, Truncate(src, 60));
                    dst = src;
                }

                var text = bilingual ? src + "\n" + dst : dst;
                var cue = batch[i] with { Text = text };
                output.Add(cue);
                justTranslated.Add(cue);

                if (ctxMax > 0 && !string.IsNullOrWhiteSpace(dst) && dst != src &&
                    !OpenAiClient.IsLeakedLine(dst, src))
                {
                    context.Add((src, dst));
                    if (context.Count > ctxMax)
                    {
                        context.RemoveAt(0);
                    }
                }
            }

            onBatchTranslated?.Invoke(justTranslated, output.Count);

            // Keep the context itself inside the budget for the next request.
            if (budget > 0)
            {
                while (context.Count > 1 &&
                       400 + context.Sum(p => EstimateTokens(p.Src) + EstimateTokens(p.Dst)) > budget / 2)
                {
                    context.RemoveAt(0);
                }
            }
        }

        return output;
    }

    // Halve the batch and retry on provider-side rejections that a smaller
    // request may survive: context overflow, and content moderation (one
    // offending line poisons the whole batch). A single line that still
    // fails keeps its source text instead of killing the job.
    private async Task<List<string>> TranslateWithSplitAsync(
        List<string> texts,
        List<(string Src, string Dst)> context,
        string targetLanguage,
        PluginConfiguration config,
        CancellationToken ct)
    {
        try
        {
            return await _openAi.TranslateBatchAsync(texts, context, targetLanguage, config, ct).ConfigureAwait(false);
        }
        catch (TokenLimitException ex) when (texts.Count > 1)
        {
            _logger.Warn("LMSubs: batch of {Count} lines exceeded the model context, splitting: {Error}", texts.Count, ex.Message);
            return await SplitAndRetryAsync(texts, context, targetLanguage, config, ct).ConfigureAwait(false);
        }
        catch (TokenLimitException)
        {
            // A single line still overflows (huge cue or context): drop context and retry once.
            _logger.Warn("LMSubs: single line exceeded the model context, retrying without context");
            return await _openAi.TranslateBatchAsync(texts, Array.Empty<(string Src, string Dst)>(), targetLanguage, config, ct).ConfigureAwait(false);
        }
        catch (ContentFilteredException ex) when (texts.Count > 1)
        {
            _logger.Warn("LMSubs: batch of {Count} lines was rejected by the provider's content filter, splitting: {Error}", texts.Count, ex.Message);
            return await SplitAndRetryAsync(texts, context, targetLanguage, config, ct).ConfigureAwait(false);
        }
        catch (ContentFilteredException ex)
        {
            // Unavoidable: keep the line readable by falling back to the source.
            _logger.Warn("LMSubs: line rejected by the provider's content filter, keeping the source text: {Error}", ex.Message);
            return texts.ToList();
        }
    }

    private async Task<List<string>> SplitAndRetryAsync(
        List<string> texts,
        List<(string Src, string Dst)> context,
        string targetLanguage,
        PluginConfiguration config,
        CancellationToken ct)
    {
        var mid = texts.Count / 2;
        var left = await TranslateWithSplitAsync(texts.Take(mid).ToList(), context, targetLanguage, config, ct).ConfigureAwait(false);
        var right = await TranslateWithSplitAsync(texts.Skip(mid).ToList(), context, targetLanguage, config, ct).ConfigureAwait(false);
        return left.Concat(right).ToList();
    }

    public async Task<string> TranslateCachedAsync(Guid itemId, string? targetLanguage, CancellationToken ct)
    {
        var config = Config;
        var lang = NormalizeTargetLanguage(targetLanguage);
        var cues = _store.LoadSourceCues(itemId);
        if (cues.Count == 0)
        {
            throw new FileNotFoundException("No source subtitles cached for this item");
        }

        var context = new List<(string Src, string Dst)>();
        var translated = await TranslateCuesAsync(cues, lang, context, Math.Clamp(config.ContextPairs, 0, 30), ct).ConfigureAwait(false);
        _store.SaveCues(itemId, lang, translated);
        _store.Render(itemId, translated: true, lang, translated);
        return SubtitleText.ToSrt(translated);
    }
}