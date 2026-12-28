using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace Lumisense;

// Встроенная проверка ресурсов самого плеера: нагрузка процессора, память, дескрипторы, GDI- и USER-объекты, сборки мусора.
// Подробные измерения остаются в памяти, в локальный журнал попадают только сводки и предупреждения.

internal sealed record ResourceSample(
    double Minute,
    double CpuPercentOfOneCore,
    double PrivateMiB,
    double WorkingSetMiB,
    double ManagedMiB,
    int Handles,
    int Threads,
    int GdiObjects,
    int UserObjects,
    int Gen2Collections,
    int TrackChanges,
    double IoWriteMiB = 0,
    // Живая управляемая куча (после сборки 2-го поколения), нативная часть (закрытая память минус выделенная куча) и число окон.
    double ManagedLiveMiB = 0,
    double NativeMiB = 0,
    int Windows = 0);

internal sealed record ResourceSummary(
    int SampleCount,
    double DurationMinutes,
    bool TrendReliable,
    double CpuAverage,
    double CpuP95,
    double CpuMax,
    double PrivateStartMiB,
    double PrivateEndMiB,
    double PrivatePeakMiB,
    double ManagedEndMiB,
    double PrivateSlopePerHour,
    double HandlesSlopePerHour,
    double GdiSlopePerHour,
    double UserSlopePerHour,
    double PrivateGrowthMiB,
    double HandlesGrowth,
    double GdiGrowth,
    double UserGrowth,
    int Handles,
    int Threads,
    int GdiObjects,
    int UserObjects,
    int Gen2Delta,
    int TrackChanges,
    double DiskWrittenKiB = 0,
    ResourceTrendExtras? Extras = null);

// Дополнения к сводке: медианный рост (не зависит от одиночных скачков), наклон в последней трети (отличает плато от продолжающегося роста)
// и отдельные ряды для живой управляемой кучи, нативной памяти и числа окон.
internal sealed record ResourceTrendExtras(
    double PrivateMedianGrowthMiB, double PrivateLateSlope,
    double HandlesMedianGrowth, double HandlesLateSlope,
    double GdiMedianGrowth, double GdiLateSlope,
    double UserMedianGrowth, double UserLateSlope,
    double LiveEndMiB, double LiveSlopePerHour, double LiveGrowthMiB, double LiveMedianGrowthMiB, double LiveLateSlope,
    double NativeEndMiB, double NativeSlopePerHour, double NativeGrowthMiB, double NativeMedianGrowthMiB, double NativeLateSlope,
    int WindowsStart, int WindowsEnd);

internal enum ResourceVerdict { NotEnoughData, Normal, SuspectedLeak }

internal sealed record ResourceAssessment(ResourceVerdict Verdict, IReadOnlyList<string> Reasons);

internal sealed class ResourceSampler : IDisposable
{
    private const double MiB = 1024.0 * 1024.0;

    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastCpu;
    private double _lastSeconds;

    public ResourceSampler() => _lastCpu = _process.TotalProcessorTime;

    private double _liveMiB;
    private long _liveGcIndex;

    // forceGc: полная сборка мусора перед измерением, чтобы «живая» куча не включала ещё не собранный мусор (нужна проверке утечек,
    // но вызывает короткую паузу, поэтому фоновое наблюдение её не использует и берёт данные последней сборки 2-го поколения).
    public ResourceSample Read(int trackChanges, bool forceGc = false)
    {
        if (forceGc)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        _process.Refresh();
        double seconds = _clock.Elapsed.TotalSeconds;
        TimeSpan cpu = _process.TotalProcessorTime;
        double cpuPercent = seconds > _lastSeconds ? (cpu - _lastCpu).TotalSeconds / (seconds - _lastSeconds) * 100.0 : 0.0;
        _lastCpu = cpu;
        _lastSeconds = seconds;

        IntPtr handle = _process.Handle;
        (double live, double committed) = ReadHeap(forceGc);
        double privateMiB = _process.PrivateMemorySize64 / MiB;
        return new ResourceSample(
            seconds / 60.0,
            Math.Max(0.0, cpuPercent),
            _process.PrivateMemorySize64 / MiB,
            _process.WorkingSet64 / MiB,
            GC.GetTotalMemory(forceFullCollection: false) / MiB,
            _process.HandleCount,
            _process.Threads.Count,
            ReadGuiObjects(handle, 0),
            ReadGuiObjects(handle, 1),
            GC.CollectionCount(2),
            trackChanges,
            ReadIoWriteMiB(handle),
            live,
            Math.Max(0.0, privateMiB - committed),
            CountWindows());
    }

