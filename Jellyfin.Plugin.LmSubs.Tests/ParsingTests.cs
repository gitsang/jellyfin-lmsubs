using Jellyfin.Plugin.LmSubs.Providers;
using Jellyfin.Plugin.LmSubs.Services;
using Xunit;

namespace Jellyfin.Plugin.LmSubs.Tests;

public class ParsingTests
{
    [Fact]
    public void Endpoint_NormalBaseUrl()
    {
        Assert.Equal("https://api.openai.com/v1/audio/transcriptions",
            OpenAiClient.BuildEndpoint("https://api.openai.com/v1", "/audio/transcriptions"));
        Assert.Equal("https://api.openai.com/v1/chat/completions",
            OpenAiClient.BuildEndpoint("https://api.openai.com/v1/", "/chat/completions"));
    }

    [Fact]
    public void Endpoint_FullEndpointPassthrough()
    {
        Assert.Equal("https://x.example/v1/chat/completions",
            OpenAiClient.BuildEndpoint("https://x.example/v1/chat/completions", "/chat/completions"));
    }

    [Fact]
    public void Transcription_VerboseJsonSegments()
    {
        var body = """
        {"task":"transcribe","language":"en","duration":10.0,
         "text":"Hello world. Second line.",
         "segments":[{"start":0.0,"end":4.5,"text":" Hello world."},
                     {"start":4.5,"end":9.8,"text":" Second line."}]}
        """;
        var segs = OpenAiClient.ParseTranscription(body, 600, 10);
        Assert.Equal(2, segs.Count);
        Assert.Equal(600, segs[0].StartSeconds);
        Assert.Equal(604.5, segs[0].EndSeconds);
        Assert.Equal("Hello world.", segs[0].Text);
        Assert.Equal(609.8, segs[1].EndSeconds);
    }

    [Fact]
    public void Transcription_PlainJsonFallback()
    {
        var segs = OpenAiClient.ParseTranscription("{\"text\":\"hello world\"}", 30, 30);
        Assert.Single(segs);
        Assert.Equal(30, segs[0].StartSeconds);
        Assert.Equal(60, segs[0].EndSeconds);
        Assert.Equal("hello world", segs[0].Text);
    }

    [Fact]
    public void Transcription_PlainTextFallback()
    {
        var segs = OpenAiClient.ParseTranscription("just text", 0, 12);
        Assert.Single(segs);
        Assert.Equal("just text", segs[0].Text);
    }

    [Fact]
    public void NumberedJson_ParsesAligned()
    {
        var r = OpenAiClient.TryParseNumberedJson("{\"1\":\"hello\",\"2\":\"world\"}", 2);
        Assert.NotNull(r);
        Assert.Equal(new[] { "hello", "world" }, r);
    }

    [Fact]
    public void NumberedJson_StripsCodeFence()
    {
        var r = OpenAiClient.TryParseNumberedJson("```json\n{\"1\":\"a\"}\n```", 1);
        Assert.NotNull(r);
        Assert.Equal("a", r![0]);
    }

    [Fact]
    public void NumberedJson_MissingKeyFails()
    {
        Assert.Null(OpenAiClient.TryParseNumberedJson("{\"1\":\"a\"}", 2));
    }

    [Fact]
    public void NumberedLines_Parses()
    {
        var r = OpenAiClient.ParseNumberedLines("1. hello\n2. world\n3、ok", 3);
        Assert.NotNull(r);
        Assert.Equal(new[] { "hello", "world", "ok" }, r);
    }

    [Fact]
    public void NumberedLines_StrictRejectsJsonWrapper()
    {
        // A JSON answer must not be scrabbled into a fake translation.
        Assert.Null(OpenAiClient.ParseNumberedLines("{\"1\":\"你好。\",\"2\":\"好的。\"}", 2, strict: true));
        Assert.Null(OpenAiClient.ParseNumberedLines("1. 你好。", 2, strict: true));
        Assert.Equal(new[] { "你好。", "好的。" }, OpenAiClient.ParseNumberedLines("1. 你好。\n2. 好的。", 2, strict: true));
    }

