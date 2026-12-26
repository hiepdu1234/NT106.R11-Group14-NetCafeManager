using NetCafeManager.Server.Authentication.TwoFactor;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Security;

namespace NetCafeManager.Server.Authentication;

/// <param name="Account">The account the name belongs to, for the log only.</param>
/// <param name="PasswordRejected">False when the request was refused before checking.</param>
/// <param name="Failures">Failures in a row of this name at the same address, this one included.</param>
/// <param name="Pending">Set when the password was right and a code is still needed.</param>
public sealed record LoginOutcome(
    LoginResponse Response,
    UserAccount? Account = null,
    bool PasswordRejected = false,
    int Failures = 0,
    PendingLogin? Pending = null)
{
    /// <summary>This failure blocks further attempts from the same address.</summary>
    public bool NowBlocked => Failures >= LoginThrottle.FailuresPerAccountAndAddress;
}

/// <summary>A login between its two steps. Kept on the connection, never sent.</summary>
/// <param name="RevocationMark">
/// Taken before the password was checked, so a lock or a new password in between still counts.
/// </param>
public sealed record PendingLogin(
    UserAccount Account,
    long RevocationMark,
    DateTimeOffset ExpiresAt);

/// <param name="Rejected">False when it was refused before checking anything.</param>
public sealed record StepUpOutcome(StepUpResponse Response, bool Rejected = false, int Failures = 0);

public sealed class AuthenticationService
{
    private static readonly TimeSpan SecondStepLifetime = TimeSpan.FromMinutes(5);
    private const string InvalidCredentialsCode = "AUTH_INVALID_CREDENTIALS";
    private const string InvalidCredentialsMessage = "Tên đăng nhập hoặc mật khẩu không đúng.";
    private const string RateLimitedCode = "AUTH_RATE_LIMITED";

    private readonly IUserAccountRepository _accounts;
    private readonly IPasswordHasher _passwordHasher;
    private readonly SessionManager _sessions;
    private readonly TimeProvider _timeProvider;
    private readonly LoginAttemptLimiter _loginAttempts;
    private readonly LoginThrottle _throttle;
    private readonly TwoFactorService? _twoFactor;

    public AuthenticationService(
        IUserAccountRepository accounts,
        IPasswordHasher passwordHasher,
        SessionManager sessions,
        TimeProvider? timeProvider = null,
        LoginAttemptLimiter? loginAttempts = null,
        LoginThrottle? throttle = null,
        TwoFactorService? twoFactor = null)
    {
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _passwordHasher = passwordHasher ?? throw new ArgumentNullException(nameof(passwordHasher));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _loginAttempts = loginAttempts ?? new LoginAttemptLimiter(_timeProvider);
        _throttle = throttle ?? new LoginThrottle(_timeProvider);
        _twoFactor = twoFactor;
    }

    public async Task<bool> UsesSecondFactorAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        _twoFactor is not null && await _twoFactor.IsEnabledAsync(accountId, cancellationToken);

    public async Task<LoginResponse> LoginAsync(
        LoginRequest request,
        CancellationToken cancellationToken = default) =>
        (await LoginFromAsync(request, address: null, cancellationToken)).Response;

