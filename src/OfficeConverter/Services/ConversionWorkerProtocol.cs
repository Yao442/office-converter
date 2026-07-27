using System.Buffers.Binary;
using System.Text.Json;

namespace OfficeConverter.Services;

public sealed record ConversionWorkerRequest(
    string Operation,
    string[] InputPaths,
    string? TargetFormat);

public sealed record ConversionWorkerResponse(
    bool Success,
    ConversionWorkerOutput[] Outputs,
    string? Error,
    bool EngineAvailable);

public sealed record ConversionWorkerOutput(string Name, long Length);

public static class ConversionWorkerProtocol
{
    public const string PipeName = "OfficeConverter.ConversionWorker.v1";
    public const int MaximumMessageBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync<T>(
        Stream stream,
        T value,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (payload.Length > MaximumMessageBytes)
            throw new InvalidDataException("The conversion-worker message is too large.");

        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
        await stream.WriteAsync(length, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadAsync<T>(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var lengthBuffer = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(lengthBuffer, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
        if (length is <= 0 or > MaximumMessageBytes)
            throw new InvalidDataException("The conversion-worker message length is invalid.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonSerializer.Deserialize<T>(payload, JsonOptions)
            ?? throw new InvalidDataException("The conversion-worker message is invalid.");
    }

    public static async Task CopyExactlyAsync(
        Stream source,
        Stream destination,
        long length,
        CancellationToken cancellationToken)
    {
        if (length < 0)
            throw new InvalidDataException("The conversion-worker payload length is invalid.");
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                    cancellationToken);
                if (read == 0)
                    throw new EndOfStreamException("The conversion-worker payload ended unexpectedly.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