    [Fact]
    public void LeakDetection_FlagsEchoAndJson()
    {
        Assert.True(OpenAiClient.IsLeakedLine("{\"1\":\" MUSIC잘様で.かいつ。\"}", "🎼잘様で.かいつ。"));
        Assert.True(OpenAiClient.IsLeakedLine("うん。", "うん。"));          // echo of Japanese
        Assert.False(OpenAiClient.IsLeakedLine("嗯。", "嗯。"));             // source already Chinese
        Assert.False(OpenAiClient.IsLeakedLine("好的。", "はい。"));
        Assert.True(OpenAiClient.IsLeakedLine("", "はい。"));
    }

    [Fact]
    public void CleanSingle_UnwrapsJsonAndNumbering()
    {
        Assert.Equal("我也快到了。", OpenAiClient.CleanSingle("{\"1\":\"我也快到了。\"}", "🎼私も近刻ですよ。"));
        Assert.Equal("我也快到了。", OpenAiClient.CleanSingle("\"我也快到了。\"", "🎼私も近刻ですよ。"));
        Assert.Equal("我也快到了。", OpenAiClient.CleanSingle("1. 我也快到了。", "🎼私も近刻ですよ。"));
        // Unrecoverable echo falls back to the source text.
        Assert.Equal("🎼私も近刻ですよ。", OpenAiClient.CleanSingle("🎼私も近刻ですよ。", "🎼私も近刻ですよ。"));
    }

    [Fact]
    public void Srt_RoundTrip()
    {
        var cues = new List<SubtitleCue>
        {
            new(0, 2.5, "Hello\nBonjour"),
            new(65.25, 70, "Second line")
        };
        var srt = SubtitleText.ToSrt(cues);
        Assert.Contains("00:00:00,000 --> 00:00:02,500", srt);
        Assert.Contains("00:01:05,250 --> 00:01:10,000", srt);
        var parsed = SubtitleText.ParseSrt(srt);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Hello\nBonjour", parsed[0].Text);
        Assert.Equal(65.25, parsed[1].Start, 3);
    }

    [Fact]
    public void Vtt_Format()
    {
        var vtt = SubtitleText.ToVtt(new[] { new SubtitleCue(1.5, 3, "hi") });
        Assert.StartsWith("WEBVTT", vtt);
        Assert.Contains("00:00:01.500 --> 00:00:03.000", vtt);
    }

    [Fact]
    public void Normalize_SplitsLongNoSpaceSegment()
    {
        var longText = string.Join(string.Empty, Enumerable.Repeat("word ", 60)).Trim();
        var segs = new[] { new AsrSegment(0, 40, longText) };
        var cues = SubtitleText.Normalize(segs);
        Assert.True(cues.Count >= 3);
        Assert.All(cues, c => Assert.True(c.Text.Length <= 80));
        Assert.True(cues[^1].End <= 40.001);
        for (var i = 1; i < cues.Count; i++)
        {
            Assert.True(cues[i].Start >= cues[i - 1].End - 0.001);
        }
    }

    [Fact]
    public void Normalize_SplitsEnglishOnWords()
    {
        var text = string.Join(" ", Enumerable.Repeat("word", 40));
        var cues = SubtitleText.Normalize(new[] { new AsrSegment(10, 30, text) });
        Assert.True(cues.Count > 1);
        Assert.All(cues, c => Assert.DoesNotContain("wor ", c.Text + " "));
    }

    [Fact]
    public void TargetLanguage_IsoCodesMapped()
    {
        Assert.Equal("Chinese (Simplified)", SubtitleService.NormalizeTargetLanguage("chi"));
        Assert.Equal("Chinese (Simplified)", SubtitleService.NormalizeTargetLanguage("zh"));
        Assert.Equal("Chinese (Traditional)", SubtitleService.NormalizeTargetLanguage("zh-tw"));
        Assert.Equal("English", SubtitleService.NormalizeTargetLanguage("eng"));
        Assert.Equal("Japanese", SubtitleService.NormalizeTargetLanguage("ja"));
        Assert.Equal("Klingon", SubtitleService.NormalizeTargetLanguage("Klingon"));
        Assert.Equal("Chinese (Simplified)", SubtitleService.NormalizeTargetLanguage(null));
    }

