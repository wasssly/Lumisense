namespace Lumisense;

// Какие версии предлагать при проверке обновлений. Значение берётся из AppSettings.IncludeBetaUpdates при старте и при
// переключении на странице «Обновления»; статическое, потому что проверку создают несколько мест (UpdateChecker,
// страницы настроек, окно обновления) без доступа к настройкам.
internal static class UpdateChannel
{
    public static volatile bool IncludeBeta;
}
