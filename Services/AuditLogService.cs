using System.Text.Json;

namespace OfficeConverter.Services;

public sealed record AuditEvent(
    DateTimeOffset Timestamp,
    string EventType,
    string Outcome,
    string User,
    string? RemoteAddress,
    string RequestId,
    IReadOnlyDictionary<string, object?> Details);

public sealed class AuditLogService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _auditDirectory;
    private readonly int _retentionDays;
    private readonly ILogger<AuditLogService> _logger;
    private DateOnly _lastCleanupDate;

    public AuditLogService(IConfiguration configuration, IHostEnvironment environment, ILogger<AuditLogService> logger)
    {
        _logger = logger;
        var configuredDirectory = configuration["Server:DataDirectory"] ?? "data";
        var dataDirectory = Path.IsPathRooted(configuredDirectory)
            ? configuredDirectory
            : Path.Combine(environment.ContentRootPath, configuredDirectory);
        Directory.CreateDirectory(dataDirectory);
        _auditDirectory = Path.Combine(dataDirectory, "audit");
        Directory.CreateDirectory(_auditDirectory);
        _retentionDays = Math.Clamp(configuration.GetValue("Audit:RetentionDays", 90), 7, 3650);
    }

    public async Task WriteAsync(
        HttpContext context,
        string eventType,
        string outcome,
        IReadOnlyDictionary<string, object?>? details = null,
        CancellationToken cancellationToken = default)
    {
        var auditEvent = new AuditEvent(
            DateTimeOffset.UtcNow,
            eventType,
            outcome,
            context.User.Identity?.Name ?? "anonymous",
            context.Connection.RemoteIpAddress?.ToString(),
            context.TraceIdentifier,
            details ?? new Dictionary<string, object?>());

        var line = JsonSerializer.Serialize(auditEvent, JsonOptions) + Environment.NewLine;
        var auditPath = Path.Combine(_auditDirectory, $"audit-{DateTime.UtcNow:yyyyMMdd}.jsonl");
        var lockAcquired = false;
        try
        {
            await _writeLock.WaitAsync(cancellationToken);
            lockAcquired = true;
            await File.AppendAllTextAsync(auditPath, line, cancellationToken);

            // Expired-log cleanup only needs to happen once a day, not on every write -
            // this piggybacks on whichever write is first to land after UTC midnight.
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            if (_lastCleanupDate != today)
            {
                DeleteExpiredLogs();
                _lastCleanupDate = today;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write audit event {EventType} for request {RequestId}.",
                eventType, context.TraceIdentifier);
        }
        finally
        {
            if (lockAcquired)
                _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEvent>> ReadRecentAsync(int maximum, CancellationToken cancellationToken)
    {
        maximum = Math.Clamp(maximum, 1, 500);
        var paths = Directory.GetFiles(_auditDirectory, "audit-*.jsonl")
            .OrderByDescending(Path.GetFileName)
            .Take(7)
            .ToArray();
        if (paths.Length == 0)
            return [];

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var lines = new List<string>(maximum);
            foreach (var path in paths)
            {
                var fileLines = await File.ReadAllLinesAsync(path, cancellationToken);
                lines.InsertRange(0, fileLines.TakeLast(maximum - lines.Count));
                if (lines.Count >= maximum)
                    break;
            }
            var events = new List<AuditEvent>(Math.Min(maximum, lines.Count));
            foreach (var line in lines.TakeLast(maximum).Reverse())
            {
                try
                {
                    var auditEvent = JsonSerializer.Deserialize<AuditEvent>(line, JsonOptions);
                    if (auditEvent is not null)
                        events.Add(auditEvent);
                }
                catch (JsonException)
                {
                    _logger.LogWarning("Skipped a malformed audit-log entry.");
                }
            }

            return events;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void DeleteExpiredLogs()
    {
        var cutoff = DateTime.UtcNow.Date.AddDays(-_retentionDays);
        foreach (var path in Directory.EnumerateFiles(_auditDirectory, "audit-*.jsonl"))
        {
            if (File.GetLastWriteTimeUtc(path) < cutoff)
            {
                try { File.Delete(path); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not remove expired audit file."); }
            }
        }
    }
}
