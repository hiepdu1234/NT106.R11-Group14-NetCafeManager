using System.Text.Json;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Server.Networking;

var request = new NetworkMessage(Guid.NewGuid().ToString("N"), NetworkMessageTypes.AuthLogin,
    "TEST", null, JsonSerializer.SerializeToElement(new { }));
void Check(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS: " + name); }
var bad = NetworkResponseFactory.Result(request, LoginResponse.Failure("AUTH_INVALID_CREDENTIALS", "Invalid credentials"));
Check(bad.IsSuccess == false && bad.ErrorCode == "INVALID_CREDENTIALS" && bad.ReplyTo == request.Id && bad.Id != request.Id, "Typed failure metadata and correlation");
Check(bad.Data.GetProperty("errorCode").GetString() == "AUTH_INVALID_CREDENTIALS", "Legacy DTO code retained");
ResponseMetadata.ValidateResponse(bad);
var list = NetworkResponseFactory.Result(request, new[] { 1, 2 });
Check(list.IsSuccess == true && list.ErrorCode == null && list.Data.ValueKind == JsonValueKind.Array, "List success preserved");
var empty = NetworkResponseFactory.Result<object?>(request, null);
Check(empty.IsSuccess == true && empty.Data.ValueKind == JsonValueKind.Null, "Null result preserved");
var error = NetworkResponseFactory.Error(request, "E001", "Unsupported");
Check(error.Type == NetworkMessageTypes.Error && error.IsSuccess == false && error.ErrorCode == "INVALID_MESSAGE_TYPE" && error.Data.GetProperty("code").GetString() == "E001", "Legacy ERROR and normalized metadata");
Check(ResponseMetadata.NormalizeCode("AUTH_INVALID_OTP") == "OTP_INVALID" && ResponseMetadata.NormalizeCode("UNKNOWN_DOMAIN_CODE") == "BUSINESS_ERROR", "Canonical fallback");
foreach (string kept in new[] { "RATE_LIMITED", "SERVER_BUSY" })
    Check(NetworkResponseFactory.Error(request, kept, "Try later").ErrorCode == kept, kept + " tells the client to try again later");
ResponseMetadata.ValidateResponse(bad with { IsSuccess = null, ErrorCode = null });
try { ResponseMetadata.ValidateResponse(bad with { IsSuccess = true }); throw new Exception("Mismatch accepted"); }
catch (InvalidDataException) { Console.WriteLine("PASS: Inconsistent status rejected"); }
Console.WriteLine("ResponseMetadataSmoke complete.");
