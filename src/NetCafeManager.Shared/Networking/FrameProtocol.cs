
using System.Buffers.Binary;
using System.Text.Json;

namespace NetCafeManager.Shared.Networking;

public static class FrameProtocol
{
    /// <summary>The longest message the server accepts from a machine.</summary>
    public const int MaxPayloadSize = 64 * 1024;

    /// <summary>
    /// The longest answer of the server. The lists of the administrator (log, customers, stock)
    /// are sent in one piece and are longer than any request.
    /// </summary>
    public const int MaxResponseSize = 4 * 1024 * 1024;

    /// <summary>For id, replyTo, type and machineId. Ids are GUIDs, machine names have at most 50.</summary>
    public const int MaxEnvelopeFieldLength = 64;

    public static async Task SendAsync(
        Stream stream,
        NetworkMessage message,
        CancellationToken cancellationToken = default,
        int maxPayloadSize = MaxPayloadSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEnvelope(message);

        // Stamp outgoing frames only; never invent a timestamp on old received messages.
        NetworkMessage outgoing = message with
        {
            SentAtUtc = (message.SentAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime()
        };

        byte[] payload =
            JsonSerializer.SerializeToUtf8Bytes(outgoing);

        if (payload.Length == 0 ||
            payload.Length > maxPayloadSize)
        {
            throw new InvalidDataException(
                "Kich thuoc thong diep khong hop le.");
        }

        byte[] header = new byte[4];

        BinaryPrimitives.WriteInt32BigEndian(
            header, payload.Length);

        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<NetworkMessage?> ReceiveAsync(
        Stream stream,
        CancellationToken cancellationToken = default,
        int maxPayloadSize = MaxPayloadSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] header = new byte[4];

        int firstRead = await stream.ReadAsync(
            header.AsMemory(), cancellationToken);

        if (firstRead == 0)
            return null;

        await stream.ReadExactlyAsync(
            header.AsMemory(firstRead),
            cancellationToken);

        int payloadLength =
            BinaryPrimitives.ReadInt32BigEndian(header);

        if (payloadLength <= 0 ||
            payloadLength > maxPayloadSize)
        {
            throw new InvalidDataException(
                "Length-Prefix khong hop le.");
        }

        byte[] payload = new byte[payloadLength];

        await stream.ReadExactlyAsync(
            payload, cancellationToken);

        NetworkMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<NetworkMessage>(payload);
        }
        catch (JsonException)
        {
            // Do not include untrusted JSON or field values in error messages.
            throw new InvalidDataException("Thong diep JSON khong hop le.");
        }

        if (message is null)
            throw new InvalidDataException("Thong diep JSON khong hop le.");

        ValidateEnvelope(message);
        return message;
    }
    // Transport validation only. Authentication, authorization and message-type
    // specific DTO validation belong to the application layer.
    private static void ValidateEnvelope(NetworkMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Id) ||
            string.IsNullOrWhiteSpace(message.Type) ||
            message.Data.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidDataException("Thong diep thieu id, type hoac data.");
        }

        if (message.Id.Length > MaxEnvelopeFieldLength ||
            message.Type.Length > MaxEnvelopeFieldLength ||
            message.ReplyTo?.Length > MaxEnvelopeFieldLength ||
            message.MachineId?.Length > MaxEnvelopeFieldLength)
        {
            throw new InvalidDataException("Thong diep co id, type hoac machineId qua dai.");
        }
    }
}
