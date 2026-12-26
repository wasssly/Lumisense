using System.Globalization;

namespace Lumisense;

internal sealed record SignalPathState(
    int? SourceSampleRate,
    int? SourceChannels,
    string? Extension,
    bool Exclusive,
    string? OutputFormat,
    bool TempoOrPitch,
    bool ReplayGain,
    bool Equalizer,
    bool Mono,
    bool Balance,
    bool VolumeScaled,
    bool Limiter,
    bool StereoImage = false,
    bool Loudness = false,
    int SourceBitDepth = 0,
    int OutputChannels = 0,
    int OutputBits = 0,
    bool Lossless = false,
    int DecodedBitDepth = 0,
    bool Crossfade = false);

internal sealed record SignalPathDescription(string Text, bool IsBitPerfect);

// «Bit-perfect» — только Exclusive без обработки и без потерь в формате; громкость системы плеер не контролирует.
internal static class SignalPathDescriber
{
    // Сжатый с потерями файл декодируется в float и может выходить за ±1: ему лимитер и дизеринг остаются.
    public static bool IsBitPerfect(SignalPathState state)
    {
        bool neutral = !state.Crossfade && !state.TempoOrPitch && !state.ReplayGain && !state.Equalizer && !state.Mono && !state.Balance
            && !state.VolumeScaled && !state.StereoImage && !state.Loudness;
        // Устройство на 32 бита у NAudio — float, в нём без потерь помещаются только источники до 24 бит.
        return neutral && state.Lossless && state.Exclusive
            && state.SourceSampleRate is int rate && state.OutputFormat is { } format
            && format.StartsWith(FormatRate(rate) + " ", System.StringComparison.Ordinal)
            && state.SourceChannels == state.OutputChannels
            && state.SourceBitDepth is > 0 and <= 24 && state.OutputBits >= state.SourceBitDepth
            && state.DecodedBitDepth >= state.SourceBitDepth;
    }

    public static SignalPathDescription Describe(SignalPathState state, bool localized)
    {
        string T(string russian, string english) => localized ? LocalizationService.Translate(russian) : english;

        var stages = new System.Collections.Generic.List<string>();
        string source = state.SourceSampleRate is int rate
            ? $"{(string.IsNullOrEmpty(state.Extension) ? T("Файл", "File") : state.Extension.TrimStart('.').ToUpperInvariant())} {FormatRate(rate)}"
                + (state.SourceChannels is int channels ? $" · {channels} ch" : "")
            : T("Файл", "File");
        stages.Add(source);
        if (state.Lossless && state.DecodedBitDepth > 0 && state.DecodedBitDepth < state.SourceBitDepth)
            stages.Add(T("Декодер урезал разрядность", "Decoder reduced bit depth")
                + $" {state.SourceBitDepth} → {state.DecodedBitDepth}");

        if (state.TempoOrPitch) stages.Add(T("Темп/тон", "Tempo/pitch"));
        if (state.ReplayGain) stages.Add("ReplayGain");
        if (state.Equalizer) stages.Add(T("Эквалайзер", "Equalizer"));
        if (state.Mono) stages.Add(T("Моно", "Mono"));
        if (state.Balance) stages.Add(T("Баланс", "Balance"));
        if (state.StereoImage) stages.Add(T("Стереобаза", "Stereo image"));
        if (state.Loudness) stages.Add(T("Тонкомпенсация", "Loudness"));
        if (state.VolumeScaled) stages.Add(T("Громкость", "Volume"));
        if (state.Crossfade) stages.Add(T("Кроссфейд", "Crossfade"));
        bool bitPerfect = IsBitPerfect(state);
        if (state.Limiter && !bitPerfect) stages.Add(T("Лимитер (без вмешательства, пока нет пиков)", "Limiter (idle unless peaks)"));

        string mode = state.Exclusive ? "WASAPI Exclusive" : "WASAPI Shared";
        stages.Add(string.IsNullOrEmpty(state.OutputFormat) ? mode : $"{mode} {state.OutputFormat}");

        string text = string.Join(" → ", stages);
        if (bitPerfect)
            text += "\n" + T("Без обработки: сигнал идёт в Exclusive на частоте файла (bit-perfect).", "No processing: the signal goes to Exclusive at the file sample rate (bit-perfect).");
        return new SignalPathDescription(text, bitPerfect);
    }

    private static string FormatRate(int sampleRate) =>
        string.Create(CultureInfo.InvariantCulture, $"{sampleRate / 1000.0:0.#} kHz");
}
