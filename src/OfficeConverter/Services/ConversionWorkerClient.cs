using System.IO.Pipes;

namespace OfficeConverter.Services;

public sealed class LibreOfficeConversionService
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(3);
    private const long MaximumOutputFileBytes = 100 * 1024 * 1024;
    private const long MaximumOutputBatchBytes = 250 * 1024 * 1024;
    private readonly ILogger<LibreOfficeConversionService> _logger;
    private readonly TimeSpan _conversionResponseTimeout;

    public LibreOfficeConversionService(
        IConfiguration configuration,
        ILogger<LibreOfficeConversionService> logger)
    {
        _logger = logger;
        _conversionResponseTimeout = TimeSpan.FromMinutes(
            Math.Clamp(
                configuration.GetValue("ConversionQueue:WorkerResponseTimeoutMinutes", 5),
                1,
                15));
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var exchange = await SendAsync(
                new ConversionWorkerRequest("health", [], null),
                timeout.Token);
            return exchange.Response.EngineAvailable;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The isolated conversion worker health check timed out.");
            return false;
        }
        catch (Exception ex) when (
            ex is IOException
                or TimeoutException
                or UnauthorizedAccessException
                or InvalidDataException)
        {
            _logger.LogWarning(ex, "The isolated conversion worker is unavailable.");
            return false;
        }
    }

    public async Task<IReadOnlyList<string>> ConvertBatchAsync(
        IReadOnlyList<string> inputFilePaths,
        string targetFormat,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_conversionResponseTimeout);
        try
        {
            await using var exchange = await SendAsync(
                new ConversionWorkerRequest("convert", inputFilePaths.ToArray(), targetFormat),
                timeout.Token);
            var response = exchange.Response;
            if (!response.Success)
            {
                if (!response.EngineAvailable)
                    throw new LibreOfficeNotFoundException(
                        response.Error ?? "The isolated conversion engine is unavailable.");
                throw new ConversionFailedException(
                    response.Error ?? "The isolated conversion worker rejected the request.");
            }
            var expectedNames = inputFilePaths
                .Select(path => Path.GetFileNameWithoutExtension(path) + "." + targetFormat)
                .ToArray();
            if (response.Outputs is null
                || response.Outputs.Length != expectedNames.Length
                || response.Outputs.Where((output, index) =>
                        output is null
                        || !string.Equals(output.Name, expectedNames[index], StringComparison.Ordinal)
                        || output.Length is <= 0 or > MaximumOutputFileBytes)
                    .Any()
                || response.Outputs.Sum(output => output.Length) > MaximumOutputBatchBytes)
                throw new ConversionFailedException(
                    "The isolated conversion worker returned invalid output metadata.");

            Directory.CreateDirectory(outputDirectory);
            var outputPaths = new List<string>(response.Outputs.Length);
            try
            {
                foreach (var output in response.Outputs)
                {
                    var outputPath = Path.Combine(outputDirectory, output.Name);
                    outputPaths.Add(outputPath);
                    await using var destination = new FileStream(
                        outputPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await ConversionWorkerProtocol.CopyExactlyAsync(
                        exchange.Pipe,
                        destination,
                        output.Length,
                        timeout.Token);
                }
                return outputPaths;
            }
            catch
            {
                foreach (var path in outputPaths)
                    try { File.Delete(path); } catch { /* Job cleanup will retry. */ }
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ConversionFailedException(
                $"The isolated conversion worker did not respond within {_conversionResponseTimeout.TotalMinutes} minutes.");
        }
    }

    private static async Task<WorkerExchange> SendAsync(
        ConversionWorkerRequest request,
        CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            ConversionWorkerProtocol.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        using var connectionCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectionCancellation.CancelAfter(ConnectionTimeout);
        try
        {
            await pipe.ConnectAsync(connectionCancellation.Token);
            await ConversionWorkerProtocol.WriteAsync(pipe, request, cancellationToken);
            var response = await ConversionWorkerProtocol.ReadAsync<ConversionWorkerResponse>(
                pipe,
                cancellationToken);
            return new WorkerExchange(pipe, response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await pipe.DisposeAsync();
            throw new TimeoutException("The isolated conversion worker did not accept the connection.");
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private sealed class WorkerExchange(
        NamedPipeClientStream pipe,
        ConversionWorkerResponse response) : IAsyncDisposable
    {
        public NamedPipeClientStream Pipe { get; } = pipe;
        public ConversionWorkerResponse Response { get; } = response;
        public ValueTask DisposeAsync() => Pipe.DisposeAsync();
    }
}
