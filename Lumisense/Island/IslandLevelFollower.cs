namespace Lumisense;

// Чем считается уровень эквалайзера острова: у шкалы и волны это сам уровень, у вида «из центра» он масштабирует спектр.
internal enum IslandLevelAlgorithm
{
    Classic, // классический анализатор: одна общая шкала
    Voice, // голос в приоритете, бас и верха приглушаются, пока звучит голос
    Dynamic, // упор на изменения и удары, ровный звук остаётся низко (по умолчанию)
    Beat, // вспышка на каждый удар в басу, между ударами затухает
}

// Доли, из которых FollowMix собирает высоту группы; у вариантов Classic, Voice и Dynamic отличаются только они.
internal readonly record struct MixProfile(double Own, double Gamma, double VoiceBoost, double OnsetBar, double Dynamic, double VoiceDuck);

internal sealed class LevelFollower
{
    public const string DefaultName = nameof(IslandLevelAlgorithm.Dynamic);

    public static bool IsMix(IslandLevelAlgorithm algorithm) => algorithm is not IslandLevelAlgorithm.Beat;

    // Прежние названия алгоритмов (Mix, Relative и другие) и неизвестные значения читаются как вариант по умолчанию.
    public static string NormalizeName(string? name) =>
        Enum.TryParse(name, out IslandLevelAlgorithm parsed) && Enum.IsDefined(parsed) && !int.TryParse(name, out _) ? parsed.ToString() : DefaultName;

    private static MixProfile ProfileOf(IslandLevelAlgorithm algorithm) => algorithm switch
    {
        IslandLevelAlgorithm.Classic => new MixProfile(0, 1.5, 0, 0.1, 0, 0),
        IslandLevelAlgorithm.Voice => new MixProfile(0.5, 1.2, 0.35, 0.2, 0.25, 0.3),
        _ => new MixProfile(0.5, 1.35, 0.1, 0.15, 0.3, 0),
    };

    private const int BassBands = 12;
    private const double PeakHoldSeconds = 0.12, PeakFallPerSecond = 1.4;
    private const double MixFloor = 0.08, MixSilenceDb = -80, MixWindowDb = 30, MixMinWindowDb = 14, MixRefFallDbPerSecond = 3, MixLowRiseDbPerSecond = 2;
    private const double MixRangeRateDb = 8, MixRangeLow = 0.15, MixRangeHigh = 0.9, MixMinRangeDb = 10;
    private const double MixAbsentDb = -70, VoiceMeanSeconds = 1.5, VoiceSwingDb = 8, DynamicSwingDb = 14;
    private const int VoiceFirstGroup = 3, VoiceLastGroup = 5;
    private const double MixOnsetDb = 6, MixOnsetDeadDb = 5, MixOnsetSmoothSeconds = 0.09, MixOnsetFallSeconds = 0.14;
    private static readonly double[] MixWeights = [0.6, 0.9, 1.3, 1.5, 1.5, 1.2, 0.8, 0.5];
    private const double BeatThreshold = 1.4, BeatAverageSeconds = 0.4, BeatFallSeconds = 0.15;

    private readonly double[] _groupDb = new double[MixWeights.Length], _groupSwing = new double[MixWeights.Length], _groupAvg = new double[MixWeights.Length], _groupLo = new double[MixWeights.Length], _groupHi = new double[MixWeights.Length], _groupSmooth = new double[MixWeights.Length];
    private readonly double[] _groupOnset = new double[MixWeights.Length];
    private double _beatAverage, _pulse, _peak, _peakHoldLeft, _onset, _mixRef, _mixLow;
    private bool _mixReady;

    // Высота каждой из 8 октавных групп спектра после Mix (0..1): бас и голос видны отдельно.
    public double[] MixBands { get; } = new double[MixWeights.Length];

    // spectrum — энергия SpectrumAnalyzer.Bands полос от низких к высоким; результат 0..1.
    public double Measure(IslandLevelAlgorithm algorithm, float[] spectrum, double dt)
    {
        return algorithm == IslandLevelAlgorithm.Beat ? FollowBeat(spectrum, dt) : FollowMix(ProfileOf(algorithm), spectrum, dt);
    }

    private double FollowPeak(double level, double dt)
    {
        if (level >= _peak)
        {
            _peak = level;
            _peakHoldLeft = PeakHoldSeconds;
        }
        else if (_peakHoldLeft > 0) _peakHoldLeft -= dt;
        else _peak = Math.Max(level, _peak - dt * PeakFallPerSecond);

        return _peak;
    }

