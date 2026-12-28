using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;

namespace Lumisense;

// Пишет в журнал операции потока интерфейса дольше порога с их приоритетом и тем, из какого нашего кода операция поставлена в очередь:
// по этому видно, раскладка это и отрисовка (Render, внутри WPF) или чей-то наш отложенный вызов.
internal static class UiStallProbe
{
    private const double ThresholdMs = 60;
    private const long LogGapMs = 250;
    private const int PosterFrames = 3;

    private static readonly Stack<(long Started, DispatcherPriority Priority, bool Pumped, TimeSpan GcPause)> Running = new();
    private static readonly ConditionalWeakTable<DispatcherOperation, string> Posters = new();
    private static long _lastLoggedAt;

    public static void Install(Dispatcher dispatcher)
    {
        dispatcher.Hooks.OperationPosted += (_, e) =>
        {
            // WPF ставит каждый тик DispatcherTimer как Inactive. Для него достаточно замера без разбора стека.
            if (e.Operation.Priority is DispatcherPriority.Inactive or DispatcherPriority.Render
                or DispatcherPriority.Input or DispatcherPriority.Send) return;

            Posters.AddOrUpdate(e.Operation, DescribePoster());
        };
        dispatcher.Hooks.OperationStarted += (_, e) =>
        {
            // Операция, внутри которой пошли другие, крутит свой цикл сообщений (модальное окно): это ожидание, а не зависание.
            if (Running.TryPop(out var outer)) Running.Push(outer with { Pumped = true });
            Running.Push((Stopwatch.GetTimestamp(), e.Operation.Priority, false, GC.GetTotalPauseDuration()));
        };
        dispatcher.Hooks.OperationCompleted += (_, e) =>
        {
            if (Running.Count == 0) return;

            (long started, DispatcherPriority priority, bool pumped, TimeSpan gcPause) = Running.Pop();
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (pumped || elapsed < ThresholdMs || Environment.TickCount64 - _lastLoggedAt < LogGapMs) return;

            _lastLoggedAt = Environment.TickCount64;
            string poster = Posters.TryGetValue(e.Operation, out string? who) ? who : "внутри WPF";
            // Для пауз «внутри WPF» источника нет: сборка мусора и активное окно подсказывают, где искать.
            double gc = (GC.GetTotalPauseDuration() - gcPause).TotalMilliseconds;
            string window = Application.Current?.Windows.OfType<Window>().FirstOrDefault(item => item.IsActive)?.GetType().Name ?? "нет";
            Logger.Warn($"Поток интерфейса: операция с приоритетом {priority} заняла {elapsed:0} мс (поставлена из: {poster}; сборка мусора {gc:0} мс, активное окно: {window})");
        };
    }

    private static string DescribePoster()
    {
        var names = new List<string>();
        foreach (StackFrame frame in new StackTrace(false).GetFrames())
        {
            var method = frame.GetMethod();
            Type? type = method?.DeclaringType;
            if (type?.Namespace?.StartsWith("Lumisense", StringComparison.Ordinal) != true) continue;

            Type owner = type.DeclaringType ?? type;
            if (owner == typeof(UiStallProbe) || owner == typeof(Program)) continue;
            names.Add($"{owner.Name}.{method!.Name}");
            if (names.Count == PosterFrames) break;
        }

        return names.Count == 0 ? "внутри WPF" : string.Join(" ← ", names);
    }
}