    private (double Live, double Committed) ReadHeap(bool forced)
    {
        GCMemoryInfo last = GC.GetGCMemoryInfo(GCKind.Any);
        if (forced)
        {
            _liveMiB = GC.GetTotalMemory(forceFullCollection: false) / MiB;
        }
        else
        {
            GCMemoryInfo full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            GCMemoryInfo background = GC.GetGCMemoryInfo(GCKind.Background);
            GCMemoryInfo gen2 = background.Index > full.Index ? background : full;
            if (gen2.Index > _liveGcIndex)
            {
                _liveGcIndex = gen2.Index;
                _liveMiB = gen2.PromotedBytes / MiB;
            }
        }

        return (_liveMiB, last.TotalCommittedBytes / MiB);
    }

    // Окна можно считать только на потоке интерфейса; из других потоков и в тестах без приложения возвращается 0.
    private static int CountWindows()
    {
        try
        {
            System.Windows.Application? app = System.Windows.Application.Current;
            return app is not null && app.Dispatcher.CheckAccess() ? app.Windows.Count : 0;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    public void Dispose() => _process.Dispose();

    // Счётчики GDI и USER есть только в Windows; на другой системе (и в тестах вне Windows) они просто равны нулю.
    private static int ReadGuiObjects(IntPtr process, uint flags)
    {
        try
        {
            return (int)GetGuiResources(process, flags);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    // Сколько МиБ процесс записал с запуска: для замера записи отдельным действием (например, переключением страницы).
    internal static double CurrentIoWriteMiB()
    {
        using Process process = Process.GetCurrentProcess();
        return ReadIoWriteMiB(process.Handle);
    }

    private static double ReadIoWriteMiB(IntPtr process)
    {
        try
        {
            return GetProcessIoCounters(process, out IoCounters counters) ? counters.WriteTransferCount / MiB : 0.0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0.0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}

// Время последнего ввода пользователя (мышь, клавиатура) во всей сессии: по нему замер понимает, что его «трогали».
internal static class UserInputMonitor
{
    public static uint LastInputTick()
    {
        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            return GetLastInputInfo(ref info) ? info.Time : 0u;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0u;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}

internal static class ResourceTrend
{
    // Подозрение на утечку требует и заметного наклона, и реального прироста за период после разогрева.
    private const double PrivateSlopeLimitMiBPerHour = 30, PrivateGrowthLimitMiB = 40;
    private const double HandlesSlopeLimit = 40, HandlesGrowthLimit = 100;
    private const double GdiSlopeLimit = 20, GdiGrowthLimit = 50;
    private const double UserSlopeLimit = 10, UserGrowthLimit = 25;
    private const double LiveSlopeLimitMiBPerHour = 15, LiveGrowthLimitMiB = 20;
    private const double NativeSlopeLimitMiBPerHour = 20, NativeGrowthLimitMiB = 30;
    private const double MinimumTrendMinutes = 20;

    // Наклон линии наименьших квадратов, единиц в час; нужен хотя бы три измерения с разным временем.
    public static double SlopePerHour(IReadOnlyList<ResourceSample> samples, Func<ResourceSample, double> value)
    {
        if (samples.Count < 3) return 0.0;

        double meanX = samples.Average(sample => sample.Minute);
        double meanY = samples.Average(value);
        double numerator = 0.0, denominator = 0.0;
        foreach (ResourceSample sample in samples)
        {
            double dx = sample.Minute - meanX;
            numerator += dx * (value(sample) - meanY);
            denominator += dx * dx;
        }

        return denominator <= 0.0 ? 0.0 : numerator / denominator * 60.0;
    }

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(value => value).ToArray();
        if (sorted.Length == 0) return 0.0;

        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    // Разница медиан последней и первой трети: одиночный скачок (открыли окно, прогрелся кэш) её почти не меняет.
    public static double MedianGrowth(IReadOnlyList<ResourceSample> samples, Func<ResourceSample, double> value)
    {
        if (samples.Count < 3) return 0.0;

        int third = Math.Max(1, samples.Count / 3);
        return Median(samples.Skip(samples.Count - third).Select(value)) - Median(samples.Take(third).Select(value));
    }

    // Наклон только в последней трети: у кэша, вышедшего на плато, он около нуля, у утечки остаётся тем же.
    public static double LateSlopePerHour(IReadOnlyList<ResourceSample> samples, Func<ResourceSample, double> value)
    {
        int count = Math.Max(3, samples.Count / 3);
        return SlopePerHour(samples.Skip(Math.Max(0, samples.Count - count)).ToList(), value);
    }

    public static ResourceSummary Summarize(IReadOnlyList<ResourceSample> samples, double warmupMinutes)
    {
        if (samples.Count == 0)
            return new ResourceSummary(0, 0, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        List<ResourceSample> steady = samples.Where(sample => sample.Minute >= warmupMinutes).ToList();
        bool reliable = steady.Count >= 3 && steady[^1].Minute - steady[0].Minute >= MinimumTrendMinutes;
        if (steady.Count < 3) steady = samples.ToList();

        ResourceSample first = steady[0];
        ResourceSample last = steady[^1];
        double[] cpu = samples.Skip(1).Select(sample => sample.CpuPercentOfOneCore).OrderBy(value => value).ToArray();
        if (cpu.Length == 0) cpu = new[] { samples[0].CpuPercentOfOneCore };

        return new ResourceSummary(
            samples.Count,
            samples[^1].Minute - samples[0].Minute,
            reliable,
            cpu.Average(),
            cpu[Math.Min(cpu.Length - 1, Math.Max(0, (int)Math.Ceiling(0.95 * cpu.Length) - 1))],
            cpu[^1],
            first.PrivateMiB,
            last.PrivateMiB,
            samples.Max(sample => sample.PrivateMiB),
            last.ManagedMiB,
            SlopePerHour(steady, sample => sample.PrivateMiB),
            SlopePerHour(steady, sample => sample.Handles),
            SlopePerHour(steady, sample => sample.GdiObjects),
            SlopePerHour(steady, sample => sample.UserObjects),
            last.PrivateMiB - first.PrivateMiB,
            last.Handles - first.Handles,
            last.GdiObjects - first.GdiObjects,
            last.UserObjects - first.UserObjects,
            last.Handles,
            last.Threads,
            last.GdiObjects,
            last.UserObjects,
            last.Gen2Collections - first.Gen2Collections,
            samples[^1].TrackChanges,
            Math.Max(0.0, (samples[^1].IoWriteMiB - samples[0].IoWriteMiB) * 1024.0),
            BuildExtras(steady));
    }

    private static ResourceTrendExtras BuildExtras(IReadOnlyList<ResourceSample> steady)
    {
        ResourceSample first = steady[0];
        ResourceSample last = steady[^1];
        return new ResourceTrendExtras(
            MedianGrowth(steady, sample => sample.PrivateMiB), LateSlopePerHour(steady, sample => sample.PrivateMiB),
            MedianGrowth(steady, sample => sample.Handles), LateSlopePerHour(steady, sample => sample.Handles),
            MedianGrowth(steady, sample => sample.GdiObjects), LateSlopePerHour(steady, sample => sample.GdiObjects),
            MedianGrowth(steady, sample => sample.UserObjects), LateSlopePerHour(steady, sample => sample.UserObjects),
            last.ManagedLiveMiB, SlopePerHour(steady, sample => sample.ManagedLiveMiB), last.ManagedLiveMiB - first.ManagedLiveMiB,
            MedianGrowth(steady, sample => sample.ManagedLiveMiB), LateSlopePerHour(steady, sample => sample.ManagedLiveMiB),
            last.NativeMiB, SlopePerHour(steady, sample => sample.NativeMiB), last.NativeMiB - first.NativeMiB,
            MedianGrowth(steady, sample => sample.NativeMiB), LateSlopePerHour(steady, sample => sample.NativeMiB),
            first.Windows, last.Windows);
    }

    // Рост считается устойчивым, если он виден и по линии тренда, и по медианам (не одиночный скачок),
    // и продолжается в последней трети замера (не плато после разогрева кэшей).
    private static bool Growing(double slope, double slopeLimit, double growth, double growthLimit, double medianGrowth, double lateSlope) =>
        slope > slopeLimit && growth > growthLimit && medianGrowth > growthLimit / 2 && lateSlope > slopeLimit / 2;

    public static ResourceAssessment Assess(ResourceSummary summary)
    {
        if (!summary.TrendReliable)
            return new ResourceAssessment(ResourceVerdict.NotEnoughData, Array.Empty<string>());

        ResourceTrendExtras x = summary.Extras ?? new ResourceTrendExtras(
            summary.PrivateGrowthMiB, summary.PrivateSlopePerHour, summary.HandlesGrowth, summary.HandlesSlopePerHour,
            summary.GdiGrowth, summary.GdiSlopePerHour, summary.UserGrowth, summary.UserSlopePerHour,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        var reasons = new List<string>();
        if (Growing(summary.PrivateSlopePerHour, PrivateSlopeLimitMiBPerHour, summary.PrivateGrowthMiB, PrivateGrowthLimitMiB, x.PrivateMedianGrowthMiB, x.PrivateLateSlope))
            reasons.Add(LocalizationService.Format("Закрытая память растёт на {0} МиБ в час", Format(summary.PrivateSlopePerHour)));
        if (x.LiveEndMiB > 0 && Growing(x.LiveSlopePerHour, LiveSlopeLimitMiBPerHour, x.LiveGrowthMiB, LiveGrowthLimitMiB, x.LiveMedianGrowthMiB, x.LiveLateSlope))
            reasons.Add(LocalizationService.Format("Живая управляемая куча (после сборки мусора) растёт на {0} МиБ в час", Format(x.LiveSlopePerHour)));
        if (x.NativeEndMiB > 0 && Growing(x.NativeSlopePerHour, NativeSlopeLimitMiBPerHour, x.NativeGrowthMiB, NativeGrowthLimitMiB, x.NativeMedianGrowthMiB, x.NativeLateSlope))
            reasons.Add(LocalizationService.Format("Нативная память (вне управляемой кучи) растёт на {0} МиБ в час", Format(x.NativeSlopePerHour)));
        if (Growing(summary.HandlesSlopePerHour, HandlesSlopeLimit, summary.HandlesGrowth, HandlesGrowthLimit, x.HandlesMedianGrowth, x.HandlesLateSlope))
            reasons.Add(LocalizationService.Format("Число дескрипторов растёт на {0} в час", Format(summary.HandlesSlopePerHour)));
        if (Growing(summary.GdiSlopePerHour, GdiSlopeLimit, summary.GdiGrowth, GdiGrowthLimit, x.GdiMedianGrowth, x.GdiLateSlope))
            reasons.Add(LocalizationService.Format("Число GDI-объектов растёт на {0} в час", Format(summary.GdiSlopePerHour)));
        if (Growing(summary.UserSlopePerHour, UserSlopeLimit, summary.UserGrowth, UserGrowthLimit, x.UserMedianGrowth, x.UserLateSlope))
            reasons.Add(LocalizationService.Format("Число USER-объектов растёт на {0} в час", Format(summary.UserSlopePerHour)));

        return new ResourceAssessment(reasons.Count > 0 ? ResourceVerdict.SuspectedLeak : ResourceVerdict.Normal, reasons);
    }

    public static string Format(double value) => value.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);
}

internal static class ResourceReport
{
    public static string Build(
        string title, IReadOnlyList<ResourceSample> samples, double warmupMinutes, bool loadMode, int inputDetections = 0,
        UiHitchSummary? hitches = null, string? context = null)
    {
        ResourceSummary summary = ResourceTrend.Summarize(samples, warmupMinutes);
        ResourceAssessment assessment = ResourceTrend.Assess(summary);
        string F(double value) => ResourceTrend.Format(value);

        var text = new StringBuilder();
        text.AppendLine(title);
        text.AppendLine(LocalizationService.Format("Версия: {0}", UpdateChecker.GetCurrentVersion()));
        text.AppendLine(LocalizationService.Format("Длительность: {0} мин, измерений: {1}", F(summary.DurationMinutes), summary.SampleCount));
        text.AppendLine();
        text.AppendLine(LocalizationService.Format("Процессор: в среднем {0}% ядра, 95-й процентиль {1}%, максимум {2}%",
            F(summary.CpuAverage), F(summary.CpuP95), F(summary.CpuMax)));
        text.AppendLine(LocalizationService.Format("Закрытая память: {0} МиБ в начале, {1} МиБ в конце, пик {2} МиБ",
            F(summary.PrivateStartMiB), F(summary.PrivateEndMiB), F(summary.PrivatePeakMiB)));
        text.AppendLine(LocalizationService.Format("Управляемая куча: {0} МиБ, сборок мусора 2-го поколения за период: {1}",
            F(summary.ManagedEndMiB), summary.Gen2Delta));
        if (summary.Extras is { LiveEndMiB: > 0 } extras)
        {
            text.AppendLine(LocalizationService.Format("Живая управляемая куча (после сборки мусора): {0} МиБ, нативная часть: {1} МиБ",
                F(extras.LiveEndMiB), F(extras.NativeEndMiB)));
        }

        text.AppendLine(LocalizationService.Format("Дескрипторы: {0}, потоки: {1}, GDI-объекты: {2}, USER-объекты: {3}",
            summary.Handles, summary.Threads, summary.GdiObjects, summary.UserObjects));
        if (summary.Extras is { WindowsEnd: > 0 } windows)
            text.AppendLine(LocalizationService.Format("Открытых окон: {0} в начале, {1} в конце", windows.WindowsStart, windows.WindowsEnd));
        text.AppendLine(LocalizationService.Format("Записано на диск: {0} КиБ", F(summary.DiskWrittenKiB)));
        if (summary.TrackChanges > 0)
            text.AppendLine(LocalizationService.Format("Смен трека за проверку: {0}", summary.TrackChanges));
        if (hitches is not null)
            text.Append(hitches.Describe());
        if (!string.IsNullOrWhiteSpace(context))
        {
            text.AppendLine();
            text.AppendLine(LocalizationService.Translate("Состояние на момент замера:"));
            text.AppendLine(context.TrimEnd());
        }

        if (inputDetections > 0)
        {
            text.AppendLine();
            text.AppendLine(LocalizationService.Format("Внимание: во время замера обнаружен ввод пользователя (мышь или клавиатура), раз: {0}. Результат мог исказиться; повторите замер, не трогая мышь и клавиатуру.", inputDetections));
        }

        if (!loadMode && summary.TrendReliable)
        {
            text.AppendLine();
            text.AppendLine(LocalizationService.Format("Рост закрытой памяти после разогрева: {0} МиБ в час", F(summary.PrivateSlopePerHour)));
            text.AppendLine(LocalizationService.Format("Рост за час: дескрипторы {0}, GDI {1}, USER {2}",
                F(summary.HandlesSlopePerHour), F(summary.GdiSlopePerHour), F(summary.UserSlopePerHour)));
            if (summary.Extras is { LiveEndMiB: > 0 } trend)
            {
                text.AppendLine(LocalizationService.Format("Рост за час: живая управляемая куча {0} МиБ, нативная часть {1} МиБ; за последнюю треть замера: {2} и {3} МиБ",
                    F(trend.LiveSlopePerHour), F(trend.NativeSlopePerHour), F(trend.LiveLateSlope), F(trend.NativeLateSlope)));
            }
        }

        text.AppendLine();
        if (loadMode)
        {
            text.AppendLine(LocalizationService.Translate("Ориентир: при воспроизведении в главном окне около 3–6% ядра, на паузе меньше 1%."));
            return text.ToString();
        }

        switch (assessment.Verdict)
        {
            case ResourceVerdict.SuspectedLeak:
                text.AppendLine(LocalizationService.Translate("Вывод: возможна утечка"));
                foreach (string reason in assessment.Reasons) text.AppendLine("  - " + reason);
                break;
            case ResourceVerdict.Normal:
                text.AppendLine(LocalizationService.Translate("Вывод: признаков утечки нет"));
                break;
            default:
                text.AppendLine(LocalizationService.Translate("Вывод: для оценки утечек данных пока мало (нужно не менее 20 минут после разогрева)"));
                break;
        }

        return text.ToString();
    }

    public static string BuildCsv(IReadOnlyList<ResourceSample> samples)
    {
        var text = new StringBuilder();
        text.AppendLine("Minute,CpuPercentOfOneCore,PrivateMiB,WorkingSetMiB,ManagedMiB,Handles,Threads,GdiObjects,UserObjects,Gen2Collections,TrackChanges,IoWriteMiB,ManagedLiveMiB,NativeMiB,Windows");
        foreach (ResourceSample s in samples)
        {
            text.AppendLine(string.Join(",",
                s.Minute.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                s.CpuPercentOfOneCore.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                s.PrivateMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.WorkingSetMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.ManagedMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.Handles, s.Threads, s.GdiObjects, s.UserObjects, s.Gen2Collections, s.TrackChanges,
                s.IoWriteMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.ManagedLiveMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.NativeMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.Windows));
        }

        return text.ToString();
    }

    // Отчёт и ряд измерений лежат в %AppData%\\Lumisense\\diagnostics, отдельно от журнала.
    public static string Save(string report, IReadOnlyList<ResourceSample> samples)
    {
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumisense", "diagnostics");
        Directory.CreateDirectory(directory);
        string stem = Path.Combine(directory, "diagnostics_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
        File.WriteAllText(stem + ".txt", report, Encoding.UTF8);
        File.WriteAllText(stem + ".csv", BuildCsv(samples), Encoding.UTF8);
        return directory;
    }
}

// Подвисания интерфейса: средняя нагрузка процессора прячет микрофризы, поэтому отдельно считаем, насколько позже срабатывал
// таймер на потоке UI. Время в отчёте идёт от начала замера, чтобы по периоду (раз в секунду, раз в 30 секунд) найти причину.
internal sealed record UiHitchSummary(int Count, int OverHundred, double MaxMs, IReadOnlyList<(double AtSeconds, double Ms)> Worst, string? ThreadLoad = null)
{
    public string Describe()
    {
        if (Count == 0)
            return LocalizationService.Format("Подвисания интерфейса: задержек дольше {0} мс не было", UiHitchMonitor.ThresholdMs) + Environment.NewLine + ThreadLoad;

        var text = new StringBuilder();
        text.AppendLine(LocalizationService.Format("Подвисания интерфейса (задержка дольше {0} мс): {1}, из них дольше 100 мс: {2}, максимум {3} мс",
            UiHitchMonitor.ThresholdMs, Count, OverHundred, Math.Round(MaxMs)));
        text.AppendLine(LocalizationService.Format("Самые долгие (секунда замера — задержка): {0}",
            string.Join("; ", Worst.Select(item => LocalizationService.Format("{0} с — {1} мс", Math.Round(item.AtSeconds), Math.Round(item.Ms))))));
        text.Append(ThreadLoad);
        return text.ToString();
    }
}

internal sealed class UiHitchMonitor : IDisposable
{
    public const double ThresholdMs = 40;
    private const double TickMs = 20;
    private const int WorstShown = 12;
    private const int MaxStored = 500;

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(TickMs) };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<(double AtSeconds, double Ms)> _hitches = new();
    private double _lastMs;
    private int _count, _overHundred;
    private double _maxMs;

    // Нагрузка по потокам процесса за время работы монитора: показывает, кто тратит процессор (UI, отрисовка, звук, фоновые задачи).
    private readonly uint _uiThreadId = GetCurrentThreadId();
    private readonly Dictionary<int, TimeSpan> _threadStart = ReadThreads();

    // Частота кадров WPF за замер: на мониторе 120–240 Гц элементы без ограничения кадров перерисовываются вдвое-втрое чаще.
    private int _frames;
    private readonly long _ticksAtStart = FrameClock.Ticks;
    private TimeSpan _lastFrame = TimeSpan.MinValue;

    private void OnFrame(object? sender, EventArgs e)
    {
        TimeSpan time = ((System.Windows.Media.RenderingEventArgs)e).RenderingTime;
        if (time == _lastFrame) return;

        _lastFrame = time;
        _frames++;
    }

    public UiHitchMonitor()
    {
        _lastMs = _clock.Elapsed.TotalMilliseconds;
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        System.Windows.Media.CompositionTarget.Rendering += OnFrame;
    }

    private void OnTick()
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        double late = now - _lastMs - TickMs;
        _lastMs = now;
        if (late < ThresholdMs) return;

        _count++;
        if (late >= 100) _overHundred++;
        if (late > _maxMs) _maxMs = late;
        if (_hitches.Count < MaxStored) _hitches.Add((now / 1000.0, late));
    }

    public UiHitchSummary Summarize()
    {
        var worst = _hitches.OrderByDescending(item => item.Ms).Take(WorstShown).OrderBy(item => item.AtSeconds).ToList();
        return new UiHitchSummary(_count, _overHundred, _maxMs, worst, DescribeThreads());
    }

    private static Dictionary<int, TimeSpan> ReadThreads()
    {
        var result = new Dictionary<int, TimeSpan>();
        try
        {
            using Process process = Process.GetCurrentProcess();
            foreach (ProcessThread thread in process.Threads)
            {
                try { result[thread.Id] = thread.TotalProcessorTime; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException) { }

        return result;
    }

    private string DescribeThreads()
    {
        double seconds = _clock.Elapsed.TotalSeconds;
        if (seconds <= 0) return string.Empty;

        var now = ReadThreads();
        var top = now
            .Select(item => (Id: item.Key, Share: (item.Value - _threadStart.GetValueOrDefault(item.Key)).TotalSeconds / seconds * 100.0))
            .Where(item => item.Share >= 0.5)
            .OrderByDescending(item => item.Share)
            .Take(8)
            .Select(item => LocalizationService.Format("{0}: {1}%",
                item.Id == _uiThreadId ? LocalizationService.Translate("поток интерфейса") : LocalizationService.Format("поток {0}", item.Id),
                Math.Round(item.Share, 1)));

        var text = new StringBuilder();
        text.AppendLine(LocalizationService.Format("Нагрузка по потокам (доля одного ядра): {0}", string.Join("; ", top)));
        text.AppendLine(LocalizationService.Format("Отрисовка WPF: уровень {0}, кадров в секунду: {1}, общих тиков анимаций в секунду: {2}",
            System.Windows.Media.RenderCapability.Tier >> 16, Math.Round(_frames / seconds), Math.Round((FrameClock.Ticks - _ticksAtStart) / seconds)));
        return text.ToString();
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    public void Dispose()
    {
        _timer.Stop();
        System.Windows.Media.CompositionTarget.Rendering -= OnFrame;
    }
}

// Одна проверка: измеряет ресурсы заданное время и по желанию сама переключает треки, чтобы набрать много смен без участия человека.
internal sealed class ResourceSession
{
    public required string Title { get; init; }
    public required TimeSpan Duration { get; init; }
    public required TimeSpan SampleInterval { get; init; }
    public TimeSpan NextTrackInterval { get; init; } = TimeSpan.Zero;
    public double WarmupMinutes { get; init; }
    public bool LoadMode { get; init; }

    // Следить за вводом пользователя (мышь, клавиатура) и считать, сколько раз он случился за время замера.
    public bool TrackUserInput { get; init; }

    public int InputDetections { get; private set; }

    // Считать подвисания UI-потока за время замера (создаётся на потоке интерфейса, поэтому включается только из окна диагностики).
    public bool TrackUiHitches { get; init; }

    public UiHitchSummary? Hitches { get; private set; }

    // Если задано, TrackChanges считает реальные смены трека (путь изменился), а не запросы «Далее»; запросы идут в NextTrackRequests.
    public Func<string?>? CurrentTrack { get; init; }

    public int NextTrackRequests { get; private set; }

    // Полная сборка мусора перед измерением раз в этот интервал: так «живая» куча в ряду не включает несобранный мусор.
    public TimeSpan ForceGcInterval { get; init; } = TimeSpan.Zero;

    public async Task<IReadOnlyList<ResourceSample>> RunAsync(
        Action? nextTrack, IProgress<(double Fraction, ResourceSample Last)>? progress, CancellationToken token)
    {
        var samples = new List<ResourceSample>();
        using var sampler = new ResourceSampler();
        var clock = Stopwatch.StartNew();
        TimeSpan nextSample = TimeSpan.Zero;
        TimeSpan nextSwitch = NextTrackInterval > TimeSpan.Zero ? NextTrackInterval : TimeSpan.MaxValue;
        int trackChanges = 0;
        NextTrackRequests = 0;
        string? lastTrack = CurrentTrack?.Invoke();
        TimeSpan nextGc = ForceGcInterval > TimeSpan.Zero ? ForceGcInterval : TimeSpan.MaxValue;
        uint lastInput = TrackUserInput ? UserInputMonitor.LastInputTick() : 0u;
        InputDetections = 0;
        Hitches = null;
        using UiHitchMonitor? hitchMonitor = TrackUiHitches ? new UiHitchMonitor() : null;

        try
        {
            while (clock.Elapsed < Duration)
            {
                token.ThrowIfCancellationRequested();

                if (TrackUserInput)
                {
                    uint input = UserInputMonitor.LastInputTick();
                    if (input != lastInput && lastInput != 0u) InputDetections++;
                    lastInput = input;
                }

                if (clock.Elapsed >= nextSwitch)
                {
                    nextTrack?.Invoke();
                    NextTrackRequests++;
                    if (CurrentTrack is null) trackChanges++;
                    nextSwitch += NextTrackInterval;
                }

                if (CurrentTrack is not null)
                {
                    string? track = CurrentTrack();
                    if (track is not null && !string.Equals(track, lastTrack, StringComparison.OrdinalIgnoreCase)) trackChanges++;
                    if (track is not null) lastTrack = track;
                }

                if (clock.Elapsed >= nextSample)
                {
                    bool forceGc = clock.Elapsed >= nextGc;
                    if (forceGc)
                    {
                        while (nextGc <= clock.Elapsed) nextGc += ForceGcInterval;
                    }

                    ResourceSample sample = sampler.Read(trackChanges, forceGc);
                    samples.Add(sample);
                    progress?.Report((Math.Min(1.0, clock.Elapsed / Duration), sample));
                    nextSample += SampleInterval;
                }

                await Task.Delay(250, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Остановка пользователем: возвращаем то, что успели измерить.
        }

        Hitches = hitchMonitor?.Summarize();
        return samples;
    }
}

// Постоянное лёгкое наблюдение: одно измерение в минуту (доли миллисекунды), последние сутки в памяти. Если за долгую работу
// память или число объектов заметно растёт, об этом пишется предупреждение в журнал; сам плеер при этом ничего не меняет.
internal sealed class ResourceWatchdog : IDisposable
{
    private const int MaxSamples = 24 * 60;
    private const double WarmupMinutes = 30;
    private static readonly TimeSpan WarnInterval = TimeSpan.FromHours(1);

    private readonly ResourceSampler _sampler = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly List<ResourceSample> _samples = new();
    private DateTime _lastWarningUtc = DateTime.MinValue;
    private int _trackChanges;

    internal void RecordTrackChange() => _trackChanges++;

    internal static bool SummaryDue(double previousMinute, double minute) =>
        (int)(minute / 15) > (int)(previousMinute / 15);

    internal static string FormatSummary(ResourceSample sample, bool exiting)
    {
        string reason = exiting ? "выход" : "периодическая";
        return $"Сводка ресурсов ({reason}): {sample.Minute:0.##} мин, смен трека {sample.TrackChanges}, " +
            $"CPU за интервал {sample.CpuPercentOfOneCore / Environment.ProcessorCount:0.##}%, " +
            $"частная память {sample.PrivateMiB:0.#} МиБ, рабочий набор {sample.WorkingSetMiB:0.#} МиБ, " +
            $"куча .NET {sample.ManagedMiB:0.#} МиБ, вне GC (оценка) {sample.NativeMiB:0.#} МиБ, " +
            $"обложки в кэше тегов {TrackTagCache.CachedArtworkBytes / 1048576d:0.#} МиБ, " +
            $"дескрипторов {sample.Handles}, потоков {sample.Threads}, GDI {sample.GdiObjects}, USER {sample.UserObjects}, " +
            $"окон {sample.Windows}, сборок Gen2 {sample.Gen2Collections}";
    }

    public static ResourceWatchdog? Current { get; private set; }

    public static void Start()
    {
        Current ??= new ResourceWatchdog();
        Current._timer.Start();
    }

    // Остановка по выключенной настройке: наблюдение и накопленные замеры сбрасываются, окно диагностики это учитывает (Current == null).
    public static void Stop(bool exiting = false)
    {
        if (Current is not { } watchdog) return;
        Current = null;
        using (watchdog)
        {
            if (!exiting) return;
            try
            {
                Logger.Info(FormatSummary(watchdog._sampler.Read(watchdog._trackChanges), exiting: true));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Недоступный счётчик Windows не должен прервать сохранение сеанса.
                Logger.Warn($"Не удалось записать сводку ресурсов при выходе: {ex.Message}");
            }
        }
    }

    private ResourceWatchdog()
    {
        _timer.Tick += (_, _) => Tick();
        _samples.Add(_sampler.Read(0));
    }

    public IReadOnlyList<ResourceSample> Samples
    {
        get
        {
            lock (_samples) return _samples.ToList();
        }
    }

    public ResourceSample Latest()
    {
        lock (_samples) return _samples[^1];
    }

    private void Tick()
    {
        ResourceSample sample = _sampler.Read(_trackChanges);
        if (SummaryDue(Latest().Minute, sample.Minute))
            Logger.Info(FormatSummary(sample, exiting: false));
        lock (_samples)
        {
            _samples.Add(sample);
            if (_samples.Count > MaxSamples) _samples.RemoveRange(0, _samples.Count - MaxSamples);
        }

        if (DateTime.UtcNow - _lastWarningUtc < WarnInterval) return;

        ResourceAssessment assessment = ResourceTrend.Assess(ResourceTrend.Summarize(Samples, WarmupMinutes));
        if (assessment.Verdict != ResourceVerdict.SuspectedLeak) return;

        _lastWarningUtc = DateTime.UtcNow;
        // Состав на момент предупреждения подсказывает, что именно растёт (потоки, окна, GDI/USER-объекты или только дескрипторы).
        Logger.Warn("Наблюдение за ресурсами: возможна утечка. " + string.Join("; ", assessment.Reasons)
            + $" (сейчас: нативная оценка {sample.NativeMiB:0.#} МиБ, управляемая куча {sample.ManagedMiB:0.#} МиБ, "
            + $"обложки в кэше тегов {TrackTagCache.CachedArtworkBytes / 1048576d:0.#} МиБ, "
            + $"дескрипторов {sample.Handles}, потоков {sample.Threads}, GDI {sample.GdiObjects}, USER {sample.UserObjects}, окон {sample.Windows})");
    }

    public void Dispose()
    {
        _timer.Stop();
        _sampler.Dispose();
    }
}
