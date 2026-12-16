namespace Lumisense;

// Запрос, набранный не в той раскладке («ljcnegyjcnm» вместо «доступность»): переводит его в другую раскладку,
// чтобы поиск в настройках находил пункт в любом случае.
internal static class KeyboardLayoutText
{
    private const string English = "qwertyuiop[]asdfghjkl;'zxcvbnm,./`";
    private const string Russian = "йцукенгшщзхъфывапролджэячсмитьбю.ё";

    public static string EnglishToRussian(string text) => Convert(text, English, Russian);

    public static string RussianToEnglish(string text) => Convert(text, Russian, English);

    private static string Convert(string text, string from, string to)
    {
        char[] result = text.ToCharArray();
        for (int i = 0; i < result.Length; i++)
        {
            int index = from.IndexOf(char.ToLowerInvariant(result[i]));
            if (index >= 0) result[i] = to[index];
        }

        return new string(result);
    }
}
