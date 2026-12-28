namespace Lumisense;

// Источник, который несколько раз подряд не ответил, на время выпадает из опроса: иначе каждая смена трека ждёт его таймаут.
internal static class LyricsSourceHealth
{
    internal const string Itunes = "iTunes Search";

    internal static bool IsRejection(Exception ex) =>
        ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests };

    private const int FailuresBeforePause = 3;
    private static readonly int[] PauseMinutes = [2, 5, 10, 15];
    private static readonly Dictionary<string, (int Failures, int Pauses, long PausedUntil)> State = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    // Каждая следующая пауза подряд длиннее предыдущей, потолок последнего значения.
    internal static TimeSpan PauseFor(int pauseNumber) =>
        TimeSpan.FromMinutes(PauseMinutes[Math.Clamp(pauseNumber, 0, PauseMinutes.Length - 1)]);

    public static bool IsPaused(string source)
    {
        lock (Gate) return State.TryGetValue(source, out var state) && state.PausedUntil > Environment.TickCount64;
    }

    public static void Success(string source)
    {
        lock (Gate) State.Remove(source);
    }

    // После паузы хватает одного нового сбоя, чтобы источник снова ушёл на паузу, уже на более долгую.
    public static void Failure(string source, bool pauseImmediately = false)
    {
        TimeSpan pause = TimeSpan.Zero;
        lock (Gate)
        {
            State.TryGetValue(source, out var state);
            if (state.PausedUntil > Environment.TickCount64) return;
            int failures = pauseImmediately ? FailuresBeforePause : state.Failures + 1;
            int pauses = state.Pauses;
            long pausedUntil = 0;
            if (failures >= FailuresBeforePause)
            {
                pause = PauseFor(pauses);
                pausedUntil = Environment.TickCount64 + (long)pause.TotalMilliseconds;
                pauses++;
            }

            State[source] = (failures, pauses, pausedUntil);
        }

        if (pause > TimeSpan.Zero) Logger.Info($"Источник {source} не отвечает: опрос приостановлен на {pause.TotalMinutes:0} мин");
    }
}
