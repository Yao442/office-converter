namespace OfficeConverter.Services;

public sealed class ConversionResultsDirectory
{
    public ConversionResultsDirectory(IConfiguration configuration, IHostEnvironment environment)
    {
        var configuredData = configuration["Server:DataDirectory"] ?? "data";
        var dataRoot = Path.GetFullPath(
            Path.IsPathRooted(configuredData)
                ? configuredData
                : Path.Combine(environment.ContentRootPath, configuredData));
        Root = Path.Combine(dataRoot, "results");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
}
