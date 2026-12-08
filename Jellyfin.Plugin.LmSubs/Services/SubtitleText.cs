using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.LmSubs.Services;

public record SubtitleCue(double Start, double End, string Text);

public static class SubtitleText
{
    public static string FormatTimestamp(double seconds, bool vtt)
    {
        if (seconds < 0)
        {
            seconds = 0;
        }

        var ts = TimeSpan.FromSeconds(seconds);
        var s = string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}{3}{4:000}",
            (int)ts.TotalHours, ts.Minutes, ts.Seconds, vtt ? '.' : ',', ts.Milliseconds);
        return s;
    }

    public static string ToSrt(IEnumerable<SubtitleCue> cues)
    {
        var sb = new StringBuilder();
        var i = 1;
        foreach (var c in cues)
        {
            sb.Append(i++.ToString(CultureInfo.InvariantCulture)).Append('\n')
              .Append(FormatTimestamp(c.Start, false)).Append(" --> ").Append(FormatTimestamp(c.End, false)).Append('\n')
              .Append(c.Text.Replace("\r\n", "\n")).Append("\n\n");
        }

        return sb.ToString();
    }

    public static string ToVtt(IEnumerable<SubtitleCue> cues)
    {
        var sb = new StringBuilder("WEBVTT\n\n");
        foreach (var c in cues)
        {
            sb.Append(FormatTimestamp(c.Start, true)).Append(" --> ").Append(FormatTimestamp(c.End, true)).Append('\n')
              .Append(c.Text.Replace("\r\n", "\n")).Append("\n\n");
        }

        return sb.ToString();
    }

    public static List<SubtitleCue> ParseSrt(string content)
    {
        var cues = new List<SubtitleCue>();
        var blocks = content.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var block in blocks)
        {
            var lines = block.Split('\n');
            var timeIdx = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (timeIdx < 0)
            {
                continue;
            }

            var parts = lines[timeIdx].Split("-->", StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !TryParseTimestamp(parts[0], out var start) ||
                !TryParseTimestamp(parts[1].Split(' ')[0], out var end))
            {
                continue;
            }

            var text = string.Join("\n", lines.Skip(timeIdx + 1)).Trim();
            if (text.Length > 0)
            {
                cues.Add(new SubtitleCue(start, end, text));
            }
        }

        return cues;
    }

    private static bool TryParseTimestamp(string s, out double seconds)
    {
        seconds = 0;
        s = s.Trim().Replace(',', '.');
        var parts = s.Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        double mult = 1;
        foreach (var p in parts.Reverse())
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                return false;
            }

            seconds += v * mult;
            mult *= 60;
        }

        return true;
    }

    // Whisper-style ASR returns one segment per stretch of speech, so a segment
    // followed by a long silence gets an enormous end time. Rendering that as a
    // cue pins the line on screen through the whole pause. Estimate how long the
    // text plausibly takes to say and cut the cue there; the silence between it
    // and the next cue then stays empty, which is what subtitles should do.
    internal static List<SubtitleCue> CapDurations(
        List<SubtitleCue> cues,
        double maxCueSeconds,
        IReadOnlyList<(double Start, double End)>? speechRanges = null)
    {
        var max = Math.Clamp(maxCueSeconds, 1, 60);
        var result = new List<SubtitleCue>(cues.Count);
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var start = cue.Start;
            var end = cue.End;
            var nextStart = i + 1 < cues.Count ? cues[i + 1].Start : double.MaxValue;

            // Never cross into the next cue.
            end = Math.Min(end, nextStart);

            // A cue must not run past the end of the speech that produced it.
            if (speechRanges != null && speechRanges.Count > 0 &&
                LastSpeechEndWithin(speechRanges, start, cue.End) is { } se &&
                se > start + 0.3 && se < end)
            {
                end = se;
            }

            // Allow up to 1.6x the natural reading time before cutting; an ASR
            // segment that swallowed a long silence is far past that.
            var limit = Math.Min(max, Math.Max(EstimateSeconds(cue.Text) * 1.6, 1.5));
            end = Math.Min(end, start + limit);

            // Pull the start onto the speech that produced the line. A cue must
            // not pop up during a pause, and clamping only the end left badly
            // anchored cues sitting in the wrong place, just shorter.
            if (speechRanges != null && speechRanges.Count > 0 && FirstSpeechStartWithin(speechRanges, start, end) is { } ss &&
                ss > start && ss - start < 3.0 && end - ss >= 0.3)
            {
                start = ss;
            }

            end = Math.Max(end, start + 0.3);
            if (nextStart != double.MaxValue)
            {
                end = Math.Min(end, Math.Max(nextStart, start + 0.3));
            }

            result.Add(cue with { Start = start, End = end });
        }

        return result;
    }

    // Start of the first speech range that overlaps [start, end].
    private static double? FirstSpeechStartWithin(IReadOnlyList<(double Start, double End)> ranges, double start, double end)
    {
        foreach (var r in ranges)
        {
            if (r.End <= start)
            {
                continue;
            }

            if (r.Start >= end)
            {
                break;
            }

            return Math.Max(r.Start, 0);
        }

        return null;
    }

    // End of the last speech range that starts before the cue's own end.
    private static double? LastSpeechEndWithin(IReadOnlyList<(double Start, double End)> ranges, double start, double end)
    {
        double? found = null;
        foreach (var r in ranges)
        {
            if (r.Start >= end)
            {
                break;
            }

            if (r.End > start + 0.3)
            {
                found = found is { } prev ? Math.Max(prev, r.End) : r.End;
            }
        }

        return found;
    }

    // Reading-time estimate: CJK ~5.5 chars/s, Latin ~14 chars/s (roughly 750
    // chars per minute), with a floor for very short interjections.
    internal static double EstimateSeconds(string text)
    {
        var cjk = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80 && ch <= 0xFAFF)
            {
                cjk++;
            }
        }

        var other = text.Length - cjk;
        var seconds = cjk / 5.5 + other / 14.0;
        return Math.Clamp(seconds, 0.8, 12.0);
    }

    private const string SentenceEnders = "。！？!?…";
    private const string ClauseBreaks = "，、；：,;:";

    public static List<SubtitleCue> Normalize(
        IEnumerable<AsrSegment> segments,
        double maxCharsPerCue = 80,
        double maxCueSeconds = 15,
        IReadOnlyList<(double Start, double End)>? speechRanges = null)
    {
        var timed = new List<(double Start, double End, string Text)>();
        foreach (var seg in segments.OrderBy(s => s.StartSeconds))
        {
            var text = seg.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var span = Math.Max(seg.EndSeconds - seg.StartSeconds, 0.5);

            // Sentence-first: never cut mid-sentence when punctuation tells us where
            // sentences end; time is apportioned by character count within the segment.
            var pieces = SplitSentences(text)
                .SelectMany(s => SplitText(s, (int)maxCharsPerCue))
                .ToList();

            var totalChars = pieces.Sum(p => p.Length);

            // Speech ranges (relative to the segment start) let us skip silences:
            // distribute characters over the speech timeline, then map back.
            var ranges = speechRanges != null
                ? speechRanges
                    .Select(r => (Start: Math.Max(0, r.Start - seg.StartSeconds), End: Math.Min(span, r.End - seg.StartSeconds)))
                    .Where(r => r.End > r.Start)
                    .OrderBy(r => r.Start)
                    .ToList()
                : null;
            var speechTotal = ranges?.Sum(r => r.End - r.Start) ?? 0;

            if (ranges != null && ranges.Count > 0 && speechTotal > 0.5)
            {
                // A sentence's time may span several speech ranges; a pause
                // between them must not be counted as speaking time.
                var charsDone = 0;
                foreach (var piece in pieces)
                {
                    var s0 = (double)charsDone / totalChars * speechTotal;
                    charsDone += piece.Length;
                    var s1 = (double)charsDone / totalChars * speechTotal;
                    var start = seg.StartSeconds + SpeechToReal(ranges, s0);
                    var end = seg.StartSeconds + SpeechToReal(ranges, s1);

                    // Snap near silence boundaries: sentence edges usually ARE pauses.
                    start = Snap(start - seg.StartSeconds, ranges, 1.5) + seg.StartSeconds;
                    end = Snap(end - seg.StartSeconds, ranges, 1.5) + seg.StartSeconds;

                    timed.Add((start, Math.Max(end, start + 0.3), piece));
                }
            }
            else
            {
                var t = seg.StartSeconds;
                foreach (var piece in pieces)
                {
                    var pieceSpan = Math.Max(span * piece.Length / Math.Max(totalChars, 1), 0.5);
                    var end = Math.Min(t + pieceSpan, seg.EndSeconds);
                    timed.Add((t, Math.Max(end, t + 0.3), piece));
                    t = end;
                }
            }
        }

        var cues = timed.Select(x => new SubtitleCue(x.Start, x.End, x.Text)).ToList();
        if (cues.Count == 0)
        {
            return cues;
        }

        // Keep cues monotonic after snapping.
        for (var i = 1; i < cues.Count; i++)
        {
            if (cues[i].Start < cues[i - 1].End)
            {
                var end = Math.Max(cues[i].End, cues[i - 1].End + 0.3);
                cues[i] = cues[i] with { Start = cues[i - 1].End, End = end };
            }
        }

        return CapDurations(cues, maxCueSeconds, speechRanges);
    }

    // Map a position on the concatenated speech timeline back to segment-relative time.
    internal static double SpeechToReal(IReadOnlyList<(double Start, double End)> ranges, double speechPos)
    {
        var acc = 0.0;
        foreach (var r in ranges)
        {
            var len = r.End - r.Start;
            if (speechPos <= acc + len)
            {
                return r.Start + (speechPos - acc);
            }

            acc += len;
        }

        return ranges[^1].End;
    }

    // Pull a timestamp to a nearby speech-range edge when within tolerance.
    internal static double Snap(double t, IReadOnlyList<(double Start, double End)> ranges, double tolerance)
    {
        double best = t, bestDist = tolerance;
        foreach (var r in ranges)
        {
            foreach (var edge in new[] { r.Start, r.End })
            {
                var d = Math.Abs(edge - t);
                if (d < bestDist)
                {
                    best = edge;
                    bestDist = d;
                }
            }
        }

        return best;
    }

    // Split after sentence-ending punctuation (。！？!?…), keeping the punctuation
    // attached. Latin '.' ends a sentence only when followed by space+capital/end,
    // so abbreviations and decimals survive.
    internal static List<string> SplitSentences(string text)
    {
        var sentences = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var isEnd = SentenceEnders.Contains(ch);
            if (!isEnd && ch == '.')
            {
                var next = i + 1;
                while (next < text.Length && text[next] == ' ')
                {
                    next++;
                }

                isEnd = next >= text.Length || char.IsUpper(text[next]);

                // Common abbreviations keep their dot even before a capital.
                if (isEnd)
                {
                    foreach (var abbr in new[] { "Dr", "Mr", "Mrs", "Ms", "Prof", "St", "vs", "etc", "e.g", "i.e" })
                    {
                        var at = i - abbr.Length;
                        if (at >= 0 && text.AsSpan(at, abbr.Length).Equals(abbr, StringComparison.Ordinal) &&
                            (at == 0 || !char.IsLetter(text[at - 1])))
                        {
                            isEnd = false;
                            break;
                        }
                    }
                }
            }

            if (!isEnd)
            {
                continue;
            }

            // Absorb consecutive enders and closing quotes/brackets.
            var end = i + 1;
            while (end < text.Length && (SentenceEnders.Contains(text[end]) || text[end] is '”' or '’' or '」' or '』' or ')' or '"' or '\''))
            {
                end++;
            }

            var sentence = text.Substring(start, end - start).Trim();
            if (sentence.Length > 0)
            {
                sentences.Add(sentence);
            }

            start = end;
            i = end - 1;
        }

        var tail = text.Substring(start).Trim();
        if (tail.Length > 0)
        {
            sentences.Add(tail);
        }

        return sentences;
    }

    // Over-length sentences: prefer clause punctuation (，、；：,;:), then word
    // boundaries for spaced text, then a hard character cut as the last resort.
    private static List<string> SplitText(string text, int maxLen)
    {
        if (text.Length <= maxLen)
        {
            return new List<string> { text };
        }

        // Try the last clause break within the limit (not too early: >= 40% of maxLen).
        var cut = -1;
        for (var i = Math.Min(maxLen, text.Length) - 1; i >= maxLen * 2 / 5; i--)
        {
            if (ClauseBreaks.Contains(text[i]))
            {
                cut = i + 1;
                break;
            }
        }

        if (cut > 0 && cut < text.Length)
        {
            var head = text.Substring(0, cut).Trim();
            var rest = text.Substring(cut).Trim();
            var result = new List<string> { head };
            result.AddRange(SplitText(rest, maxLen));
            return result;
        }

        var pieces = new List<string>();
        var words = text.Contains(' ') ? text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList() : null;
        if (words != null)
        {
            var current = new StringBuilder();
            foreach (var w in words)
            {
                if (current.Length > 0 && current.Length + 1 + w.Length > maxLen)
                {
                    pieces.Add(current.ToString());
                    current.Clear();
                }

                if (current.Length > 0)
                {
                    current.Append(' ');
                }

                current.Append(w);
            }

            if (current.Length > 0)
            {
                pieces.Add(current.ToString());
            }
        }
        else
        {
            for (var i = 0; i < text.Length; i += maxLen)
            {
                pieces.Add(text.Substring(i, Math.Min(maxLen, text.Length - i)));
            }
        }

        return pieces;
    }
}
