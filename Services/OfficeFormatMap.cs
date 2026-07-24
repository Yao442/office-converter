namespace OfficeConverter.Services;

/// <summary>Maps legacy Microsoft Office binary extensions to their modern OOXML equivalents.</summary>
public static class OfficeFormatMap
{
    private static readonly Dictionary<string, string> LegacyToModern = new(StringComparer.OrdinalIgnoreCase)
    {
        [".doc"] = "docx",
        [".dot"] = "dotx",
        [".xls"] = "xlsx",
        [".xlt"] = "xltx",
        [".ppt"] = "pptx",
        [".pot"] = "potx",
        [".pps"] = "ppsx",
        [".rtf"] = "docx",
    };

    public static bool TryGetTargetFormat(string extension, out string targetFormat)
        => LegacyToModern.TryGetValue(extension, out targetFormat!);

    public static IReadOnlyCollection<string> SupportedExtensions => LegacyToModern.Keys;
}
