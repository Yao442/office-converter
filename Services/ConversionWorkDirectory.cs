namespace OfficeConverter.Services;

public sealed class ConversionWorkDirectory
{
    public ConversionWorkDirectory(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration["ConversionQueue:WorkDirectory"] ?? "work";
        Root = Path.GetFullPath(
            Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(environment.ContentRootPath, configured));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
}
