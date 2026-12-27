/*
  Migration 008a: machine keys and machine enrollment tokens, which 009 (machine type) needs.
  It also brings a database made by the LAN package (server 1.x), whose migration 007 made
  REGISTRATION_OTP without Identifier and OtpHash, to the shape of migration 007. Both columns
  get an empty default there, so that server 1.x can still use the database after a rollback.
  No row is deleted.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.REGISTRATION_OTP', N'Identifier') IS NULL
    BEGIN
        ALTER TABLE dbo.REGISTRATION_OTP ADD
            Identifier NVARCHAR(255) NOT NULL
                CONSTRAINT DF_REGISTRATION_OTP_Identifier DEFAULT (N'') WITH VALUES,
            OtpHash VARCHAR(128) NOT NULL
                CONSTRAINT DF_REGISTRATION_OTP_OtpHash DEFAULT ('') WITH VALUES;

        /* Migration 009 makes these two again, with the columns that its queries read. */
        DROP INDEX IF EXISTS IX_REGISTRATION_OTP_Username_CreatedAtUtc ON dbo.REGISTRATION_OTP;
        DROP INDEX IF EXISTS IX_REGISTRATION_OTP_Email_CreatedAtUtc ON dbo.REGISTRATION_OTP;

        EXEC (N'
            UPDATE dbo.REGISTRATION_OTP SET Identifier = Username, OtpHash = OtpHashBase64;
            ALTER TABLE dbo.REGISTRATION_OTP ALTER COLUMN OtpHashBase64 VARCHAR(128) NOT NULL;
            ALTER TABLE dbo.REGISTRATION_OTP ALTER COLUMN VerificationTokenHashBase64 VARCHAR(128) NULL;
            CREATE INDEX IX_REGISTRATION_OTP_Identifier_Active
                ON dbo.REGISTRATION_OTP (Identifier, CreatedAtUtc DESC)
                INCLUDE (Email, OtpHash, ExpiresAtUtc, FailedAttempts, ResendAvailableAtUtc)
                WHERE IsUsed = 0;');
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
