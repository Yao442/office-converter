using System.Diagnostics;

namespace OfficeConverter.Services;

public class LibreOfficeNotFoundException : Exception
{
    public LibreOfficeNotFoundException(string message) : base(message) { }
}

public class ConversionFailedException : Exception
{
    public ConversionFailedException(string message) : base(message) { }
}

/// <summary>
/// Wraps LibreOffice's headless CLI (soffice --convert-to) to convert legacy Office
/// documents to their modern OOXML equivalents. Each conversion gets its own scratch
/// LibreOffice user profile so concurrent conversions don't contend for the same
/// profile lock, and overall concurrency is capped since headless soffice instances
/// are heavy.
/// </summary>
public sealed class LibreOfficeEngine
{
    private readonly string _contentRoot;
    private readonly string? _configuredExecutablePath;
    private readonly ILogger<LibreOfficeEngine> _logger;
    private readonly SemaphoreSlim _concurrencyLimiter;
    private readonly Lazy<string> _sofficePath;
    private readonly TimeSpan _conversionTimeout;

    public LibreOfficeEngine(
        string contentRoot,
        string? configuredExecutablePath,
        int maxConcurrency,
        TimeSpan conversionTimeout,
        ILogger<LibreOfficeEngine> logger)
    {
        _logger = logger;
        _contentRoot = contentRoot;
        _configuredExecutablePath = configuredExecutablePath;
        _sofficePath = new Lazy<string>(ResolveSofficePath);
        if (maxConcurrency < 1) maxConcurrency = 1;
        _concurrencyLimiter = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        _conversionTimeout = conversionTimeout > TimeSpan.Zero
            ? conversionTimeout
            : TimeSpan.FromMinutes(3);
    }

    public bool IsAvailable
    {
        get
        {
            try { _ = _sofficePath.Value; return true; }
            catch (LibreOfficeNotFoundException) { return false; }
        }
    }

    private string ResolveSofficePath()
    {
        if (!string.IsNullOrWhiteSpace(_configuredExecutablePath)
            && File.Exists(_configuredExecutablePath))
            return _configuredExecutablePath;

        string[] candidates =
        [
            Path.Combine(_contentRoot, "libreoffice", "program", "soffice.exe"),
            @"C:\Program Files\LibreOffice\program\soffice.exe",
            @"C:\Program Files (x86)\LibreOffice\program\soffice.exe",
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        throw new LibreOfficeNotFoundException(
            "Could not locate soffice.exe. Install LibreOffice or set LibreOffice:ExecutablePath in appsettings.json.");
    }

    /// <summary>
    /// Converts a single file to the given target format (e.g. "docx"). Returns the full
    /// path to the converted file. The input file must already sit in its own scratch
    /// directory; the converted output is written alongside it.
    /// </summary>
    public async Task<string> ConvertAsync(string inputFilePath, string targetFormat, CancellationToken cancellationToken)
        => (await ConvertBatchAsync([inputFilePath], targetFormat, cancellationToken))[0];

    /// <summary>Converts files sharing one target format in a single LibreOffice process.</summary>
    public async Task<IReadOnlyList<string>> ConvertBatchAsync(
        IReadOnlyList<string> inputFilePaths,
        string targetFormat,
        CancellationToken cancellationToken)
    {
        if (inputFilePaths.Count == 0)
            return [];
        var soffice = _sofficePath.Value;
        var outputDir = Path.GetDirectoryName(inputFilePaths[0])!;
        if (inputFilePaths.Any(path =>
                !string.Equals(Path.GetDirectoryName(path), outputDir, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Batch conversion inputs must share an output directory.", nameof(inputFilePaths));
        var profileDir = Path.Combine(Path.GetTempPath(), "OfficeConverter-profiles", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profileDir);
        await WriteHardenedUserProfileAsync(profileDir, cancellationToken);

        try
        {
            await _concurrencyLimiter.WaitAsync(cancellationToken);
            try
            {
                var profileUri = new Uri(profileDir).AbsoluteUri;
                var startInfo = new ProcessStartInfo
                {
                    FileName = soffice,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add("--norestore");
                startInfo.ArgumentList.Add($"-env:UserInstallation={profileUri}");
                startInfo.ArgumentList.Add("--convert-to");
                startInfo.ArgumentList.Add(targetFormat);
                startInfo.ArgumentList.Add("--outdir");
                startInfo.ArgumentList.Add(outputDir);
                foreach (var inputFilePath in inputFilePaths)
                    startInfo.ArgumentList.Add(inputFilePath);

                using var process = new Process { StartInfo = startInfo };
                process.Start();

                var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_conversionTimeout);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    await TryKillAndWaitAsync(process);
                    // Drain stdout/stderr to release pipe handles; the process is dead so
                    // these will complete quickly or throw — either way we clean up.
                    try { await stdOutTask; } catch { /* process killed */ }
                    try { await stdErrTask; } catch { /* process killed */ }
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new ConversionFailedException($"Conversion timed out after {_conversionTimeout.TotalMinutes} minutes.");
                }

                var stdOut = await stdOutTask;
                var stdErr = await stdErrTask;

                if (process.ExitCode != 0)
                {
                    _logger.LogWarning("soffice exited with code {Code}. stdout: {StdOut} stderr: {StdErr}",
                        process.ExitCode, stdOut, stdErr);
                    throw new ConversionFailedException($"LibreOffice conversion failed (exit code {process.ExitCode}).");
                }

                var expectedOutputs = inputFilePaths
                    .Select(path => Path.Combine(
                        outputDir,
                        Path.GetFileNameWithoutExtension(path) + "." + targetFormat))
                    .ToArray();
                if (expectedOutputs.Any(path => !File.Exists(path)))
                {
                    _logger.LogWarning(
                        "One or more expected outputs were not produced. stdout: {StdOut} stderr: {StdErr}",
                        stdOut, stdErr);
                    throw new ConversionFailedException(
                        "Conversion completed but one or more output files were not produced.");
                }

                return expectedOutputs;
            }
            finally
            {
                _concurrencyLimiter.Release();
            }
        }
        finally
        {
            TryDeleteDirectory(profileDir);
        }
    }

    /// <summary>
    /// Seeds a fresh LibreOffice user profile with macro security locked to "never run".
    /// Uploaded documents are untrusted; without this, an embedded AutoOpen/AutoExec
    /// macro in a crafted .doc/.xls/.ppt could execute as soon as soffice loads it.
    /// </summary>
    private static async Task WriteHardenedUserProfileAsync(string profileDir, CancellationToken cancellationToken)
    {
        var userDir = Path.Combine(profileDir, "user");
        Directory.CreateDirectory(userDir);

        const string registryXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <oor:items xmlns:oor="http://openoffice.org/2001/registry" xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
             <item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop></item>
             <item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop></item>
            </oor:items>
            """;

        await File.WriteAllTextAsync(Path.Combine(userDir, "registrymodifications.xcu"), registryXml, cancellationToken);
    }

    private async Task TryKillAndWaitAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var killTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(killTimeout.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to kill or wait for soffice process {ProcessId}.", process.Id);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best effort cleanup */ }
    }
}