    // Classic, Voice и Dynamic (MixProfile): 8 октавных групп; высота — смесь общей шкалы (окно 14–30 дБ между тихой и громкой группой, тихие не прыгают) и
    // собственной (между обычным минимумом и максимумом группы, громкие не слипаются наверху). Группы голоса (360 Гц–2,9 кГц)
    // приподнимаются, когда звук в них громче недавнего среднего: у голоса такие колебания сильные, у ровных инструментов нет.
    private double FollowMix(MixProfile profile, float[] spectrum, double dt)
    {
        double total = 0;
        foreach (float band in spectrum) total += band;
        if (total < 1e-9)
        {
            _mixReady = false;
            Array.Clear(MixBands);
            Array.Clear(_groupOnset);
            FollowBeat(spectrum, dt);
            _onset = 0;
            return _peak = 0;
        }

        int perGroup = spectrum.Length / MixWeights.Length;
        double loudest = double.NegativeInfinity, quietest = double.PositiveInfinity;
        for (int group = 0; group < MixWeights.Length; group++)
        {
            double energy = 0;
            for (int band = group * perGroup; band < (group + 1) * perGroup; band++) energy += spectrum[band];
            double db = Math.Max(10 * Math.Log10(energy / perGroup + 1e-14), MixSilenceDb);
            _groupDb[group] = db;
            if (!_mixReady)
            {
                _groupSmooth[group] = db;
                _groupAvg[group] = db;
                _groupLo[group] = db - 6;
                _groupHi[group] = db + 6;
            }

            // Свой диапазон группы — приблизительные 15-й и 90-й процентили уровня за последние секунды.
            double rate = MixRangeRateDb * dt;
            _groupHi[group] += rate * (db > _groupHi[group] ? MixRangeHigh : -(1 - MixRangeHigh));
            _groupLo[group] += rate * (db > _groupLo[group] ? MixRangeLow : -(1 - MixRangeLow));
            if (_groupHi[group] - _groupLo[group] < MixMinRangeDb)
            {
                double middle = (_groupHi[group] + _groupLo[group]) / 2;
                _groupHi[group] = middle + MixMinRangeDb / 2;
                _groupLo[group] = middle - MixMinRangeDb / 2;
            }

            _groupSwing[group] = db - _groupAvg[group];
            loudest = Math.Max(loudest, db);
            if (db > MixAbsentDb) quietest = Math.Min(quietest, db);
        }

        if (quietest == double.PositiveInfinity) quietest = loudest - MixWindowDb;
        _mixRef = !_mixReady ? loudest : Math.Max(loudest, _mixRef - MixRefFallDbPerSecond * dt);
        _mixLow = !_mixReady ? quietest : Math.Min(quietest, _mixLow + MixLowRiseDbPerSecond * dt);
        double window = Math.Clamp(_mixRef - _mixLow, MixMinWindowDb, MixWindowDb);

        double voiceActivity = 0;
        for (int group = VoiceFirstGroup; group <= VoiceLastGroup; group++)
            if (_groupDb[group] > MixAbsentDb) voiceActivity = Math.Max(voiceActivity, Math.Clamp(_groupSwing[group] / VoiceSwingDb, 0, 1));

        double weighted = 0, weights = 0, strongest = 0, flux = 0;
        for (int group = 0; group < MixWeights.Length; group++)
        {
            double db = _groupDb[group];
            double shared = Math.Clamp((db - (_mixRef - window)) / window, 0, 1);
            double own = db > MixAbsentDb ? Math.Clamp((db - _groupLo[group]) / (_groupHi[group] - _groupLo[group]), 0, 1) : 0;
            double swing = _groupSwing[group];
            double fill = (1 - profile.Own) * shared + profile.Own * own;
            if (profile.Dynamic > 0 && db > MixAbsentDb)
                fill = (1 - profile.Dynamic) * fill + profile.Dynamic * Math.Clamp(0.4 + swing / DynamicSwingDb, 0, 1);
            double height = Math.Pow(fill, profile.Gamma);
            _groupAvg[group] += swing * (1 - Math.Exp(-dt / VoiceMeanSeconds));
            bool voiceGroup = group is >= VoiceFirstGroup and <= VoiceLastGroup;
            if (voiceGroup && db > MixAbsentDb)
                height = Math.Clamp(height + profile.VoiceBoost * Math.Clamp(swing / VoiceSwingDb, -0.5, 1) * Math.Max(fill, 0.3), 0, 1);
            else if (!voiceGroup)
                height *= 1 - profile.VoiceDuck * voiceActivity;
            weighted += height * MixWeights[group];
            weights += MixWeights[group];
            strongest = Math.Max(strongest, height);

            double rise = Math.Max(0, db - _groupSmooth[group] - MixOnsetDeadDb);
            flux += rise * MixWeights[group];
            _groupOnset[group] = Math.Max(Math.Clamp(rise / MixOnsetDb, 0, 1), _groupOnset[group] * Math.Exp(-dt / MixOnsetFallSeconds));
            MixBands[group] = Math.Clamp(height + profile.OnsetBar * _groupOnset[group] * fill, 0, 1);
            _groupSmooth[group] += (db - _groupSmooth[group]) * (1 - Math.Exp(-dt / MixOnsetSmoothSeconds));
        }

        _mixReady = true;
        double onset = Math.Clamp(flux / weights / MixOnsetDb, 0, 1);
        _onset = Math.Max(onset, _onset * Math.Exp(-dt / MixOnsetFallSeconds));

        FollowBeat(spectrum, dt);
        double body = 0.7 * (weighted / weights) + 0.3 * strongest;
        double shape = Math.Clamp(0.8 * body + 0.2 * Math.Max(_onset, 0.8 * _pulse), 0, 1);
        return MixFloor + (1 - MixFloor) * FollowPeak(shape, dt);
    }

    private double FollowBeat(float[] spectrum, double dt)
    {
        double energy = 0;
        for (int band = 0; band < BassBands; band++) energy += spectrum[band];

        _beatAverage += (energy - _beatAverage) * (1 - Math.Exp(-dt / BeatAverageSeconds));
        if (energy < 1e-7) return _pulse = 0;

        double ratio = energy / (_beatAverage + 1e-9);
        double hit = ratio > BeatThreshold ? Math.Clamp(0.5 + (ratio - BeatThreshold) / 1.2, 0.5, 1) : 0;
        _pulse = Math.Max(hit, _pulse * Math.Exp(-dt / BeatFallSeconds));
        return 0.15 + 0.85 * _pulse;
    }
}
