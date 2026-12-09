using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Security;

namespace NetCafeManager.Server.Authentication.Registration;

/// <summary>
/// Business logic only. No SQL, UI, TCP or global in-memory session storage.
/// Keep one instance for the host lifetime and use a stable protected HMAC secret.
/// </summary>
public sealed class RegistrationService
{
    public static readonly TimeSpan OtpLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(30);
    public const int MaximumFailedAttempts = 5;

    private readonly IRegistrationRepository _repository;
    private readonly IRegistrationCodeSender _sender;
    private readonly IPasswordHasher _hasher;
    private readonly TimeProvider _clock;
    private readonly byte[] _secret;

    public RegistrationService(
        IRegistrationRepository repository,
        IRegistrationCodeSender sender,
        IPasswordHasher hasher,
        byte[] otpHashSecret,
        TimeProvider? timeProvider = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        ArgumentNullException.ThrowIfNull(otpHashSecret);
        if (otpHashSecret.Length < 32)
            throw new ArgumentException("At least 32 random bytes are required.", nameof(otpHashSecret));
        _secret = (byte[])otpHashSecret.Clone();
        _clock = timeProvider ?? TimeProvider.System;
    }

    public async Task<RegistrationResponse> RequestOtpAsync(
        RequestRegistrationOtpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        string fullName = request.FullName?.Trim() ?? "";
        string username = request.Username?.Trim() ?? "";
        string email = request.Email?.Trim() ?? "";
        if (!ValidProfile(fullName, username, email))
            return Failure("REGISTRATION_INVALID_INPUT", "Thông tin đăng ký không hợp lệ.");

        DateTimeOffset now = _clock.GetUtcNow();
        Guid id = Guid.NewGuid();
        string otp = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var challenge = new RegistrationChallenge(
            id, fullName, username, email, Hash("otp", id, otp),
            now, now + OtpLifetime, now + ResendCooldown);

        bool issued = await _repository.ExecuteAsync(async (tx, ct) =>
        {
            IReadOnlyList<RegistrationChallenge> recent = await tx.FindRecentAsync(
                username, email, now - OtpLifetime, ct);
            // Used records still enforce cooldown. A locked challenge cannot be
            // bypassed simply by requesting a new ID before its original expiry.
            if (recent.Any(previous => previous.ResendAvailableAtUtc > now ||
                (previous.FailedAttempts >= MaximumFailedAttempts && previous.ExpiresAtUtc > now)))
                return false;
            if (await tx.AccountExistsAsync(username, email, ct))
                return false;
            await tx.InvalidateOutstandingAsync(username, email, ct);
            await tx.SaveAsync(challenge, ct);
            return true;
        }, cancellationToken);

        if (issued)
        {
            // SMTP is outside the transaction. Pending codes are NOT verifiable.
            bool delivered;
            try
            {
                await _sender.SendAsync(email, otp, challenge.ExpiresAtUtc, cancellationToken);
                delivered = true;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Do not leak SMTP errors or existing-account status.
                delivered = false;
            }

            if (delivered)
            {
                await _repository.ExecuteAsync(async (tx, ct) =>
                {
                    RegistrationChallenge? current = await tx.FindAsync(id, ct);
                    if (current is not null && !current.IsUsed &&
                        current.ExpiresAtUtc > _clock.GetUtcNow())
                        await tx.SaveAsync(current with { IsDelivered = true }, ct);
                    return true;
                }, cancellationToken);
            }
        }

        // Identical public response shape for existing identity, cooldown and
        // delivery failure. Suppressed requests receive an opaque, unusable ID.
        return new RegistrationResponse(
            true, null,
            "Nếu thông tin hợp lệ, mã xác nhận sẽ được gửi tới email đăng ký.",
            id, challenge.ExpiresAtUtc, challenge.ResendAvailableAtUtc);
    }

    public async Task<RegistrationResponse> VerifyOtpAsync(
        VerifyRegistrationOtpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.RegistrationId == Guid.Empty) return InvalidVerification();

