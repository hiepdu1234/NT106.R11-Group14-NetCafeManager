using System.Text.Json;

namespace NetCafeManager.Shared.Networking;

// Keep legacy DTO codes unchanged; normalize the new envelope only.
public static class ResponseMetadata
{
    public const string BusinessError = "BUSINESS_ERROR";

    public static string NormalizeCode(string? code) => code switch
    {
        "INVALID_REQUEST" or "INVALID_MESSAGE_TYPE" or "MACHINE_NOT_VERIFIED" or
        "INVALID_CREDENTIALS" or "UNAUTHORIZED" or "FORBIDDEN" or "OTP_INVALID" or
        "OTP_EXPIRED" or "SESSION_EXPIRED" or "INSUFFICIENT_BALANCE" or "OUT_OF_STOCK" or
        "INTERNAL_ERROR" or "RATE_LIMITED" or "SERVER_BUSY" or BusinessError => code!,
        "AUTH_RATE_LIMITED" => "RATE_LIMITED",
        "E001" => "INVALID_MESSAGE_TYPE",
        "AUTH_INVALID_REQUEST" or "MACHINE_INVALID_REQUEST" or "SESSION_INVALID_REQUEST" or
        "PURCHASE_INVALID_REQUEST" or "ADMIN_INVALID_REQUEST" or "AUTH_INVALID_NEW_PASSWORD" or
        "PURCHASE_INVALID_INPUT" or "REGISTRATION_INVALID_REQUEST" or
        "REGISTRATION_INVALID_INPUT" or "REGISTRATION_INVALID_PASSWORD" or
        "REGISTRATION_PASSWORD_MISMATCH" or "SETUP_INVALID_REQUEST" or
        "SETUP_INVALID_INPUT" or "PROTOCOL_INVALID_REQUEST" or
        "PROTOCOL_VERSION_UNSUPPORTED" => "INVALID_REQUEST",
        "AUTH_MACHINE_REQUIRED" or "HEARTBEAT_MACHINE_REQUIRED" or "COMMAND_MACHINE_REQUIRED" or
        "SESSION_MACHINE_REQUIRED" or "REGISTRATION_MACHINE_REQUIRED" or
        "COMMAND_VERIFICATION_EXPIRED" or "HEARTBEAT_KEY_REVOKED" or
        "COMMAND_KEY_REVOKED" => "MACHINE_NOT_VERIFIED",
        "AUTH_INVALID_CREDENTIALS" or "MOCK_LOGIN" => "INVALID_CREDENTIALS",
        "PURCHASE_AUTH_REQUIRED" or "SESSION_AUTHENTICATION_REQUIRED" or
        "AUTH_SECOND_FACTOR_REQUIRED" => "UNAUTHORIZED",
        "ADMIN_AUTHORIZATION_REQUIRED" or "ADMIN_FORBIDDEN" or "PURCHASE_FORBIDDEN" or
        "SESSION_FORBIDDEN" or "TOPUP_FORBIDDEN" or "REFUND_FORBIDDEN" or "PACKAGE_FORBIDDEN" or
        "INVENTORY_FORBIDDEN" or "SESSION_CLIENT_REQUIRED" or
        "REGISTRATION_SESSION_ACTIVE" or "SETUP_SESSION_ACTIVE" or
        "ENROLLMENT_FORBIDDEN" or "MACHINE_FORBIDDEN" or
        "AUTH_DEVICE_TYPE_MISMATCH" or "MACHINE_ID_MISMATCH" or
        "STEP_UP_PASSWORD_REQUIRED" or "STEP_UP_CODE_REQUIRED" => "FORBIDDEN",
        // Existing recovery intentionally does not distinguish wrong and expired OTP.
        "AUTH_INVALID_OTP" or "REGISTRATION_INVALID_VERIFICATION" or
        "AUTH_SECOND_FACTOR_INVALID" or "AUTH_SECOND_FACTOR_USED" => "OTP_INVALID",
        "AUTH_SECOND_FACTOR_EXPIRED" => "OTP_EXPIRED",
        "PURCHASE_INSUFFICIENT_BALANCE" or "SESSION_INSUFFICIENT_BALANCE" => "INSUFFICIENT_BALANCE",
        "PURCHASE_INSUFFICIENT_STOCK" or "INVENTORY_INSUFFICIENT_STOCK" => "OUT_OF_STOCK",
        _ => BusinessError
    };

    public static NetworkMessage WithResult(NetworkMessage response, string requestType)
    {
        bool success = ReadStatus(response.Data) ?? true;
        string? legacyCode = ReadString(response.Data, "errorCode");
        string? message = ReadString(response.Data, "message");
        string? code = success ? null :
            requestType == NetworkMessageTypes.AuthLogout && string.IsNullOrEmpty(legacyCode)
                ? "SESSION_EXPIRED" : NormalizeCode(legacyCode);
        return response with { SentAtUtc = DateTimeOffset.UtcNow, IsSuccess = success,
            ErrorCode = code, Message = message ?? (success ? "Thành công." : "Yêu cầu thất bại.") };
    }

    public static NetworkMessage WithError(NetworkMessage response, string legacyCode, string message) =>
        response with { SentAtUtc = DateTimeOffset.UtcNow, IsSuccess = false,
            ErrorCode = NormalizeCode(legacyCode), Message = message };

    public static bool? ReadStatus(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("isSuccess", out var status)
            ? status.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    public static string? ReadString(JsonElement data, string property) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Older servers omit status. Accept them; never override the legacy DTO.
    public static void ValidateResponse(NetworkMessage response)
    {
        bool? envelope = response.IsSuccess;
        bool? dto = ReadStatus(response.Data);
        if ((response.Type == NetworkMessageTypes.Error && envelope == true) ||
            (envelope.HasValue && dto.HasValue && envelope.Value != dto.Value) ||
            (envelope == true && !string.IsNullOrEmpty(response.ErrorCode)))
            throw new InvalidDataException("Trạng thái phản hồi không nhất quán.");
    }
}