    [Fact]
    public void SubtitleId_RoundTrips()
    {
        var id = Guid.NewGuid();
        var built = LmSubtitleProvider.BuildId(id, "chi", "translated");
        var (parsed, lang, mode) = LmSubtitleProvider.ParseId(built);
        Assert.Equal(id, parsed);
        Assert.Equal("chi", lang);
        Assert.Equal("translated", mode);

        var (_, lang2, mode2) = LmSubtitleProvider.ParseId(LmSubtitleProvider.BuildId(id, "eng", "source"));
        Assert.Equal("eng", lang2);
        Assert.Equal("source", mode2);

        var (_, _, mode3) = LmSubtitleProvider.ParseId(LmSubtitleProvider.BuildId(id, "chi", "bilingual"));
        Assert.Equal("bilingual", mode3);
        Assert.Equal("bi-chinese-simplified", LmSubtitleProvider.ModeCacheKey("bilingual", "chinese-simplified"));

        // Legacy bare-guid id still parses.
        var (parsed3, _, _) = LmSubtitleProvider.ParseId(id.ToString("N"));
        Assert.Equal(id, parsed3);
        Assert.Equal(Guid.Empty, LmSubtitleProvider.ParseId("garbage").ItemId);
    }

    [Fact]
    public void AsrSession_SharedProgressAndChunkBoundaries()
    {
        var session = new AsrSession { ItemId = Guid.NewGuid(), ChunkCount = 3 };
        var notified = 0;
        session.ChunkReady += () => notified++;

        session.AppendChunk(new List<SubtitleCue> { new(0, 1, "a"), new(1, 2, "b") });
        session.AppendChunk(new List<SubtitleCue> { new(2, 3, "c") });

        Assert.Equal(2, session.ChunksDone);
        Assert.Equal(2.0 / 3, session.Progress, 3);
        Assert.Equal(new[] { 2, 3 }, session.ChunkEndCounts);
        Assert.Equal(2, notified);
        Assert.Equal(3, session.SnapshotCues().Count);

        // A consumer that translated 2 cues has fully covered chunk 1 only.
        Assert.Equal(1, session.ChunkEndCounts.Count(end => end <= 2));
        Assert.Equal(2, session.ChunkEndCounts.Count(end => end <= 3));
    }

    [Fact]
    public void EstimateTokens_CjkAndLatin()
    {
        Assert.Equal(12, SubtitleService.EstimateTokens("你好世界测试字幕一二三四"));
        Assert.Equal(3, SubtitleService.EstimateTokens("hello world!")); // 12 chars -> 3
        Assert.Equal(0, SubtitleService.EstimateTokens(""));
        Assert.Equal(0, SubtitleService.EstimateTokens(null));
        // Mixed: 2 CJK + 6 latin -> 2 + 2
        Assert.Equal(4, SubtitleService.EstimateTokens("你好 abcde")); // 2 CJK + 6 other -> 2 + (6+3)/4
    }

    [Fact]
    public void SplitSentences_CjkEnders()
    {
        var parts = SubtitleText.SplitSentences("你好吗？我很好。今天天气不错！走吧…");
        Assert.Equal(new[] { "你好吗？", "我很好。", "今天天气不错！", "走吧…" }, parts);
    }

    [Fact]
    public void SplitSentences_LatinDotRules()
    {
        var parts = SubtitleText.SplitSentences("Hello there. How are you? I'm fine! See Dr. Smith at 3.5 pm.");
        Assert.Equal(new[] { "Hello there.", "How are you?", "I'm fine!", "See Dr. Smith at 3.5 pm." }, parts);
    }

    [Fact]
    public void Normalize_KeepsSentencesWhole()
    {
        // 3 sentences, total > 80 chars: each cue must be exactly one sentence.
        var s1 = new string('一', 30) + "。";
        var s2 = new string('二', 30) + "？";
        var s3 = new string('三', 30) + "！";
        var cues = SubtitleText.Normalize(new[] { new AsrSegment(0, 30, s1 + s2 + s3) });
        Assert.Equal(3, cues.Count);
        Assert.Equal(s1, cues[0].Text);
        Assert.Equal(s2, cues[1].Text);
        Assert.Equal(s3, cues[2].Text);
        // Proportional start times survive; ends are pulled in to a plausible
        // reading duration (30 CJK chars ~ 5.6s) instead of filling the whole slot.
        Assert.Equal(0, cues[0].Start, 1);
        Assert.Equal(10, cues[1].Start, 1);
        Assert.Equal(20, cues[2].Start, 1);
        Assert.True(cues[0].End < 10);
        Assert.True(cues[1].End < 20);
    }

