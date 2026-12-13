using System.Windows.Media;
using System.Windows.Threading;

namespace Lumisense;

// Общие «тики» анимаций не чаще 60 в секунду. Если у каждой анимации свой счётчик, они попадают в разные кадры монитора,
// и окно перерисовывается чаще 60 раз в секунду (на 180 Гц получалось ~90–120 кадров). Здесь решение принимается один раз
// на кадр WPF и одинаково для всех: все анимации двигаются в одних и тех же кадрах.
internal static class FrameClock
{
    // Чуть ниже 1/60 с, чтобы на мониторе 60 Гц кадры не терялись.
    private const double MinIntervalSeconds = 0.0155;

    private static TimeSpan _eventTime = TimeSpan.MinValue;
    private static TimeSpan _lastTick = TimeSpan.MinValue;
    private static bool _decision;

    // Сколько общих тиков было всего: диагностика сравнивает их с числом кадров WPF и показывает, есть ли кадры не от анимаций.
    public static long Ticks { get; private set; }

    // Вызывается из обработчиков CompositionTarget.Rendering (поток UI): true — в этом кадре анимации можно двигаться.
    public static bool IsTick(EventArgs e)
    {
        if (e is not RenderingEventArgs args) return true;

        TimeSpan time = args.RenderingTime;
        if (time == _eventTime) return _decision;

        _eventTime = time;
        _decision = _lastTick == TimeSpan.MinValue || (time - _lastTick).TotalSeconds >= MinIntervalSeconds;
        if (_decision)
        {
            _lastTick = time;
            Ticks++;
        }

        return _decision;
    }
}

// Замена DispatcherTimer для покадровых анимаций: тикает в общих кадрах FrameClock, а не в произвольные моменты
// между кадрами. Интерфейс тот же (IsEnabled, Stop, Tick).
internal sealed class FrameTimer
{
    private bool _enabled;

    public event EventHandler? Tick;

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled) return;

            _enabled = value;
            if (value) CompositionTarget.Rendering += OnRendering;
            else CompositionTarget.Rendering -= OnRendering;
        }
    }

    public void Stop() => IsEnabled = false;

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!FrameClock.IsTick(e)) return;

        Tick?.Invoke(this, EventArgs.Empty);
    }
}
