using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

/// <summary>Application-authored copy with untranslated, separately typed substitution values.</summary>
public sealed record UiMessage(string Key, object?[] Args)
{
    public static UiMessage L(string key, params object?[] args) => new(key, args);

    internal T WithDisplayMessage<T>(T exception) where T : Exception
    {
        exception.Data[typeof(UiMessage)] = this;
        return exception;
    }

    public static UiMessage? FromException(Exception exception) => exception.Data[typeof(UiMessage)] as UiMessage;
}

public static class UiStrings
{
    public const string Chinese = "zh-Hans";
    public const string English = "en";
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<string>>> Embedded = new(Load);

    // Use the Windows display language (.NET UI culture), not date or number formatting.
    internal static string SystemLanguage => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? Chinese : English;

    public static bool IsSupported(string? language) => language is Chinese or English;
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Catalog => Embedded.Value;

    public static string Render(object? value, string language = Chinese)
    {
        if (value is not UiMessage message)
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (!Catalog.TryGetValue(message.Key, out var texts))
            return message.Key;
        return string.Format(CultureInfo.InvariantCulture, texts[language == English ? 1 : 0],
            message.Args.Select(arg => (object)Render(arg, language)).ToArray());
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Load()
    {
        using Stream stream = typeof(UiStrings).Assembly.GetManifestResourceStream("MoodleCourseDownloader.UiStrings.json")
            ?? throw new InvalidOperationException("The embedded interface catalog is missing.");
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream)
            ?? throw new InvalidOperationException("The embedded interface catalog is invalid.");
        return new ReadOnlyDictionary<string, IReadOnlyList<string>>(parsed.ToDictionary(
            pair => pair.Key, pair => (IReadOnlyList<string>)Array.AsReadOnly(pair.Value), StringComparer.Ordinal));
    }
}