    [Fact]
    public void Normalize_LongSentenceSplitsAtClause()
    {
        var clauseA = new string('甲', 45);
        var clauseB = new string('乙', 45);
        var cues = SubtitleText.Normalize(new[] { new AsrSegment(0, 20, clauseA + "，" + clauseB + "。") });
        Assert.Equal(2, cues.Count);
        Assert.EndsWith("，", cues[0].Text);
        Assert.EndsWith("。", cues[1].Text);
        Assert.DoesNotContain("乙", cues[0].Text);
    }

    [Fact]
    public void Normalize_ShortSentenceLongSpanStaysOneCue()
    {
        // Timestamp-less provider: one short sentence spread over a 600s chunk.
        var cues = SubtitleText.Normalize(new[] { new AsrSegment(0, 600, "你好。") });
        Assert.Single(cues);
        Assert.Equal("你好。", cues[0].Text);
    }

    [Fact]
    public void ParseSpeechRanges_InvertsSilences()
    {
        var stderr = """
            [silencedetect @ 0x1] silence_start: 10
            [silencedetect @ 0x1] silence_end: 15 | silence_duration: 5
            [silencedetect @ 0x1] silence_start: 40.5
            [silencedetect @ 0x1] silence_end: 42.25 | silence_duration: 1.75
            """;
        var ranges = AudioExtractor.ParseSpeechRanges(stderr, 60);
        Assert.Equal(new (double, double)[] { (0, 10), (15, 40.5), (42.25, 60) }, ranges);
    }

    [Fact]
    public void ParseSpeechRanges_TrailingSilence()
    {
        var stderr = "[silencedetect @ 0x1] silence_start: 50\n";
        var ranges = AudioExtractor.ParseSpeechRanges(stderr, 60);
        Assert.Equal(new (double, double)[] { (0, 50) }, ranges);
    }

    [Fact]
    public void ParseSpeechRanges_AllSilent()
    {
        var stderr = "[silencedetect @ 0x1] silence_start: 0\n";
        Assert.Empty(AudioExtractor.ParseSpeechRanges(stderr, 60));
    }

    [Fact]
    public void SpeechToReal_SkipsGaps()
    {
        var ranges = new (double Start, double End)[] { (0, 10), (20, 30) };
        Assert.Equal(5, SubtitleText.SpeechToReal(ranges, 5), 3);
        Assert.Equal(10, SubtitleText.SpeechToReal(ranges, 10), 3); // boundary belongs to the ending range
        Assert.Equal(25, SubtitleText.SpeechToReal(ranges, 15), 3);
        Assert.Equal(30, SubtitleText.SpeechToReal(ranges, 25), 3); // past end clamps
    }

    [Fact]
    public void Normalize_SpeechRanges_SkipsIntroSilence()
    {
        // 60s chunk, first 30s silent (intro music below noise floor would be speech,
        // but pure silence here): two equal sentences must live in [30,60], not [0,60].
        var s1 = new string('一', 20) + "。";
        var s2 = new string('二', 20) + "！";
        var ranges = new (double Start, double End)[] { (30, 60) };
        var cues = SubtitleText.Normalize(new[] { new AsrSegment(0, 60, s1 + s2) }, speechRanges: ranges);
        Assert.Equal(2, cues.Count);
        Assert.Equal(30, cues[0].Start, 1);
        Assert.True(cues[0].End <= 46);
        // Starts may move forward onto a burst, never backward past the pause.
        Assert.True(cues[1].Start >= 44);
        Assert.True(cues[1].Start <= 60);
        Assert.True(cues[1].End <= 60);
    }

    [Fact]
    public void Normalize_SpeechRanges_SnapsToPause()
    {
        // Sentence boundary lands 1s before a real pause edge -> snapped onto it.
        var s1 = new string('一', 21) + "。"; // 22 chars
        var s2 = new string('二', 20) + "。"; // 21 chars
        var ranges = new (double Start, double End)[] { (0, 11), (12, 22) };
        var cues = SubtitleText.Normalize(new[] { new AsrSegment(0, 22, s1 + s2) }, speechRanges: ranges);
        Assert.Equal(2, cues.Count);
        // Proportional boundary ~10.7 on the speech timeline, snapped to the pause at 11.
        // The second cue is snapped forward onto its own burst (which starts at
        // 12) instead of sitting in the pause, and ends are cut to a reading
        // time estimate so the line does not linger.
        Assert.Equal(12, cues[1].Start, 1);
        Assert.True(cues[0].End <= 11.5);
        Assert.True(cues[1].End < 22);
    }

