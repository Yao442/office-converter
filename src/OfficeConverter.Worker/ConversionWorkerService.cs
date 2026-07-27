using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using OfficeConverter.Services;

namespace OfficeConverter.Worker;

public sealed class ConversionWorkerService : BackgroundService
{
    private const long MaximumInputFileBytes = 50 * 1024 * 1024;
    private const long MaximumInputBatchBytes = 200 * 1024 * 1024;
    private static readonly HashSet<string> AllowedTargetFormats =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "docx", "dotx", "xlsx", "xltx", "pptx", "potx", "ppsx",
        };

    private readonly ILogger<ConversionWorkerService> _logger;
    private readonly LibreOfficeEngine _engine;
    private readonly string _workRoot;
    private readonly string _workRootPrefix;
    private readonly PipeSecurity _pipeSecurity;
    private readonly ConcurrentDictionary<int, Task> _connections = new();
    private int _connectionId;

    public ConversionWorkerService(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<ConversionWorkerService> logger,
        ILogger<LibreOfficeEngine> engineLogger)
    {
        _logger = logger;
        var configuredWorkRoot = configuration["Worker:WorkDirectory"] ?? "work";
        _workRoot = Path.GetFullPath(
            Path.IsPathRooted(configuredWorkRoot)
                ? configuredWorkRoot
                : Path.Combine(environment.ContentRootPath, configuredWorkRoot));
        Directory.CreateDirectory(_workRoot);
        if ((File.GetAttributes(_workRoot) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The conversion work directory cannot be a reparse point.");
        _workRootPrefix = _workRoot.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        _engine = new LibreOfficeEngine(
            environment.ContentRootPath,
            configuration["LibreOffice:ExecutablePath"],
            Math.Clamp(configuration.GetValue("LibreOffice:MaxConcurrentConversions", 2), 1, 8),
            TimeSpan.FromMinutes(
                Math.Clamp(configuration.GetValue("LibreOffice:TimeoutMinutes", 3), 1, 30)),
            engineLogger);

        _pipeSecurity = CreatePipeSecurity(
            configuration["Worker:ClientIdentity"]
                ?? throw new InvalidOperationException("Worker:ClientIdentity is required."),
            configuration["Worker:ServerIdentity"]
                ?? $@"NT SERVICE\{configuration["Worker:ServiceName"] ?? "OfficeConverterWorker"}");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Isolated conversion worker listening on pipe {PipeName}.",
            ConversionWorkerProtocol.PipeName);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var pipe = CreatePipe();
                try
                {
                    await pipe.WaitForConnectionAsync(stoppingToken);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }

                var id = Interlocked.Increment(ref _connectionId);
                var task = HandleConnectionAsync(pipe, stoppingToken);
                _connections[id] = task;
                _ = task.ContinueWith(
                    completedTask => _connections.TryRemove(id, out var _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal service shutdown.
        }

        await Task.WhenAll(_connections.Values);
    }

    private NamedPipeServerStream CreatePipe() =>
        NamedPipeServerStreamAcl.Create(
            ConversionWorkerProtocol.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            0,
            0,
            _pipeSecurity);

    private async Task HandleConnectionAsync(
        NamedPipeServerStream pipe,
        CancellationToken stoppingToken)
    {
        await using (pipe)
        {
            try
            {
                var request = await ConversionWorkerProtocol.ReadAsync<ConversionWorkerRequest>(
                    pipe,
                    stoppingToken);
                if (string.Equals(request.Operation, "health", StringComparison.Ordinal))
                {
                    await ConversionWorkerProtocol.WriteAsync(
                        pipe,
                        new ConversionWorkerResponse(
                            true,
                            [],
                            null,
                            _engine.IsAvailable),
                        stoppingToken);
                    return;
                }

                if (!string.Equals(request.Operation, "convert", StringComparison.Ordinal))
                    throw new InvalidDataException("The worker operation is unsupported.");

                var inputs = ValidateRequest(request);
                using var requestCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var disconnectMonitor = MonitorDisconnectAsync(pipe, requestCancellation);
                try
                {
                    var outputs = await _engine.ConvertBatchAsync(
                        inputs,
                        request.TargetFormat!,
                        requestCancellation.Token);
                    requestCancellation.Cancel();
                    await IgnoreCancellationAsync(disconnectMonitor);
                    var outputMetadata = outputs
                        .Select(path => new ConversionWorkerOutput(
                            Path.GetFileName(path),
                            new FileInfo(path).Length))
                        .ToArray();
                    await ConversionWorkerProtocol.WriteAsync(
                        pipe,
                        new ConversionWorkerResponse(
                            true,
                            outputMetadata,
                            null,
                            true),
                        stoppingToken);
                    foreach (var output in outputs)
                    {
                        await using var source = new FileStream(
                            output,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            64 * 1024,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await ConversionWorkerProtocol.CopyExactlyAsync(
                            source,
                            pipe,
                            source.Length,
                            stoppingToken);
                    }
                }
                finally
                {
                    requestCancellation.Cancel();
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                await TryWriteFailureAsync(pipe, ex.Message, _engine.IsAvailable, stoppingToken);
            }
            catch (LibreOfficeNotFoundException ex)
            {
                await TryWriteFailureAsync(pipe, ex.Message, false, stoppingToken);
            }
            catch (ConversionFailedException ex)
            {
                await TryWriteFailureAsync(pipe, ex.Message, true, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (OperationCanceledException)
            {
                // The web request disconnected or cancelled the job.
            }
            catch (IOException)
            {
                // The client disconnected before the response completed.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected isolated conversion-worker failure.");
                await TryWriteFailureAsync(
                    pipe,
                    "An unexpected conversion-worker error occurred.",
                    _engine.IsAvailable,
                    stoppingToken);
            }
        }
    }

    private string[] ValidateRequest(ConversionWorkerRequest request)
    {
        if (request.InputPaths is null || request.InputPaths.Length is < 1 or > 20)
            throw new InvalidDataException("The worker accepts between 1 and 20 input files.");
        if (request.TargetFormat is null || !AllowedTargetFormats.Contains(request.TargetFormat))
            throw new InvalidDataException("The requested output format is unsupported.");

        string? commonDirectory = null;
        var totalBytes = 0L;
        var inputs = new string[request.InputPaths.Length];
        for (var index = 0; index < inputs.Length; index++)
        {
            var path = Path.GetFullPath(request.InputPaths[index]);
            if (!path.StartsWith(_workRootPrefix, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path))
                throw new InvalidDataException("An input path is outside the conversion work directory.");
            var directory = Path.GetDirectoryName(path);
            if (directory is null
                || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse points are not accepted in conversion jobs.");
            var length = new FileInfo(path).Length;
            if (length is <= 0 or > MaximumInputFileBytes)
                throw new InvalidDataException("A worker input has an invalid size.");
            totalBytes += length;
            if (totalBytes > MaximumInputBatchBytes)
                throw new InvalidDataException("The worker input batch is too large.");
            commonDirectory ??= directory;
            if (!string.Equals(commonDirectory, directory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("All inputs must belong to one conversion job.");
            inputs[index] = path;
        }
        return inputs;
    }

    private static async Task MonitorDisconnectAsync(
        NamedPipeServerStream pipe,
        CancellationTokenSource requestCancellation)
    {
        var buffer = new byte[1];
        try
        {
            _ = await pipe.ReadAsync(buffer, requestCancellation.Token);
            requestCancellation.Cancel();
        }
        catch (OperationCanceledException)
        {
            // Conversion completed or the service is stopping.
        }
        catch (IOException)
        {
            requestCancellation.Cancel();
        }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
    }

    private static async Task TryWriteFailureAsync(
        NamedPipeServerStream pipe,
        string error,
        bool engineAvailable,
        CancellationToken cancellationToken)
    {
        if (!pipe.IsConnected)
            return;
        try
        {
            await ConversionWorkerProtocol.WriteAsync(
                pipe,
                new ConversionWorkerResponse(false, [], error, engineAvailable),
                cancellationToken);
        }
        catch (IOException)
        {
            // The client has already disconnected.
        }
    }

    private static PipeSecurity CreatePipeSecurity(
        string clientIdentity,
        string serverIdentity)
    {
        var security = new PipeSecurity();
        AddRule(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        AddRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        AddRule(security, TranslateAccount(clientIdentity));
        AddRule(security, TranslateAccount(serverIdentity));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        return security;
    }

    private static void AddRule(PipeSecurity security, SecurityIdentifier sid) =>
        security.AddAccessRule(new PipeAccessRule(
            sid,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

    private static SecurityIdentifier TranslateAccount(string account) =>
        (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
}
