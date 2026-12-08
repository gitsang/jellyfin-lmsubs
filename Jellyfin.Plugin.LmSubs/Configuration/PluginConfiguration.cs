using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.LmSubs.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{

    public string AsrProvider { get; set; } = "openai";

    public string AsrBaseUrl { get; set; } = string.Empty;

    public string AsrApiKey { get; set; } = string.Empty;

    public string AsrModel { get; set; } = "whisper-1";

    public string AsrLanguage { get; set; } = string.Empty;

    public string AsrPrompt { get; set; } = string.Empty;

    // Maximum ASR window. Windows are packed on speech boundaries, so a window
    // is usually shorter than this. Smaller windows keep timestamp-less ASR
    // providers accurate (timing is inferred from pauses).
    public int ChunkSeconds { get; set; } = 120;

    public string TranslateProvider { get; set; } = "openai";

    public string TranslateBaseUrl { get; set; } = string.Empty;

    public string TranslateApiKey { get; set; } = string.Empty;

    public string TranslateModel { get; set; } = "gpt-4o-mini";

    public int ContextPairs { get; set; } = 8;

    public int TranslateBatchSize { get; set; } = 20;

    // Estimated input-token budget per translate request (system + context + lines). 0 = unlimited.
    public int ContextSize { get; set; } = 6000;

    public string FfmpegPath { get; set; } = string.Empty;

    public int AudioBitrateKbps { get; set; } = 48;

    public int RequestTimeoutSeconds { get; set; } = 300;

    public string TranslateExtraPrompt { get; set; } = string.Empty;

    // Empty = follow the server's log level. Otherwise Debug/Information/Warning/Error/None.
    public string LogLevel { get; set; } = string.Empty;

    // Silence detection for timestamp-less ASR: noise floor (dB) and minimum silence length (s).
    public int SilenceNoiseDb { get; set; } = -35;

    public double SilenceMinSeconds { get; set; } = 0.45;

    public string EffectiveAsrBaseUrl =>
        string.IsNullOrWhiteSpace(AsrBaseUrl) ? ProviderPresets.DefaultBaseUrl(AsrProvider) : AsrBaseUrl;

    public string EffectiveTranslateBaseUrl =>
        string.IsNullOrWhiteSpace(TranslateBaseUrl) ? ProviderPresets.DefaultBaseUrl(TranslateProvider) : TranslateBaseUrl;
}
