using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.LmSubs.Configuration;

namespace Jellyfin.Plugin.LmSubs.Services;

public record AsrSegment(double StartSeconds, double EndSeconds, string Text);

public class TokenLimitException : HttpRequestException
{
    public TokenLimitException(string message) : base(message)
    {
    }
}

// Provider rejected the text itself (content moderation). Retryable only by
// splitting the batch: a single offending line usually passes on its own,
// and an unavoidable one falls back to the source text.
public class ContentFilteredException : HttpRequestException
{
    public ContentFilteredException(string message) : base(message)
    {
    }
}

// Provider answered with something we cannot parse. Not a transport problem,
// so it must not be retried blindly.
public class TranslateResponseException : Exception
{
    public TranslateResponseException(string message) : base(message)
    {
    }
}

public class OpenAiClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _httpClientFactory;

    public OpenAiClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public static string BuildEndpoint(string baseUrl, string suffix)
    {
        var b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (b.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return b;
        }

        return b + suffix;
    }

    // Transport failures (timeout, reset connection, DNS blip) are retried with
    // exponential backoff before the batch is given up on.
    private const int MaxAttempts = 3;

    private HttpClient CreateClient(string apiKey, int timeoutSeconds)
    {
        var client = _httpClientFactory.CreateClient("LmSubs");
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 30, 3600));
        client.DefaultRequestHeaders.Authorization =
            string.IsNullOrWhiteSpace(apiKey) ? null : new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    internal static bool IsTransientStatus(int status) => status is 408 or 425 or 429 || status >= 500;

    internal static bool LooksLikeContextOverflow(string body) =>
        body.Contains("max_seq_len", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("context_length", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("context length", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("maximum context", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) ||
        (body.Contains("token", StringComparison.OrdinalIgnoreCase) && body.Contains("exceed", StringComparison.OrdinalIgnoreCase));

    // Moderation rejections arrive as 451 or as a 400 whose body carries the
    // provider's "prohibited or sensitive content" wording.
    internal static bool LooksLikeContentFilter(string body) =>
        body.Contains("prohibited", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("sensitive", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("content_policy", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("content management policy", StringComparison.OrdinalIgnoreCase);

    private static Task RetryDelayAsync(int attempt, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);

    public async Task<List<AsrSegment>> TranscribeAsync(
        string audioFilePath,
        double chunkOffsetSeconds,
        double chunkDurationSeconds,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var url = BuildEndpoint(config.EffectiveAsrBaseUrl, "/audio/transcriptions");
        using var client = CreateClient(config.AsrApiKey, config.RequestTimeoutSeconds);

        async Task<(HttpResponseMessage Response, string Body)> PostAsync(string responseFormat)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var form = new MultipartFormDataContent();
                    var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(audioFilePath, cancellationToken).ConfigureAwait(false));
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
                    form.Add(fileContent, "file", Path.GetFileName(audioFilePath));
                    form.Add(new StringContent(config.AsrModel), "model");
                    form.Add(new StringContent(responseFormat), "response_format");
                    if (!string.IsNullOrWhiteSpace(config.AsrLanguage))
                    {
                        form.Add(new StringContent(config.AsrLanguage), "language");
                    }

                    if (!string.IsNullOrWhiteSpace(config.AsrPrompt))
                    {
                        form.Add(new StringContent(config.AsrPrompt), "prompt");
                    }

                    var response = await client.PostAsync(url, form, cancellationToken).ConfigureAwait(false);
                    var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (IsTransientStatus(status) && attempt < MaxAttempts)
                    {
                        response.Dispose();
                        await RetryDelayAsync(attempt, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    return (response, body);
                }
                catch (Exception ex) when ((ex is OperationCanceledException or HttpRequestException) &&
                                           !cancellationToken.IsCancellationRequested && attempt < MaxAttempts)
                {
                    // Timeout or dropped connection: retry the chunk rather than
                    // failing the whole transcription.
                    await RetryDelayAsync(attempt, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var (response, body) = await PostAsync("verbose_json").ConfigureAwait(false);
        var status = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            // Some servers reject verbose_json or the timestamps parameter; retry as plain json/text.
            response.Dispose();
            (response, body) = await PostAsync("json").ConfigureAwait(false);
            status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw new HttpRequestException($"ASR HTTP {status}: {Truncate(body, 500)}");
            }
        }

        response.Dispose();
        var segments = ParseTranscription(body, chunkOffsetSeconds, chunkDurationSeconds);
        return segments;
    }

    internal static List<AsrSegment> ParseTranscription(string body, double offset, double duration)
    {
        var result = new List<AsrSegment>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in segs.EnumerateArray())
                {
                    var text = s.TryGetProperty("text", out var t) ? t.GetString() : null;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    var start = s.TryGetProperty("start", out var st) && st.TryGetDouble(out var sv) ? sv : 0;
                    var end = s.TryGetProperty("end", out var en) && en.TryGetDouble(out var ev) ? ev : start + 2;
                    result.Add(new AsrSegment(offset + start, offset + Math.Max(end, start + 0.2), text.Trim()));
                }
            }

            if (result.Count == 0 && root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("text", out var whole) && whole.ValueKind == JsonValueKind.String)
            {
                var text = whole.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(new AsrSegment(offset, offset + duration, text.Trim()));
                }
            }
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                result.Add(new AsrSegment(offset, offset + duration, body.Trim()));
            }
        }

        return result;
    }

    public async Task<List<string>> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        IReadOnlyList<(string Src, string Dst)> context,
        string targetLanguage,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (texts.Count == 0)
        {
            return new List<string>();
        }

        var url = BuildEndpoint(config.EffectiveTranslateBaseUrl, "/chat/completions");
        using var client = CreateClient(config.TranslateApiKey, config.RequestTimeoutSeconds);

        // One output protocol, everywhere: numbered plain-text lines. Asking for a
        // JSON object made small models echo the input instead of translating it,
        // and the "JSON" they then emitted leaked into the subtitle text.
        var system = new StringBuilder();
        system.Append("You are a professional subtitle translator. Translate every numbered line into ")
              .Append(targetLanguage).Append(". ")
              .Append("Reply with exactly one line per input line, formatted `N. translation`, keeping the input numbering. ")
              .Append("Translate every line, including short interjections like \"うん。\" or \"はい。\" - never copy the source through. ")
              .Append("Keep tone and register; do not merge, split, explain or censor. ")
              .Append("Never output JSON, braces, quotes, notes or the original-language text.");
        if (!string.IsNullOrWhiteSpace(config.TranslateExtraPrompt))
        {
            system.Append(' ').Append(config.TranslateExtraPrompt);
        }

        var messages = new List<object> { new { role = "system", content = system.ToString() } };

        if (context.Count > 0)
        {
            // Context is given in the same numbered form the answer must use, so
            // the model has no structured payload to parrot back.
            messages.Add(new
            {
                role = "user",
                content = "Previously translated lines, for terminology:\n" +
                          string.Join("\n", context.Select((p, i) => $"{i + 1}. {p.Src}"))
            });
            messages.Add(new
            {
                role = "assistant",
                content = string.Join("\n", context.Select((p, i) => $"{i + 1}. {p.Dst}"))
            });
        }

        messages.Add(new
        {
            role = "user",
            content = string.Join("\n", texts.Select((t, i) => $"{i + 1}. {t}"))
        });

        var payload = new Dictionary<string, object?>
        {
            ["model"] = config.TranslateModel,
            ["messages"] = messages,
            ["temperature"] = 0.2
        };

        var content = await ChatAsync(client, url, payload, cancellationToken).ConfigureAwait(false);
        var lines = ParseNumberedLines(content, texts.Count, strict: true);
        if (lines != null && !LooksLeaked(lines, texts))
        {
            return lines;
        }

        // Retry once with a blunter instruction before falling back to per-line
        // requests: a batch that came back echoed or in the wrong shape is
        // usually just a prompt-following miss.
        _logger?.Warn("LMSubs: batch of {Count} lines came back unusable, retrying with stricter instructions", texts.Count);
        messages[^1] = new
        {
            role = "user",
            content = "Translate each line below into " + targetLanguage +
                      ". Output exactly one line per input, as `N. translation`, with no other text.\n" +
                      "Never repeat the source text and never output JSON.\n" +
                      string.Join("\n", texts.Select((t, i) => $"{i + 1}. {t}"))
        };
        payload["temperature"] = 0;
        content = await ChatAsync(client, url, payload, cancellationToken).ConfigureAwait(false);
        lines = ParseNumberedLines(content, texts.Count, strict: true);
        if (lines != null && !LooksLeaked(lines, texts))
        {
            return lines;
        }

        // Last resort: translate line by line, with a system prompt that matches
        // the single-line task (the batch prompt confuses models into emitting
        // the numbered/JSON wrapper for a single input).
        var results = new List<string>(texts.Count);
        for (var i = 0; i < texts.Count; i++)
        {
            var single = texts[i];
            try
            {
                var singleMessages = new List<object>
                {
                    new { role = "system", content = "Translate the user's subtitle line into " + targetLanguage + ". Reply with the translation only: no numbering, no quotes, no JSON, no notes. If the line is an interjection, translate it as one." },
                    new { role = "user", content = single }
                };
                var singlePayload = new Dictionary<string, object?>
                {
                    ["model"] = config.TranslateModel,
                    ["messages"] = singleMessages,
                    ["temperature"] = 0
                };
                var one = await ChatAsync(client, url, singlePayload, cancellationToken).ConfigureAwait(false);
                var cleaned = CleanSingle(one, single);
                results.Add(cleaned);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                results.Add(single); // keep source text rather than losing the line
            }
        }

        return results;
    }

    private LmLog? _logger;

    // Set by the DI container so provider-level fallbacks are visible in the log.
    public void AttachLogger(LmLog logger) => _logger = logger;

    // A translation that merely repeats the source, or still contains a JSON
    // wrapper, indicates the model echoed its input instead of translating.
    internal static bool LooksLeaked(IReadOnlyList<string> translations, IReadOnlyList<string> sources)
    {
        for (var i = 0; i < translations.Count && i < sources.Count; i++)
        {
            if (IsLeakedLine(translations[i], sources[i]))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsLeakedLine(string translation, string source)
    {
        var t = (translation ?? string.Empty).Trim();
        if (t.Length == 0)
        {
            return true;
        }

        // JSON wrapper / protocol leftovers.
        if (t.StartsWith('{') || t.StartsWith('[') || t.Contains("\":\"", StringComparison.Ordinal))
        {
            return true;
        }

        // Verbatim echo of a source line that is not already the target script.
        if (t == source.Trim() && HasJapanese(source))
        {
            return true;
        }

        return false;
    }

    internal static bool HasJapanese(string s)
    {
        foreach (var ch in s)
        {
            if (ch >= '\u3040' && ch <= '\u30ff')
            {
                return true; // kana
            }

            if (ch >= '\u3005' && ch <= '\u3007')
            {
                return true;
            }
        }

        return false;
    }

    // Strip wrappers a single-line answer may still carry.
    internal static string CleanSingle(string answer, string source)
    {
        var t = (answer ?? string.Empty).Trim();
        if (t.Length == 0)
        {
            return source;
        }

        // {"1":"..."} / {"1": "..."}
        var map = TryParseNumberedJson(t, 1);
        if (map != null && !string.IsNullOrWhiteSpace(map[0]))
        {
            t = map[0].Trim();
        }
        else if (t.Length > 1 && t[0] is '"' && t[^1] == '"')
        {
            t = t[1..^1].Trim();
        }

        // "1. ..." leftover numbering.
        var dot = t.IndexOfAny(new[] { '.', '、' });
        if (dot > 0 && dot <= 3 && int.TryParse(t.AsSpan(0, dot).Trim(), out _))
        {
            t = t[(dot + 1)..].Trim();
        }

        return IsLeakedLine(t, source) ? source : t;
    }

    private static async Task<string> ChatAsync(HttpClient client, string url, Dictionary<string, object?> payload, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage resp;
            string body;
            try
            {
                using var req = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json");
                resp = await client.PostAsync(url, req, ct).ConfigureAwait(false);
                body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < MaxAttempts)
            {
                // HttpClient timeout: the provider stalled. Retry instead of
                // surfacing a cancellation the caller never asked for.
                await RetryDelayAsync(attempt, ct).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
                await RetryDelayAsync(attempt, ct).ConfigureAwait(false);
                continue;
            }

            using (resp)
            {
                var status = (int)resp.StatusCode;
                if (IsTransientStatus(status) && attempt < MaxAttempts)
                {
                    await RetryDelayAsync(attempt, ct).ConfigureAwait(false);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    var msg = $"Translate HTTP {status}: {Truncate(body, 500)}";
                    if (status == 400 && LooksLikeContextOverflow(body))
                    {
                        throw new TokenLimitException(msg);
                    }

                    if (status is 451 or 403 || LooksLikeContentFilter(body))
                    {
                        throw new ContentFilteredException(msg);
                    }

                    throw new HttpRequestException(msg);
                }

                return ExtractContent(body, status);
            }
        }
    }

    private static string ExtractContent(string body, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var choice = doc.RootElement.GetProperty("choices")[0];
            var message = choice.GetProperty("message");
            return message.GetProperty("content").GetString() ?? string.Empty;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new TranslateResponseException($"Translate HTTP {status}: unexpected response shape: {Truncate(body, 300)}");
        }
    }

    internal static List<string>? TryParseNumberedJson(string content, int count)
    {
        var trimmed = content.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
            {
                trimmed = trimmed.Substring(firstNewline + 1, lastFence - firstNewline - 1).Trim();
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new List<string>(count);
            for (var i = 1; i <= count; i++)
            {
                if (doc.RootElement.TryGetProperty(i.ToString(), out var v) && v.ValueKind == JsonValueKind.String)
                {
                    result.Add(v.GetString() ?? string.Empty);
                }
                else
                {
                    return null;
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // strict: reject anything that is not a plain "N. text" line. A JSON answer
    // must not be scrabbled into a fake translation (that is how `{"1":"..."}`
    // ended up inside subtitle files).
    internal static List<string>? ParseNumberedLines(string content, int count, bool strict = false)
    {
        var dict = new Dictionary<int, string>();
        foreach (var raw in (content ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (strict && (line.StartsWith('{') || line.StartsWith('[') || line.StartsWith("```", StringComparison.Ordinal)))
            {
                return null;
            }

            var dot = line.IndexOfAny(new[] { '.', '、' });
            if (dot <= 0 || dot > 5)
            {
                continue;
            }

            if (int.TryParse(line.AsSpan(0, dot).Trim(), out var n) && n >= 1 && n <= count)
            {
                var text = line[(dot + 1)..].Trim();
                if (strict && text.Length == 0)
                {
                    continue;
                }

                dict[n] = text;
            }
        }

        if (dict.Count != count)
        {
            return null;
        }

        return Enumerable.Range(1, count).Select(i => dict[i]).ToList();
    }

    public async Task<(bool Ok, string? Error)> TestAsrAsync(PluginConfiguration config, CancellationToken ct)
    {
        // Probe /models (cheap); ASR-only servers may 404 it, so only auth errors are fatal.
        try
        {
            var url = BuildEndpoint(config.EffectiveAsrBaseUrl, "/models");
            using var client = CreateClient(config.AsrApiKey, 30);
            var resp = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                return (true, null);
            }

            var status = (int)resp.StatusCode;
            if (status is 401 or 403)
            {
                return (false, $"HTTP {status} (invalid API key?)");
            }

            return (true, $"HTTP {status} — /models unavailable, transcription may still work");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string? Error)> TestTranslateAsync(PluginConfiguration config, CancellationToken ct)
    {
        try
        {
            var url = BuildEndpoint(config.EffectiveTranslateBaseUrl, "/chat/completions");
            using var client = CreateClient(config.TranslateApiKey, 60);
            var payload = new
            {
                model = config.TranslateModel,
                messages = new[] { new { role = "user", content = "Reply with exactly: OK" } },
                max_tokens = 8
            };
            using var req = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var resp = await client.PostAsync(url, req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode ? (true, null) : (false, $"HTTP {(int)resp.StatusCode}: {Truncate(body, 200)}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
}
