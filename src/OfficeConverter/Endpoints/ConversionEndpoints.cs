using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using OfficeConverter.Services;

namespace OfficeConverter;

public static class ConversionEndpoints
{
    private const long MaxFileSizeBytes = 50 * 1024 * 1024; // 50 MB per file
    private const long MaxBatchSizeBytes = 200 * 1024 * 1024; // 200 MB across all files
    private const int MaxFilesPerRequest = 20;
    private const long MultipartOverheadAllowanceBytes = 1024 * 1024;

    internal static void MapConversionEndpoints(this WebApplication app)
    {
        app.MapGet("/api/health", async (
            LibreOfficeConversionService converter,
            CancellationToken cancellationToken) =>
            await converter.IsAvailableAsync(cancellationToken)
                ? Results.Ok(new { status = "ready" })
                : Results.Json(
                    new { status = "degraded" },
                    statusCode: StatusCodes.Status503ServiceUnavailable))
            .AllowAnonymous();

        app.MapGet("/api/supported-formats", () =>
            Results.Ok(OfficeFormatMap.SupportedExtensions))
            .AllowAnonymous();

        app.MapPost("/api/convert", async (
            HttpContext context,
            ConversionJobService jobs,
            ConversionWorkDirectory workDirectory,
            AuditLogService audit,
            CancellationToken cancellationToken) =>
        {
            var request = context.Request;
            if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
                || !string.Equals(mediaType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase)
                || !mediaType.Boundary.HasValue)
                return Results.BadRequest("Expected multipart/form-data with one or more files.");

            string? jobDir = null;
            try
            {
                var owner = EndpointHelpers.GetPublicConversionOwner(context, createSession: true);
                using var reservation = jobs.Reserve(owner);
                jobDir = Path.Combine(workDirectory.Root, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(jobDir);

                var inputs = new List<ConversionJobInput>();
                var totalBytes = 0L;
                var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!;
                var reader = new MultipartReader(boundary, request.Body);
                while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                        || !string.Equals(
                            disposition.DispositionType.Value, "form-data", StringComparison.OrdinalIgnoreCase)
                        || (!disposition.FileName.HasValue && !disposition.FileNameStar.HasValue))
                    {
                        await section.Body.CopyToAsync(Stream.Null, cancellationToken);
                        continue;
                    }
                    if (inputs.Count >= MaxFilesPerRequest)
                        throw new UploadValidationException(
                            $"Too many files. Maximum is {MaxFilesPerRequest} per request.");

                    var submittedName = HeaderUtilities.RemoveQuotes(
                        disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? string.Empty;
                    var safeName = Path.GetFileName(submittedName);
                    if (string.IsNullOrWhiteSpace(safeName)
                        || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                        || safeName.EndsWith(' ')
                        || safeName.EndsWith('.')
                        || EndpointHelpers.IsReservedWindowsFileName(safeName))
                        throw new UploadValidationException($"'{submittedName}' has an invalid file name.");

                    var ext = Path.GetExtension(safeName);
                    if (!OfficeFormatMap.TryGetTargetFormat(ext, out var targetFormat))
                        throw new UploadValidationException(
                            $"'{submittedName}' has an unsupported extension '{ext}'.");

                    var inputPath = Path.Combine(jobDir, Guid.NewGuid().ToString("N") + ext);
                    var upload = await EndpointHelpers.CopyUploadAsync(
                        section.Body, inputPath, totalBytes, MaxFileSizeBytes, MaxBatchSizeBytes, cancellationToken);
                    totalBytes += upload.Length;
                    if (upload.Length == 0)
                        throw new UploadValidationException($"'{submittedName}' is empty.");
                    if (!OfficeFileSignature.MatchesSupportedContainer(ext, upload.Header))
                        throw new UploadValidationException(
                            $"'{safeName}' does not contain a recognized legacy Office document.");

                    var displayName = Path.GetFileNameWithoutExtension(safeName) + "." + targetFormat;
                    inputs.Add(new ConversionJobInput(displayName, inputPath, targetFormat!));
                }

                if (inputs.Count == 0)
                    throw new UploadValidationException("No files were submitted.");

                var job = jobs.Enqueue(reservation, jobDir, inputs);
                jobDir = null;
                await audit.WriteAsync(context, "conversion-job", "queued",
                    new Dictionary<string, object?> { ["jobId"] = job.Id, ["fileCount"] = inputs.Count },
                    CancellationToken.None);
                return Results.Accepted($"/api/conversion-jobs/{job.Id}", job);
            }
            catch (UploadValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            catch (ConversionQueueFullException)
            {
                await audit.WriteAsync(context, "conversion-job", "queue-full",
                    cancellationToken: CancellationToken.None);
                return Results.Problem(
                    "The conversion queue is full. Try again later.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (ConversionJobLimitException)
            {
                await audit.WriteAsync(context, "conversion-job", "user-limit",
                    cancellationToken: CancellationToken.None);
                return Results.Problem(
                    "You already have an active conversion job. Download or cancel it before submitting another.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }
            finally
            {
                if (jobDir is not null)
                    try { Directory.Delete(jobDir, recursive: true); } catch { /* best effort */ }
            }
        }).AllowAnonymous().RequireRateLimiting("conversion-concurrency");

        app.MapGet("/api/conversion-jobs/{id:guid}", (
            Guid id,
            HttpContext context,
            ConversionJobService jobs) =>
        {
            var owner = EndpointHelpers.GetPublicConversionOwner(context, createSession: false);
            var job = jobs.Get(id, owner);
            return job is null ? Results.NotFound() : Results.Ok(job);
        }).AllowAnonymous();

        app.MapGet("/api/conversion-jobs/{id:guid}/download", (
            Guid id,
            HttpContext context,
            ConversionJobService jobs) =>
        {
            var owner = EndpointHelpers.GetPublicConversionOwner(context, createSession: false);
            var download = jobs.BeginDownload(id, owner);
            if (download is null)
                return Results.NotFound();
            context.Response.RegisterForDispose(new CallbackDisposable(() => jobs.FinishDownload(id)));
            return Results.File(download.Path, download.ContentType, download.FileName);
        }).AllowAnonymous();

        app.MapDelete("/api/conversion-jobs/{id:guid}", (
            Guid id,
            HttpContext context,
            ConversionJobService jobs) =>
        {
            var owner = EndpointHelpers.GetPublicConversionOwner(context, createSession: false);
            return jobs.Cancel(id, owner) ? Results.NoContent() : Results.NotFound();
        }).AllowAnonymous();
    }
}