    /// <param name="address">Where the attempt comes from. Null skips the limits per address.</param>
    public async Task<LoginOutcome> LoginFromAsync(
        LoginRequest request,
        string? address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string username = request.Username?.Trim() ?? string.Empty;

        // Giới hạn mật khẩu từ 8 đến 64 ký tự để đảm bảo an toàn và chống DoS
        if (username.Length is 0 or > 50 ||
            string.IsNullOrEmpty(request.Password) ||
            request.Password.Length < 8 ||
            request.Password.Length > 64)
        {
            return Rejected();
        }

        if (address is not null && _throttle.BlockedFor(address) is { } addressBlocked)
        {
            return Blocked(addressBlocked);
        }

        long revocationMark = _sessions.RevocationMark;
        UserAccount? account = await _accounts.FindByUsernameAsync(
            username,
            cancellationToken);

        // Names that do not exist are counted too, so a block tells nothing about an account.
        string identity = account is null
            ? "missing:" + username
            : PasswordIdentity(account.Id);
        if (address is not null && _throttle.BlockedFor(identity, address) is { } pairBlocked)
        {
            return Blocked(pairBlocked);
        }

        using LoginAttemptLimiter.Attempt? attempt = _loginAttempts.TryBegin(identity);
        if (attempt is null)
            return Rejected();

        LoginOutcome Fail()
        {
            attempt.RecordFailure();
            int failures = address is null ? 0 : _throttle.RecordFailure(identity, address);
            return Rejected() with
            {
                Account = account,
                PasswordRejected = true,
                Failures = failures
            };
        }

        if (account is null ||
            !account.IsActive ||
            !_passwordHasher.VerifyPassword(request.Password, account.PasswordHash))
        {
            return Fail();
        }

        if (_passwordHasher.NeedsRehash(account.PasswordHash))
        {
            PasswordHash upgradedHash = _passwordHasher.HashPassword(request.Password);

            // Sử dụng TryUpgradePasswordHashAsync với oldHash để chống Race Condition
            bool updated = await _accounts.TryUpgradePasswordHashAsync(
                account.Id,
                account.PasswordHash.HashBase64,
                upgradedHash,
                cancellationToken);

            if (!updated)
            {
                // Có xung đột: Đọc lại user và xác minh lại mật khẩu mới nhất
                account = await _accounts.FindByUsernameAsync(username, cancellationToken);

                if (account is null ||
                    !account.IsActive ||
                    !_passwordHasher.VerifyPassword(request.Password, account.PasswordHash))
                {
                    return Fail();
                }
            }
            else
            {
                account.PasswordHash = upgradedHash;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (account.Role == UserRole.Administrator &&
            await UsesSecondFactorAsync(account.Id, cancellationToken))
        {
            // No token yet, and no success for the counters: half a login must not clear them.
            return new LoginOutcome(
                LoginResponse.Failure(
                    TwoFactorErrorCodes.CodeRequired,
                    "Hãy nhập mã trong ứng dụng xác thực để hoàn tất đăng nhập."),
                account,
                Pending: new PendingLogin(
                    account,
                    revocationMark,
                    _timeProvider.GetUtcNow().Add(SecondStepLifetime)));
        }

        if (_sessions.TryCreate(account, _timeProvider.GetUtcNow(), revocationMark) is not { } session)
        {
            // Locked or given a new password while this login was being checked.
            return Rejected();
        }

        attempt.RecordSuccess();
        if (address is not null)
        {
            _throttle.RecordSuccess(identity, address);
        }

        return Accepted(session, account);
    }

    /// <summary>The second step: a code of the authenticator app or a recovery code.</summary>
    public async Task<LoginOutcome> CompleteLoginAsync(
        PendingLogin pending,
        string? code,
        string address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (_twoFactor is null || pending.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            return new LoginOutcome(LoginResponse.Failure(
                TwoFactorErrorCodes.LoginExpired,
                "Đã quá 5 phút kể từ lúc nhập mật khẩu. Vui lòng đăng nhập lại."));
        }

        ProofCheck check = await CheckProofAsync(
            SecondFactorIdentity(pending.Account.Id),
            address,
            () => VerifyCodeAsync(pending.Account.Id, code, cancellationToken));
        if (check.ErrorCode is not null)
        {
            return new LoginOutcome(
                LoginResponse.Failure(check.ErrorCode, check.Message),
                pending.Account,
                check.Rejected,
                check.Failures);
        }

        // Locking the account or changing the password in between makes this fail.
        if (_sessions.TryCreate(
                pending.Account,
                _timeProvider.GetUtcNow(),
                pending.RevocationMark) is not { } session)
        {
            return Rejected();
        }

        string password = PasswordIdentity(pending.Account.Id);
        _throttle.RecordSuccess(password, address);
        using (LoginAttemptLimiter.Attempt? attempt = _loginAttempts.TryBegin(password))
        {
            attempt?.RecordSuccess();
        }

        return Accepted(session, pending.Account);
    }

    /// <summary>
    /// Asks the person at an administrator window again: for a code when the account uses
    /// two-factor login, else for the password.
    /// </summary>
    public async Task<StepUpOutcome> StepUpAsync(
        AuthenticatedUser user,
        string? proof,
        string address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ProofCheck check = await UsesSecondFactorAsync(user.Id, cancellationToken)
            ? await CheckProofAsync(
                SecondFactorIdentity(user.Id),
                address,
                () => VerifyCodeAsync(user.Id, proof, cancellationToken))
            : await CheckProofAsync(
                PasswordIdentity(user.Id),
                address,
                () => VerifyPasswordAsync(user, proof, cancellationToken));
        return check.ErrorCode is null
            ? new StepUpOutcome(new StepUpResponse(
                true,
                null,
                "Đã xác thực lại.",
                _timeProvider.GetUtcNow().Add(StepUpPolicy.Validity)))
            : new StepUpOutcome(
                new StepUpResponse(false, check.ErrorCode, check.Message, null),
                check.Rejected,
                check.Failures);
    }

    /// <param name="ErrorCode">Null when the proof was accepted.</param>
    private readonly record struct ProofCheck(
        string? ErrorCode,
        string Message,
        bool Rejected = false,
        int Failures = 0);

    // Codes have their own counters: whoever knows the password must not be able to clear
    // them by logging in again between two guesses.
    private async Task<ProofCheck> CheckProofAsync(
        string identity,
        string address,
        Func<Task<ProofCheck>> verify)
    {
        if ((_throttle.BlockedFor(address) ?? _throttle.BlockedFor(identity, address)) is { } blocked)
        {
            LoginResponse refusal = Blocked(blocked).Response;
            return new ProofCheck(refusal.ErrorCode, refusal.Message);
        }

        using LoginAttemptLimiter.Attempt? attempt = _loginAttempts.TryBegin(identity);
        if (attempt is null)
        {
            return new ProofCheck(
                RateLimitedCode,
                "Tài khoản này đang được xác thực hoặc đã sai quá nhiều lần. Vui lòng thử lại sau.");
        }

        ProofCheck check = await verify();
        if (check.Rejected)
        {
            attempt.RecordFailure();
            return check with { Failures = _throttle.RecordFailure(identity, address) };
        }

        if (check.ErrorCode is null)
        {
            attempt.RecordSuccess();
            _throttle.RecordSuccess(identity, address);
        }

        return check;
    }

    private async Task<ProofCheck> VerifyCodeAsync(
        Guid accountId,
        string? code,
        CancellationToken cancellationToken) =>
        await _twoFactor!.VerifyAsync(accountId, code, cancellationToken) switch
        {
            SecondFactorResult.Accepted or SecondFactorResult.AcceptedRecoveryCode => default,
            SecondFactorResult.AlreadyUsed => new ProofCheck(
                TwoFactorErrorCodes.CodeAlreadyUsed,
                "Mã này vừa được dùng rồi. Hãy chờ ứng dụng hiện mã mới (tối đa 30 giây)."),
            SecondFactorResult.Unreadable => new ProofCheck(
                "AUTH_SECOND_FACTOR_UNREADABLE",
                "Server không đọc được khóa xác thực hai lớp đã lưu. Hãy tắt xác thực hai lớp bằng lệnh trên máy chủ."),
            _ => new ProofCheck(
                TwoFactorErrorCodes.CodeInvalid,
                "Mã xác thực không đúng.",
                Rejected: true)
        };

    private async Task<ProofCheck> VerifyPasswordAsync(
        AuthenticatedUser user,
        string? password,
        CancellationToken cancellationToken)
    {
        UserAccount? account = await _accounts.FindByUsernameAsync(user.Username, cancellationToken);
        return account is { IsActive: true } &&
               account.Id == user.Id &&
               password is { Length: >= 8 and <= 64 } &&
               _passwordHasher.VerifyPassword(password, account.PasswordHash)
            ? default
            : new ProofCheck(InvalidCredentialsCode, "Mật khẩu không đúng.", Rejected: true);
    }

    private static string PasswordIdentity(Guid accountId) => "account:" + accountId.ToString("N");

    private static string SecondFactorIdentity(Guid accountId) => "second-factor:" + accountId.ToString("N");

    private static LoginOutcome Accepted(UserSession session, UserAccount account) =>
        new(LoginResponse.Success(
                session.Token,
                session.ExpiresAt,
                new AuthenticatedUser(account.Id, account.Username, account.Role, account.Balance)),
            account);

    private static LoginOutcome Rejected() =>
        new(LoginResponse.Failure(InvalidCredentialsCode, InvalidCredentialsMessage));

    private static LoginOutcome Blocked(TimeSpan remaining) =>
        new(LoginResponse.Failure(
            RateLimitedCode,
            "Máy này đăng nhập sai quá nhiều lần. Vui lòng thử lại sau " +
            $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))} phút."));

    public bool Logout(string sessionToken) => _sessions.Revoke(sessionToken);

    public bool TryValidateSession(string sessionToken, out UserSession? session) =>
        _sessions.TryValidate(sessionToken, _timeProvider.GetUtcNow(), out session);
}
