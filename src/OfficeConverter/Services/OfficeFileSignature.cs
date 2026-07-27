namespace OfficeConverter.Services;

/// <summary>
/// Verifies uploaded file content uses a container supported by the requested conversion.
/// The extension alone is an untrusted, attacker-controlled string; LibreOffice sniffs
/// real file content and will happily parse whatever format it recognizes regardless of
/// the name it was given, so this check exists to fail fast and loud on obvious spoofing
/// rather than silently handing unexpected input to the converter.
/// </summary>
public static class OfficeFileSignature
{
    private static readonly byte[] OleCompoundFileSignature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static readonly byte[] RtfSignature = "{\\rtf"u8.ToArray();

    public static bool MatchesSupportedContainer(string extension, ReadOnlySpan<byte> header)
    {
        if (string.Equals(extension, ".rtf", StringComparison.OrdinalIgnoreCase))
            return StartsWith(header, RtfSignature);

        // These formats share the OLE compound-file signature. Determining the precise
        // application format requires parsing the compound-file directory, so LibreOffice
        // performs final content detection after this inexpensive container-level check.
        return StartsWith(header, OleCompoundFileSignature);
    }

    private static bool StartsWith(ReadOnlySpan<byte> header, ReadOnlySpan<byte> signature)
        => header.Length >= signature.Length && header[..signature.Length].SequenceEqual(signature);
}
