namespace Lumisense;

// Набор уровней 0..1, каждый из которых плавно тянется к своей цели по экспоненте: вверх быстро, вниз медленнее. Шаг считается по времени,
// поэтому результат не зависит от частоты кадров.
internal sealed class LevelSmoother
{
    private const double SnapDistance = 0.004, MovingStep = 1e-4;

    private readonly double _riseTime, _fallTime;

    public LevelSmoother(int count, double riseSeconds, double fallSeconds)
    {
        Levels = new double[count];
        Targets = new double[count];
        _riseTime = riseSeconds;
        _fallTime = fallSeconds;
    }

    public double[] Levels { get; }

    public double[] Targets { get; }

    // true — хоть один уровень ещё в движении (кадры нужны); false — все легли на свои цели.
    public bool Advance(double dt)
    {
        bool moving = false;
        for (int i = 0; i < Levels.Length; i++)
        {
            double gap = Levels[i] - Targets[i];
            if (gap == 0) continue;

            double next = Targets[i] + gap * Math.Exp(-dt / (gap < 0 ? _riseTime : _fallTime));
            if (Math.Abs(next - Targets[i]) < SnapDistance) next = Targets[i];
            if (Math.Abs(next - Levels[i]) > MovingStep) moving = true;
            Levels[i] = next;
        }

        return moving;
    }

    public void Reset()
    {
        Array.Clear(Levels);
        Array.Clear(Targets);
    }
}