    [Fact]
    public void Normalize_EmptyRangesFallsBack()
    {
        var cues = SubtitleText.Normalize(
            new[] { new AsrSegment(0, 60, new string('字', 30) + "。" + new string('词', 30) + "。") },
            speechRanges: new (double, double)[0]);
        Assert.Equal(2, cues.Count);
        Assert.Equal(0, cues[0].Start, 1);
        Assert.Equal(30, cues[1].Start, 1);
    }

    [Fact]
    public void TranslationOnly_StripsSourceLine()
    {
        var paired = new SubtitleCue(0, 2, "Hello there.\n你好。");
        Assert.Equal("你好。", LmSubtitleProvider.TranslationOnly(paired).Text);
        var single = new SubtitleCue(0, 2, "已是纯译文");
        Assert.Equal("已是纯译文", LmSubtitleProvider.TranslationOnly(single).Text);
        var multiline = new SubtitleCue(0, 2, "src line\ndst line 1\ndst line 2");
        Assert.Equal("dst line 1\ndst line 2", LmSubtitleProvider.TranslationOnly(multiline).Text);
    }

    [Fact]
    public void Provider_StatusClassification()
    {
        // Retried with backoff: rate limits and server hiccups.
        Assert.True(OpenAiClient.IsTransientStatus(429));
        Assert.True(OpenAiClient.IsTransientStatus(500));
        Assert.True(OpenAiClient.IsTransientStatus(503));
        // Not retried: a bad request stays bad, moderation is handled separately.
        Assert.False(OpenAiClient.IsTransientStatus(400));
        Assert.False(OpenAiClient.IsTransientStatus(401));
        Assert.False(OpenAiClient.IsTransientStatus(451));
    }

    [Fact]
    public void Provider_ContextOverflowDetection()
    {
        // The exact body SiliconFlow returns when the prompt is too long.
        Assert.True(OpenAiClient.LooksLikeContextOverflow(
            "{\"code\":20015,\"message\":\"number of input tokens (34737) has exceeded max_seq_len (32768) limit.\"}"));
        Assert.True(OpenAiClient.LooksLikeContextOverflow("This model's maximum context length is 8192 tokens"));
        Assert.False(OpenAiClient.LooksLikeContextOverflow("invalid api key"));
    }

    [Fact]
    public void Provider_ContentFilterDetection()
    {
        // 451 with this wording used to kill the whole job.
        Assert.True(OpenAiClient.LooksLikeContentFilter(
            "{\"code\":20021,\"message\":\"It appears to contain prohibited or sensitive content. Please adjust your input and try again.\"}"));
        Assert.True(OpenAiClient.LooksLikeContentFilter("blocked by the content management policy"));
        Assert.False(OpenAiClient.LooksLikeContentFilter("number of input tokens exceeded max_seq_len"));
    }

    [Fact]
    public void Resume_ContextRebuiltFromPairedCues()
    {
        // Paired cues are "src\\ndst"; the resume path turns the tail back into
        // context pairs so translation continues with the same terminology.
        var tail = new[]
        {
            new SubtitleCue(0, 1, "おはよう。\n早上好。"),
            new SubtitleCue(1, 2, "はい。\n好的。"),
            new SubtitleCue(2, 3, "まだ訳せていない。")
        };

        var context = new List<(string Src, string Dst)>();
        for (var i = tail.Length - 1; i >= 0 && context.Count < 8; i--)
        {
            var nl = tail[i].Text.IndexOf('\n');
            if (nl > 0 && nl < tail[i].Text.Length - 1)
            {
                context.Insert(0, (tail[i].Text[..nl], tail[i].Text[(nl + 1)..]));
            }
        }

        Assert.Equal(2, context.Count);
        Assert.Equal(("おはよう。", "早上好。"), context[0]);
        Assert.Equal(("はい。", "好的。"), context[1]);
    }

