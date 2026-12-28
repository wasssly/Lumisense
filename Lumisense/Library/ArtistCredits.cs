namespace Lumisense;

internal static class ArtistCredits
{
    // В WAV собственные поля RIFF INFO ограничены четырьмя символами.
    private static string LiteralField(ATL.Track track) =>
        string.Equals(System.IO.Path.GetExtension(track.Path), ".wav", StringComparison.OrdinalIgnoreCase)
            ? "info.ILUM" : "LUMISENSE_ARTISTS";

    // Если другой редактор поменял Artist, старая разметка больше не относится к этим именам.
    internal static bool HasLiteralCommas(ATL.Track track) =>
        track.Artist?.Contains(',') == true && track.AdditionalFields.TryGetValue(LiteralField(track), out var saved)
        && string.Equals(saved, track.Artist, StringComparison.Ordinal);

    internal static IEnumerable<string> Split(string credits, bool literalCommas) =>
        credits.Split(literalCommas ? [';'] : [',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .DefaultIfEmpty(string.Empty);

    internal static string ForDisplay(string credits) =>
        credits.Contains(';') ? string.Join(", ", credits.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : credits;

    internal static string Join(IEnumerable<string> names) =>
        string.Join(';', names.Select(name => name.Trim()).Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));

    internal static void Write(ATL.Track track, string artist, bool literalCommas)
    {
        track.Artist = artist;
        if (literalCommas && artist.Contains(','))
            track.AdditionalFields[LiteralField(track)] = artist;
        else
            track.AdditionalFields.Remove(LiteralField(track));
    }
}
