using System.Collections.Concurrent;
using System.IO.Compression;
using System.Threading.Channels;

namespace OfficeConverter.Services;

public sealed record ConversionJobInput(string DisplayName, string InputPath, string TargetFormat);

public sealed record ConversionJobSnapshot(
    Guid Id,
    string Status,
    int FileCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? Error,
    bool DownloadReady);

public sealed record ConversionDownload(string Path, string ContentType, string FileName);

public sealed class ConversionQueueFullException : Exception
{
    public ConversionQueueFullException() : base("The conversion queue is full. Try again later.") { }
}

public sealed class ConversionJobLimitException : Exception
{
    public ConversionJobLimitException() : base("You already have an active conversion job.") { }
}

public sealed class ConversionJobService : BackgroundService
{
    private static readonly TimeSpan CompletedRetention = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, ConversionJob> _jobs = new();
    private readonly ConcurrentDictionary<string, int> _cleanupRetries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _admissionLock = new();
    private readonly HashSet<string> _pendingOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<ConversionJob> _queue;
    private readonly LibreOfficeConversionService _converter;
    private readonly ILogger<ConversionJobService> _logger;
    private readonly int _workerCount;
    private readonly int _capacity;
    private readonly string _jobsRoot;
    private readonly string _resultsRoot;

    public ConversionJobService(
        IConfiguration configuration,
        ConversionWorkDirectory workDirectory,
        ConversionResultsDirectory resultsDirectory,
        LibreOfficeConversionService converter,
        ILogger<ConversionJobService> logger)
    {
        _converter = converter;
        _logger = logger;
        _workerCount = Math.Clamp(configuration.GetValue("ConversionQueue:WorkerCount", 2), 1, 8);
        _capacity = Math.Clamp(configuration.GetValue("ConversionQueue:Capacity", 20), 1, 1000);
        _jobsRoot = workDirectory.Root;
        _resultsRoot = resultsDirectory.Root;
        _queue = Channel.CreateBounded<ConversionJob>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
        });
    }

    public ConversionJobReservation Reserve(string owner)
    {
        lock (_admissionLock)
        {
            if (_pendingOwners.Contains(owner)
                || _jobs.Values.Any(job => IsOwner(job, owner) && IsActive(job)))
                throw new ConversionJobLimitException();
            if (_jobs.Values.Count(IsActive) + _pendingOwners.Count >= _capacity + _workerCount)
                throw new ConversionQueueFullException();
            _pendingOwners.Add(owner);
            return new ConversionJobReservation(this, owner);
        }
    }

    public ConversionJobSnapshot Enqueue(
        ConversionJobReservation reservation,
        string directory,
        IReadOnlyList<ConversionJobInput> inputs)
    {
        lock (_admissionLock)
        {
            var owner = reservation.Consume();
            _pendingOwners.Remove(owner);
            var jobId = Guid.NewGuid();
            var resultDirectory = Path.Combine(_resultsRoot, jobId.ToString("N"));
            Directory.CreateDirectory(resultDirectory);
            var job = new ConversionJob(
                jobId,
                owner,
                directory,
                resultDirectory,
                inputs,
                DateTimeOffset.UtcNow);
            if (!_jobs.TryAdd(job.Id, job))
                throw new InvalidOperationException("Could not allocate a conversion job.");
            if (!_queue.Writer.TryWrite(job))
            {
                _jobs.TryRemove(job.Id, out _);
                ScheduleDelete(job);
                throw new ConversionQueueFullException();
            }
            return Snapshot(job);
        }
    }

    public ConversionJobSnapshot? Get(Guid id, string owner)
    {
        return _jobs.TryGetValue(id, out var job) && IsOwner(job, owner)
            ? Snapshot(job)
            : null;
    }

    public ConversionDownload? BeginDownload(Guid id, string owner)
    {
        if (!_jobs.TryGetValue(id, out var job) || !IsOwner(job, owner))
            return null;
        lock (job.Sync)
        {
            if (job.Status != JobStatus.Completed || job.OutputPath is null)
                return null;
            job.Status = JobStatus.Downloading;
            return new ConversionDownload(job.OutputPath, job.OutputContentType!, job.OutputFileName!);
        }
    }

    public void FinishDownload(Guid id)
    {
        if (_jobs.TryRemove(id, out var job))
        {
            job.Cancellation.Cancel();
            ScheduleDelete(job);
            job.Cancellation.Dispose();
        }
    }

    public bool Cancel(Guid id, string owner)
    {
        if (!_jobs.TryGetValue(id, out var job) || !IsOwner(job, owner))
            return false;
        lock (job.Sync)
        {
            if (job.Status is JobStatus.Completed or JobStatus.Downloading or JobStatus.Failed or JobStatus.Cancelled)
                return false;
            job.Status = JobStatus.Cancelled;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.Cancellation.Cancel();
            ScheduleDelete(job);
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(_jobsRoot);
        foreach (var directory in Directory.EnumerateDirectories(_jobsRoot))
            ScheduleDelete(directory);
        Directory.CreateDirectory(_resultsRoot);
        foreach (var directory in Directory.EnumerateDirectories(_resultsRoot))
            ScheduleDelete(directory);
        var workers = Enumerable.Range(0, _workerCount)
            .Select(_ => RunWorkerAsync(stoppingToken))
            .ToList();
        workers.Add(SweepAsync(stoppingToken));
        await Task.WhenAll(workers);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        await base.StopAsync(cancellationToken);
        foreach (var job in _jobs.Values)
        {
            job.Cancellation.Cancel();
            ScheduleDelete(job);
            job.Cancellation.Dispose();
        }
        _jobs.Clear();
        RetryCleanup();
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            lock (job.Sync)
            {
                if (job.Status == JobStatus.Cancelled)
                    continue;
                job.Status = JobStatus.Running;
                job.StartedAt = DateTimeOffset.UtcNow;
            }

            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                stoppingToken, job.Cancellation.Token);
            try
            {
                var converted = new List<(string DisplayName, string Path)>(job.Inputs.Count);
                foreach (var group in job.Inputs.GroupBy(input => input.TargetFormat, StringComparer.OrdinalIgnoreCase))
                {
                    linkedCancellation.Token.ThrowIfCancellationRequested();
                    var groupInputs = group.ToArray();
                    var outputs = await _converter.ConvertBatchAsync(
                        groupInputs.Select(input => input.InputPath).ToArray(),
                        group.Key,
                        job.ResultDirectory,
                        linkedCancellation.Token);
                    for (var index = 0; index < groupInputs.Length; index++)
                        converted.Add((groupInputs[index].DisplayName, outputs[index]));
                }
                foreach (var input in job.Inputs)
                    TryDeleteFile(input.InputPath);

                string outputPath;
                string outputName;
                string contentType;
                if (converted.Count == 1)
                {
                    (outputName, outputPath) = converted[0];
                    contentType = "application/octet-stream";
                }
                else
                {
                    outputPath = Path.Combine(job.ResultDirectory, "converted-files.zip");
                    using var stream = File.Create(outputPath);
                    using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in converted)
                    {
                        archive.CreateEntryFromFile(
                            item.Path,
                            UniqueName(item.DisplayName, usedNames),
                            CompressionLevel.NoCompression);
                        TryDeleteFile(item.Path);
                    }
                    outputName = "converted-files.zip";
                    contentType = "application/zip";
                }

                lock (job.Sync)
                {
                    if (job.Status == JobStatus.Cancelled)
                        continue;
                    job.OutputPath = outputPath;
                    job.OutputFileName = outputName;
                    job.OutputContentType = contentType;
                    job.Status = JobStatus.Completed;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
            {
                lock (job.Sync)
                {
                    job.Status = JobStatus.Cancelled;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }
                ScheduleDelete(job);
            }
            catch (Exception ex) when (ex is ConversionFailedException or LibreOfficeNotFoundException)
            {
                _logger.LogWarning(ex, "Conversion job {JobId} failed.", job.Id);
                lock (job.Sync)
                {
                    job.Status = JobStatus.Failed;
                    job.Error = ex is LibreOfficeNotFoundException
                        ? "The conversion engine is unavailable."
                        : ex.Message;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }
                ScheduleDelete(job);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected failure in conversion job {JobId}.", job.Id);
                lock (job.Sync)
                {
                    job.Status = JobStatus.Failed;
                    job.Error = "An unexpected conversion error occurred.";
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }
                ScheduleDelete(job);
            }
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var cutoff = DateTimeOffset.UtcNow - CompletedRetention;
            foreach (var pair in _jobs)
            {
                var job = pair.Value;
                if (!TryMarkExpired(job, cutoff))
                    continue;
                if (_jobs.TryRemove(pair.Key, out _))
                {
                    job.Cancellation.Cancel();
                    ScheduleDelete(job);
                    job.Cancellation.Dispose();
                }
            }
            RetryCleanup();
        }
    }

    private static bool TryMarkExpired(ConversionJob job, DateTimeOffset cutoff)
    {
        lock (job.Sync)
        {
            if (job.Status == JobStatus.Downloading
                || job.CompletedAt is not { } completed
                || completed > cutoff)
                return false;
            job.Status = JobStatus.Expired;
            return true;
        }
    }

    private static ConversionJobSnapshot Snapshot(ConversionJob job)
    {
        lock (job.Sync)
        {
            return new(
                job.Id,
                job.Status.ToString().ToLowerInvariant(),
                job.Inputs.Count,
                job.CreatedAt,
                job.StartedAt,
                job.CompletedAt,
                job.Error,
                job.Status == JobStatus.Completed);
        }
    }

    private static bool IsOwner(ConversionJob job, string owner) =>
        string.Equals(job.Owner, owner, StringComparison.OrdinalIgnoreCase);

    private static bool IsActive(ConversionJob job)
    {
        lock (job.Sync)
            return job.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Completed or JobStatus.Downloading;
    }

    private static string UniqueName(string desiredName, HashSet<string> used)
    {
        if (used.Add(desiredName))
            return desiredName;
        var stem = Path.GetFileNameWithoutExtension(desiredName);
        var extension = Path.GetExtension(desiredName);
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{stem} ({suffix}){extension}";
            if (used.Add(candidate))
                return candidate;
        }
    }

    private void ReleaseReservation(string owner)
    {
        lock (_admissionLock)
            _pendingOwners.Remove(owner);
    }

    private void ScheduleDelete(string path)
    {
        // Directory deletion can be slow or temporarily blocked by antivirus/file handles.
        // Keep it off request and conversion-worker threads; the cleanup loop retries it.
        _cleanupRetries.TryAdd(path, 0);
    }

    private void ScheduleDelete(ConversionJob job)
    {
        ScheduleDelete(job.Directory);
        ScheduleDelete(job.ResultDirectory);
    }

    private void RetryCleanup()
    {
        foreach (var pair in _cleanupRetries)
        {
            if (TryDeleteDirectory(pair.Key))
            {
                _cleanupRetries.TryRemove(pair.Key, out _);
            }
            else
            {
                var attempts = pair.Value + 1;
                _cleanupRetries[pair.Key] = attempts;
                if (attempts % 100 == 0)
                {
                    _logger.LogWarning(
                        "Cleanup of {Path} is still blocked after {Attempts} attempts; retries will continue.",
                        pair.Key,
                        attempts);
                }
            }
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return true;
        }
        catch { return false; }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { /* The containing directory cleanup will retry. */ }
    }

    private enum JobStatus { Queued, Running, Completed, Downloading, Failed, Cancelled, Expired }

    public sealed class ConversionJobReservation : IDisposable
    {
        private ConversionJobService? _owner;
        private readonly string _user;

        internal ConversionJobReservation(ConversionJobService owner, string user)
        {
            _owner = owner;
            _user = user;
        }

        internal string Consume()
        {
            if (Interlocked.Exchange(ref _owner, null) is null)
                throw new InvalidOperationException("The conversion reservation is no longer valid.");
            return _user;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseReservation(_user);
        }
    }

    private sealed class ConversionJob(
        Guid id,
        string owner,
        string directory,
        string resultDirectory,
        IReadOnlyList<ConversionJobInput> inputs,
        DateTimeOffset createdAt)
    {
        public object Sync { get; } = new();
        public Guid Id { get; } = id;
        public string Owner { get; } = owner;
        public string Directory { get; } = directory;
        public string ResultDirectory { get; } = resultDirectory;
        public IReadOnlyList<ConversionJobInput> Inputs { get; } = inputs;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public CancellationTokenSource Cancellation { get; } = new();
        public JobStatus Status { get; set; } = JobStatus.Queued;
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public string? Error { get; set; }
        public string? OutputPath { get; set; }
        public string? OutputFileName { get; set; }
        public string? OutputContentType { get; set; }
    }
}
