/*
  Migration 008a: brings a database made by the first published migration 007 to the shape of
  the current one, which has the registration fields, machine keys and enrollment tokens.
  A database made by the current migration 007 already has all of it and is not changed.
  Runs before 009, which needs MACHINE_ENROLLMENT_TOKENS. No row is deleted.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'FullName') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP ADD FullName NVARCHAR(100) NOT NULL
            CONSTRAINT DF_REGISTRATION_OTP_FullName DEFAULT (N'') WITH VALUES;
    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'Username') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP ADD Username NVARCHAR(50) NOT NULL
            CONSTRAINT DF_REGISTRATION_OTP_Username DEFAULT (N'') WITH VALUES;
    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'IsDelivered') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP ADD IsDelivered BIT NOT NULL
            CONSTRAINT DF_REGISTRATION_OTP_IsDelivered DEFAULT (0) WITH VALUES;
    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'OtpHashBase64') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP ADD OtpHashBase64 VARCHAR(128) NOT NULL
            CONSTRAINT DF_REGISTRATION_OTP_OtpHashBase64 DEFAULT ('') WITH VALUES;
    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'VerificationTokenHashBase64') IS NULL
        ALTER TABLE dbo.REGISTRATION_OTP ADD VerificationTokenHashBase64 VARCHAR(128) NULL;

    /* The two columns below were replaced by Username and OtpHashBase64. They stay with their
       old rows, but the server no longer fills them. */
    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'Identifier') IS NOT NULL
    BEGIN
        DROP INDEX IF EXISTS IX_REGISTRATION_OTP_Identifier_Active ON dbo.REGISTRATION_OTP;
        EXEC (N'
            ALTER TABLE dbo.REGISTRATION_OTP ALTER COLUMN Identifier NVARCHAR(255) NULL;
            ALTER TABLE dbo.REGISTRATION_OTP ALTER COLUMN OtpHash VARCHAR(128) NULL;');
    END;

    IF COL_LENGTH(N'dbo.MAY_TINH', N'ProtectedKeyBase64') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD ProtectedKeyBase64 VARCHAR(256) NULL;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'KeyVersion') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD KeyVersion INT NOT NULL
            CONSTRAINT DF_MAY_TINH_KeyVersion DEFAULT (1) WITH VALUES;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'KeyRevokedAtUtc') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD KeyRevokedAtUtc DATETIME2(7) NULL;
    IF OBJECT_ID(N'dbo.CK_MAY_TINH_KeyVersion', N'C') IS NULL
        EXEC (N'
            ALTER TABLE dbo.MAY_TINH
            ADD CONSTRAINT CK_MAY_TINH_KeyVersion CHECK (KeyVersion >= 1);');

    IF OBJECT_ID(N'dbo.MACHINE_ENROLLMENT_TOKENS', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.MACHINE_ENROLLMENT_TOKENS
        (
            Id UNIQUEIDENTIFIER NOT NULL,
            ComputerName NVARCHAR(50) NOT NULL,
            TokenHashBase64 VARCHAR(64) NOT NULL,
            CreatedByAccountId UNIQUEIDENTIFIER NOT NULL,
            CreatedAtUtc DATETIME2(7) NOT NULL,
            ExpiresAtUtc DATETIME2(7) NOT NULL,
            ConsumedAtUtc DATETIME2(7) NULL,
            RevokedAtUtc DATETIME2(7) NULL,
            ComputerId INT NULL,
            CONSTRAINT PK_MACHINE_ENROLLMENT_TOKENS PRIMARY KEY (Id),
            CONSTRAINT FK_MACHINE_ENROLLMENT_TOKENS_Creator FOREIGN KEY (CreatedByAccountId)
                REFERENCES dbo.TAI_KHOAN (MaTK),
            CONSTRAINT FK_MACHINE_ENROLLMENT_TOKENS_Computer FOREIGN KEY (ComputerId)
                REFERENCES dbo.MAY_TINH (MaMay)
        );
        CREATE INDEX IX_MACHINE_ENROLLMENT_TOKENS_ComputerName
            ON dbo.MACHINE_ENROLLMENT_TOKENS (ComputerName, CreatedAtUtc DESC);
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
