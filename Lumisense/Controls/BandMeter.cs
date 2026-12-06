namespace Lumisense;

// Переводит энергию полос в высоту 0..1 относительно «привычного уровня» столбика (медленное среднее в дБ):
// 0,5 на привычном уровне, ±1 на каждые 10 дБ. Уровень не ниже, чем на 12 дБ под самым сильным столбиком, чтобы
// слабые полосы не раздувались до шума.
internal sealed class BandMeter
{
    private const double SilenceDb = -70, WindowDb = 10, RestHeight = 0.5, LeadDb = 12;
    private const double RiseSeconds = 0.8, SinkSeconds = 2.5;

    private readonly double[] _db, _usual;

    public BandMeter(int bars)
    {
        Heights = new double[bars];
        _db = new double[bars];
        _usual = new double[bars];
        Array.Fill(_usual, SilenceDb);
    }

    public double[] Heights { get; }

    // spectrum — энергия полос от низких к высоким; на каждый столбик приходится своя доля полос, берётся их среднее.
    public void Measure(float[] spectrum, double dt)
    {
        int bars = Heights.Length;
        double trailing = WindowDb * (1 - RestHeight), strongest = SilenceDb;
        for (int bar = 0; bar < bars; bar++)
        {
            int first = bar * spectrum.Length / bars, end = Math.Max((bar + 1) * spectrum.Length / bars, first + 1);
            double total = 0;
            for (int band = first; band < end; band++) total += spectrum[band];
            double level = _db[bar] = 10 * Math.Log10(total / (end - first) + 1e-14);

            if (level > SilenceDb)
            {
                double usual = _usual[bar];
                usual += (level - usual) * (1 - Math.Exp(-dt / (level > usual ? RiseSeconds : SinkSeconds)));
                _usual[bar] = Math.Max(usual, level - trailing);
            }

            strongest = Math.Max(strongest, _usual[bar]);
        }

        for (int bar = 0; bar < bars; bar++)
        {
            double reference = Math.Max(_usual[bar], strongest - LeadDb);
            Heights[bar] = Math.Clamp(RestHeight + (_db[bar] - reference) / WindowDb, 0, 1);
        }
    }
}
