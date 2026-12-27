namespace MiniErp.Platform.Printing;

/// <summary>
/// The languages a document can be printed in, as ISO 639-1 codes. BC: Language Code. A customer without one gets
/// documents in <see cref="Default"/>. A new language is added here and to the texts of every printed document.
/// </summary>
public static class DocumentLanguages
{
    /// <summary>Serbian, in Latin script.</summary>
    public const string Serbian = "sr";

    public const string English = "en";

    public const string Default = Serbian;

    public const int MaxLength = 10;

    public static readonly IReadOnlyList<string> All = [Serbian, English];
}
