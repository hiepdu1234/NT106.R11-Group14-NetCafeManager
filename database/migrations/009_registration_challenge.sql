/*
  Migration 009: align REGISTRATION_OTP with RegistrationChallenge.
  Existing rows are preserved for cooldown/lockout history but are not verifiable:
  IsDelivered is initialized to 0 because the legacy schema has no delivery proof.
  Existing accounts remain EmailVerified=0 unless separate trusted evidence exists.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.REGISTRATION_OTP', N'U') IS NULL
        THROW 51009, 'Migration 009 requires dbo.REGISTRATION_OTP from migration 007.', 1;

    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'FullName') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP
            ADD FullName NVARCHAR(100) NOT NULL
                CONSTRAINT DF_REGISTRATION_OTP_FullName DEFAULT (N'') WITH VALUES;

    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'Username') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP
            ADD Username NVARCHAR(50) NOT NULL
                CONSTRAINT DF_REGISTRATION_OTP_Username DEFAULT (N'') WITH VALUES;

    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'IsDelivered') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP
            ADD IsDelivered BIT NOT NULL
                CONSTRAINT DF_REGISTRATION_OTP_IsDelivered DEFAULT (0) WITH VALUES;

    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'VerificationTokenHashBase64') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP
            ADD VerificationTokenHashBase64 VARCHAR(128) NULL;

    /*
      Identifier is retained as a legacy identity key. New rows write Username
      into Identifier as well; legacy rows can still participate in cooldown
      lookup without being accepted for OTP verification.
    */
    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.REGISTRATION_OTP')
          AND name = N'IX_REGISTRATION_OTP_Username_CreatedAtUtc'
    )
        CREATE INDEX IX_REGISTRATION_OTP_Username_CreatedAtUtc
            ON dbo.REGISTRATION_OTP (Username, CreatedAtUtc DESC)
            INCLUDE (Email, ExpiresAtUtc, ResendAvailableAtUtc, FailedAttempts, IsDelivered, IsUsed);

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.REGISTRATION_OTP')
          AND name = N'IX_REGISTRATION_OTP_Email_CreatedAtUtc'
    )
        CREATE INDEX IX_REGISTRATION_OTP_Email_CreatedAtUtc
            ON dbo.REGISTRATION_OTP (Email, CreatedAtUtc DESC)
            INCLUDE (Username, ExpiresAtUtc, ResendAvailableAtUtc, FailedAttempts, IsDelivered, IsUsed);

    /*
      Enforce case-insensitive uniqueness independently of the database's
      default collation. Stop safely if legacy rows already collide.
    */
    IF EXISTS
    (
        SELECT 1
        FROM dbo.TAI_KHOAN
        GROUP BY UPPER(LTRIM(RTRIM(TenDangNhap))) COLLATE Latin1_General_100_CI_AS
        HAVING COUNT_BIG(*) > 1
    )
        THROW 51010, 'Migration 009 stopped: duplicate usernames ignoring case exist in TAI_KHOAN.', 1;

    IF EXISTS
    (
        SELECT 1
        FROM dbo.TAI_KHOAN
        GROUP BY UPPER(LTRIM(RTRIM(Email))) COLLATE Latin1_General_100_CI_AS
        HAVING COUNT_BIG(*) > 1
    )
        THROW 51011, 'Migration 009 stopped: duplicate emails ignoring case exist in TAI_KHOAN.', 1;

    IF COL_LENGTH(N'dbo.TAI_KHOAN', N'TenDangNhapNormalized') IS NULL
        ALTER TABLE dbo.TAI_KHOAN ADD TenDangNhapNormalized AS
            (UPPER(LTRIM(RTRIM(TenDangNhap))) COLLATE Latin1_General_100_CI_AS) PERSISTED;

    IF COL_LENGTH(N'dbo.TAI_KHOAN', N'EmailNormalized') IS NULL
        ALTER TABLE dbo.TAI_KHOAN ADD EmailNormalized AS
            (UPPER(LTRIM(RTRIM(Email))) COLLATE Latin1_General_100_CI_AS) PERSISTED;

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.TAI_KHOAN')
          AND name = N'UX_TAI_KHOAN_TenDangNhapNormalized'
    )
        CREATE UNIQUE INDEX UX_TAI_KHOAN_TenDangNhapNormalized
            ON dbo.TAI_KHOAN (TenDangNhapNormalized);

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.TAI_KHOAN')
          AND name = N'UX_TAI_KHOAN_EmailNormalized'
    )
        CREATE UNIQUE INDEX UX_TAI_KHOAN_EmailNormalized
            ON dbo.TAI_KHOAN (EmailNormalized);

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