        return await _repository.ExecuteAsync(async (tx, ct) =>
        {
            RegistrationChallenge? challenge = await tx.FindAsync(request.RegistrationId, ct);
            DateTimeOffset now = _clock.GetUtcNow();
            if (!CanVerify(challenge, now)) return InvalidVerification();
            // Once verified, the OTP is consumed. A second verification cannot
            // rotate the proof token or create a second registration.
            if (challenge!.VerificationTokenHashBase64 is not null)
                return InvalidVerification();

            bool validFormat = request.Otp is { Length: 6 } && request.Otp.All(char.IsAsciiDigit);
            bool matches = validFormat &&
                Matches(challenge.OtpHashBase64, Hash("otp", challenge.Id, request.Otp!));
            if (!matches)
            {
                int failed = challenge.FailedAttempts + 1;
                await tx.SaveAsync(challenge with
                {
                    FailedAttempts = failed,
                    IsUsed = failed >= MaximumFailedAttempts
                }, ct);
                return InvalidVerification();
            }

            string proof = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await tx.SaveAsync(challenge with
            {
                VerificationTokenHashBase64 = Hash("proof", challenge.Id, proof)
            }, ct);
            return new RegistrationResponse(
                true, null, "Email đã được xác minh. Hãy hoàn tất đăng ký.",
                challenge.Id, challenge.ExpiresAtUtc, VerificationToken: proof);
        }, cancellationToken);
    }

    public async Task<RegistrationResponse> CompleteAsync(
        CompleteRegistrationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Password is null || request.Password.Length is < 8 or > 64 ||
            string.IsNullOrWhiteSpace(request.Password))
            return Failure("REGISTRATION_INVALID_PASSWORD", "Mật khẩu phải có từ 8 đến 64 ký tự.");
        if (!string.Equals(request.Password, request.ConfirmPassword, StringComparison.Ordinal))
            return Failure("REGISTRATION_PASSWORD_MISMATCH", "Hai mật khẩu không giống nhau.");
        if (request.VerificationToken is not { Length: 64 } ||
            !request.VerificationToken.All(char.IsAsciiHexDigit) || request.RegistrationId == Guid.Empty)
            return InvalidVerification();

        return await _repository.ExecuteAsync(async (tx, ct) =>
        {
            RegistrationChallenge? challenge = await tx.FindAsync(request.RegistrationId, ct);
            DateTimeOffset now = _clock.GetUtcNow();
            if (!CanVerify(challenge, now) || challenge!.VerificationTokenHashBase64 is null ||
                !Matches(challenge.VerificationTokenHashBase64,
                    Hash("proof", challenge.Id, request.VerificationToken)))
                return InvalidVerification();

            // Recheck duplicates inside the SAME transaction that consumes OTP.
            if (await tx.AccountExistsAsync(challenge.Username, challenge.Email, ct))
            {
                await tx.SaveAsync(challenge with { IsUsed = true }, ct);
                return InvalidVerification();
            }

            PasswordHash hash = _hasher.HashPassword(request.Password);
            // Expiry and cancellation are rechecked after potentially slow PBKDF2.
            ct.ThrowIfCancellationRequested();
            now = _clock.GetUtcNow();
            if (challenge.ExpiresAtUtc <= now) return InvalidVerification();
            var account = new RegisteredClientAccount(
                Guid.NewGuid(), challenge.FullName, challenge.Username,
                challenge.Email, hash, now);

            if (!await tx.TryCreateClientAsync(account, ct))
            {
                await tx.SaveAsync(challenge with { IsUsed = true }, ct);
                return InvalidVerification();
            }
            await tx.SaveAsync(challenge with { IsUsed = true }, ct);
            return new RegistrationResponse(true, null, "Đăng ký thành công. Hãy đăng nhập.");
        }, cancellationToken);
    }

    private static bool CanVerify(RegistrationChallenge? challenge, DateTimeOffset now) =>
        challenge is not null && challenge.IsDelivered && !challenge.IsUsed &&
        challenge.ExpiresAtUtc > now && challenge.FailedAttempts < MaximumFailedAttempts;

    private static bool ValidProfile(string fullName, string username, string email)
    {
        if (fullName.Length is < 1 or > 100 || fullName.Any(char.IsControl) ||
            username.Length is < 3 or > 50 ||
            username.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            email.Length is < 3 or > 255 || email.Any(char.IsControl))
            return false;
        return MailAddress.TryCreate(email, out MailAddress? address) &&
            string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase);
    }

    private string Hash(string purpose, Guid id, string value)
    {
        byte[] input = Encoding.UTF8.GetBytes($"netcafe-registration:{purpose}:v1:{id:N}:{value}");
        try { return Convert.ToBase64String(HMACSHA256.HashData(_secret, input)); }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    private static bool Matches(string storedBase64, string suppliedBase64)
    {
        byte[]? stored = null;
        byte[]? supplied = null;
        try
        {
            stored = Convert.FromBase64String(storedBase64);
            supplied = Convert.FromBase64String(suppliedBase64);
            return stored.Length == 32 && supplied.Length == 32 &&
                CryptographicOperations.FixedTimeEquals(stored, supplied);
        }
        catch (FormatException) { return false; }
        finally
        {
            if (stored is not null) CryptographicOperations.ZeroMemory(stored);
            if (supplied is not null) CryptographicOperations.ZeroMemory(supplied);
        }
    }

    private static RegistrationResponse InvalidVerification() =>
        Failure("REGISTRATION_INVALID_VERIFICATION",
            "Thông tin xác minh không hợp lệ hoặc đã hết hạn. Vui lòng thử lại.");

    private static RegistrationResponse Failure(string code, string message) =>
        new(false, code, message);
}

