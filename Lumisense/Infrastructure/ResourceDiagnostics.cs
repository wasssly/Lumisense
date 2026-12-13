using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace Lumisense;

// Встроенная проверка ресурсов самого плеера: нагрузка процессора, память, дескрипторы, GDI- и USER-объекты, сборки мусора.
// Ничего не отправляет по сети и не меняет поведение плеера; данные живут в памяти, а отчёт сохраняется только по кнопке.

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
    double IoWriteMiB = 0);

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
    double DiskWrittenKiB = 0);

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

    public ResourceSample Read(int trackChanges)
    {
        _process.Refresh();
        double seconds = _clock.Elapsed.TotalSeconds;
        TimeSpan cpu = _process.TotalProcessorTime;
        double cpuPercent = seconds > _lastSeconds ? (cpu - _lastCpu).TotalSeconds / (seconds - _lastSeconds) * 100.0 : 0.0;
        _lastCpu = cpu;
        _lastSeconds = seconds;

        IntPtr handle = _process.Handle;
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
            ReadIoWriteMiB(handle));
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
            Math.Max(0.0, (samples[^1].IoWriteMiB - samples[0].IoWriteMiB) * 1024.0));
    }

    public static ResourceAssessment Assess(ResourceSummary summary)
    {
        if (!summary.TrendReliable)
            return new ResourceAssessment(ResourceVerdict.NotEnoughData, Array.Empty<string>());

        var reasons = new List<string>();
        if (summary.PrivateSlopePerHour > PrivateSlopeLimitMiBPerHour && summary.PrivateGrowthMiB > PrivateGrowthLimitMiB)
            reasons.Add(LocalizationService.Format("Закрытая память растёт на {0} МиБ в час", Format(summary.PrivateSlopePerHour)));
        if (summary.HandlesSlopePerHour > HandlesSlopeLimit && summary.HandlesGrowth > HandlesGrowthLimit)
            reasons.Add(LocalizationService.Format("Число дескрипторов растёт на {0} в час", Format(summary.HandlesSlopePerHour)));
        if (summary.GdiSlopePerHour > GdiSlopeLimit && summary.GdiGrowth > GdiGrowthLimit)
            reasons.Add(LocalizationService.Format("Число GDI-объектов растёт на {0} в час", Format(summary.GdiSlopePerHour)));
        if (summary.UserSlopePerHour > UserSlopeLimit && summary.UserGrowth > UserGrowthLimit)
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
        text.AppendLine(LocalizationService.Format("Дескрипторы: {0}, потоки: {1}, GDI-объекты: {2}, USER-объекты: {3}",
            summary.Handles, summary.Threads, summary.GdiObjects, summary.UserObjects));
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
        text.AppendLine("Minute,CpuPercentOfOneCore,PrivateMiB,WorkingSetMiB,ManagedMiB,Handles,Threads,GdiObjects,UserObjects,Gen2Collections,TrackChanges");
        foreach (ResourceSample s in samples)
        {
            text.AppendLine(string.Join(",",
                s.Minute.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                s.CpuPercentOfOneCore.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                s.PrivateMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.WorkingSetMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.ManagedMiB.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
                s.Handles, s.Threads, s.GdiObjects, s.UserObjects, s.Gen2Collections, s.TrackChanges));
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

    public async Task<IReadOnlyList<ResourceSample>> RunAsync(
        Action? nextTrack, IProgress<(double Fraction, ResourceSample Last)>? progress, CancellationToken token)
    {
        var samples = new List<ResourceSample>();
        using var sampler = new ResourceSampler();
        var clock = Stopwatch.StartNew();
        TimeSpan nextSample = TimeSpan.Zero;
        TimeSpan nextSwitch = NextTrackInterval > TimeSpan.Zero ? NextTrackInterval : TimeSpan.MaxValue;
        int trackChanges = 0;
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
                    trackChanges++;
                    nextSwitch += NextTrackInterval;
                }

                if (clock.Elapsed >= nextSample)
                {
                    ResourceSample sample = sampler.Read(trackChanges);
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

    public static ResourceWatchdog? Current { get; private set; }

    public static void Start()
    {
        Current ??= new ResourceWatchdog();
        Current._timer.Start();
    }

    // Остановка по выключенной настройке: наблюдение и накопленные замеры сбрасываются, окно диагностики это учитывает (Current == null).
    public static void Stop()
    {
        Current?.Dispose();
        Current = null;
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
        ResourceSample sample = _sampler.Read(0);
        lock (_samples)
        {
            _samples.Add(sample);
            if (_samples.Count > MaxSamples) _samples.RemoveRange(0, _samples.Count - MaxSamples);
        }

        if (DateTime.UtcNow - _lastWarningUtc < WarnInterval) return;

        ResourceAssessment assessment = ResourceTrend.Assess(ResourceTrend.Summarize(Samples, WarmupMinutes));
        if (assessment.Verdict != ResourceVerdict.SuspectedLeak) return;

        _lastWarningUtc = DateTime.UtcNow;
        Logger.Warn("Наблюдение за ресурсами: возможна утечка. " + string.Join("; ", assessment.Reasons));
    }

    public void Dispose()
    {
        _timer.Stop();
        _sampler.Dispose();
    }
}