    [Fact]
    public void Normalize_CapsCueEndShortOfNextCue()
    {
        // ASR segment that swallowed a 40s pause: the cue must not stay on screen
        // through it. The end is pulled in to a reading-time estimate.
        var cues = SubtitleText.Normalize(
            new[] { new AsrSegment(30, 70, "ちょっと待ってください。"), new AsrSegment(70, 74, "はい。") });
        Assert.Equal(2, cues.Count);
        Assert.Equal(30, cues[0].Start, 1);
        var shown = cues[0].End - cues[0].Start;
        Assert.True(shown < 5, $"cue stays {shown:0.0}s on screen for 12 chars of text");
        Assert.True(shown >= 0.8);
        Assert.Equal(70, cues[1].Start, 1);
    }

    [Fact]
    public void CapDurations_NeverCrossesNextCue()
    {
        var cues = new List<SubtitleCue>
        {
            new(0, 100, "这是一句很长的字幕文本内容用于测试"),
            new(100, 101, "下")
        };
        var capped = SubtitleText.CapDurations(cues, 60);
        Assert.True(capped[0].End < 100);
        Assert.Equal(0, capped[0].Start, 1);
    }

    [Fact]
    public void EstimateSeconds_CjkVersusLatin()
    {
        Assert.True(SubtitleText.EstimateSeconds("你好。") < 2);
        Assert.True(SubtitleText.EstimateSeconds(new string('字', 40)) > 5);
        Assert.True(SubtitleText.EstimateSeconds("hi") >= 0.8);
    }

    [Fact]
    public void Adaptive_Ranges_RejectsMusicBed()
    {
        // A music bed at -38 dB never drops below a fixed -35 dB floor, which used
        // to report one 30s "speech" run. The adaptive threshold lands between the
        // bed and the dialogue, so only the dialogue is speech.
        var env = new List<(double Time, double Rms)>();
        for (var i = 0; i < 300; i++)
        {
            var t = i * 0.1;
            double rms;
            if (t < 10) rms = -55;                                  // room tone
            else if (t < 20) rms = i % 3 == 0 ? -55 : -22;          // dialogue
            else if (t < 50) rms = -38;                             // music bed only
            else rms = i % 3 == 0 ? -55 : -22;                      // dialogue
            env.Add((t, rms));
        }

        var ranges = AudioExtractor.AdaptiveSpeechRanges(env);
        Assert.NotEmpty(ranges);
        Assert.All(ranges, r => Assert.True(r.End - r.Start <= 10.5, $"run {r.Start}-{r.End} too long"));
        // Dialogue starts at 10s and resumes at 50s (the first run merges across
        // the bed because they are only 0.5 dB apart).
        Assert.Contains(ranges, r => r.Start >= 9.5 && r.Start <= 11);
        // The bed on its own is not speech.
        Assert.DoesNotContain(ranges, r => r.Start >= 21 && r.Start <= 48 && r.End - r.Start > 3);
    }

    [Fact]
    public void Adaptive_Ranges_SplitsRunWithInnerThreshold()
    {
        // Uniform loud block: must be re-split by its own statistics, not reported
        // as one minute-long "speech" stretch.
        var env = new List<(double Time, double Rms)>();
        for (var i = 0; i < 600; i++)
        {
            var t = i * 0.1;
            env.Add((t, -30 + 6 * Math.Sin(t)));   // never drops below -36
        }

        var ranges = AudioExtractor.AdaptiveSpeechRanges(env);
        Assert.NotEmpty(ranges);
        Assert.True(ranges.Max(r => r.End - r.Start) <= 12, "long uniform block was not re-split");
    }

    [Fact]
    public void ParseEnvelope_ReadsAstatsOutput()
    {
        var stdout = """
            frame:0    pts:0       pts_time:0
            lavfi.astats.Overall.RMS_level=-48.753290
            frame:1    pts:47      pts_time:0.0029375
            lavfi.astats.Overall.RMS_level=-40.000000
            frame:2    pts:94      pts_time:0.104
            lavfi.astats.Overall.RMS_level=-22.500000
            """;
        var env = AudioExtractor.ParseEnvelope(stdout);
        Assert.Equal(2, env.Count);
        Assert.Equal(0, env[0].Time, 1);
        Assert.Equal(-40, env[0].Rms, 1);       // max per 0.1s bucket
        Assert.Equal(-22.5, env[1].Rms, 1);
    }
}
