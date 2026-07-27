using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OfficeConverter.Services;
using Xunit;

namespace OfficeConverter.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "OfficeConverter-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LocalAdminProvisioning_WorksWithEmptyDataDirectory()
    {
        var sessions = new AdminSessionVersionService();
        var service = new LocalAdminService(
            Configuration(),
            Environment(),
            NullLogger<LocalAdminService>.Instance,
            sessions);

        await service.EnsureProvisionedAsync(CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_root, "data", "local-admin.json")));
        var noticePath = Path.Combine(_root, "data", "local-admin-initial-password.txt");
        Assert.True(File.Exists(noticePath));
        var passwordLine = (await File.ReadAllLinesAsync(noticePath))
            .Single(line => line.StartsWith("Password: ", StringComparison.Ordinal));
        var initialPassword = passwordLine["Password: ".Length..];
        Assert.True(await service.VerifyPasswordAsync(
            service.Username,
            initialPassword,
            CancellationToken.None));

        var issuedVersion = sessions.Current;
        await service.ChangePasswordAsync("a-new-break-glass-password", CancellationToken.None);
        Assert.NotEqual(issuedVersion, sessions.Current);
        Assert.False(File.Exists(noticePath));
        Assert.True(await service.VerifyPasswordAsync(
            service.Username,
            "a-new-break-glass-password",
            CancellationToken.None));
    }

    [Fact]
    public async Task RuntimeSettings_FirstAndSubsequentWritesAreAtomic()
    {
        var service = new RuntimeSettingsService(Environment(), Configuration());

        await service.SaveBannerMessageAsync("first", CancellationToken.None);
        await service.SaveBannerMessageAsync("second", CancellationToken.None);

        Assert.Equal("second", await service.GetBannerMessageAsync(CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(_root, "data", "runtime-settings.json")));
    }

    [Fact]
    public void InvalidatingAdminSessionsRejectsPreviouslyIssuedVersion()
    {
        var sessions = new AdminSessionVersionService();
        var identity = new System.Security.Claims.ClaimsIdentity();
        identity.AddClaim(new(AdminSessionVersionService.ClaimType, sessions.Current));
        var principal = new System.Security.Claims.ClaimsPrincipal(identity);

        Assert.True(sessions.IsCurrent(principal));
        var captured = sessions.Capture();
        sessions.InvalidateAll();
        Assert.False(sessions.IsCurrent(principal));
        Assert.False(sessions.TryIssue(captured, out _));
    }

    [Fact]
    public async Task WorkerProtocol_RoundTripsBoundedMessages()
    {
        var request = new ConversionWorkerRequest(
            "convert",
            [Path.Combine(_root, "job", "input.doc")],
            "docx");
        await using var stream = new MemoryStream();

        await ConversionWorkerProtocol.WriteAsync(stream, request, CancellationToken.None);
        stream.Position = 0;
        var restored = await ConversionWorkerProtocol.ReadAsync<ConversionWorkerRequest>(
            stream,
            CancellationToken.None);

        Assert.Equal(request.Operation, restored.Operation);
        Assert.Equal(request.TargetFormat, restored.TargetFormat);
        Assert.Equal(request.InputPaths, restored.InputPaths);
    }

    [Fact]
    public async Task WorkerProtocol_RejectsOversizedMessages()
    {
        var request = new ConversionWorkerRequest(
            "convert",
            [new string('a', ConversionWorkerProtocol.MaximumMessageBytes)],
            "docx");
        await using var stream = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ConversionWorkerProtocol.WriteAsync(stream, request, CancellationToken.None));
    }

    [Fact]
    public async Task WorkerProtocol_RejectsTruncatedBinaryPayloads()
    {
        await using var source = new MemoryStream([1, 2, 3]);
        await using var destination = new MemoryStream();

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ConversionWorkerProtocol.CopyExactlyAsync(
                source,
                destination,
                4,
                CancellationToken.None));
    }

    [Fact]
    public void ConversionResultsRemainInsideProtectedDataDirectory()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:DataDirectory"] = "protected-data",
                ["ConversionQueue:ResultsDirectory"] = Path.Combine(_root, "unsafe-override"),
            })
            .Build();

        var results = new ConversionResultsDirectory(configuration, Environment());

        Assert.Equal(
            Path.Combine(_root, "protected-data", "results"),
            results.Root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private IConfiguration Configuration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:DataDirectory"] = "data",
            })
            .Build();

    private TestHostEnvironment Environment() => new()
    {
        ContentRootPath = _root,
        ContentRootFileProvider = new NullFileProvider(),
    };

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "OfficeConverter.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
