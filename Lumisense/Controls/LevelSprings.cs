namespace Lumisense;

// Набор независимых критически демпфированных пружин: каждый уровень 0..1 плавно тянется к своей цели без перелёта.
// Вверх пружина «быстрее», вниз «медленнее» — столбики резко подскакивают и мягко оседают. Шаг считается точным решением
// уравнения, поэтому результат не зависит от частоты кадров.
internal sealed class LevelSprings
{
    private const double RestDistance = 0.002, RestSpeed = 0.02;

    private readonly double[] _speed;
    private readonly double _riseTime, _fallTime;

    public LevelSprings(int count, double riseSeconds, double fallSeconds)
    {
        Levels = new double[count];
        Targets = new double[count];
        _speed = new double[count];
        _riseTime = riseSeconds;
        _fallTime = fallSeconds;
    }

    public double[] Levels { get; }

    public double[] Targets { get; }

    public int Count => Levels.Length;

    // true — хоть один уровень ещё в движении (кадры нужны); false — все легли на свои цели.
    public bool Advance(double dt)
    {
        bool moving = false;
        for (int i = 0; i < Levels.Length; i++)
        {
            double target = Targets[i], level = Levels[i], speed = _speed[i];
            double rate = 1 / (target > level ? _riseTime : _fallTime);
            double offset = level - target, carry = speed + rate * offset, fade = Math.Exp(-rate * dt);

            double next = target + (offset + carry * dt) * fade;
            speed = (carry - rate * (offset + carry * dt)) * fade;
            if (next is < 0 or > 1)
            {
                next = Math.Clamp(next, 0, 1);
                speed = 0;
            }

            if (Math.Abs(next - target) < RestDistance && Math.Abs(speed) < RestSpeed)
            {
                next = target;
                speed = 0;
            }
            else moving = true;

            Levels[i] = next;
            _speed[i] = speed;
        }

        return moving;
    }

    public void Reset()
    {
        Array.Clear(Levels);
        Array.Clear(Targets);
        Array.Clear(_speed);
    }
}
