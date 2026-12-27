/*
  Migration 007: local setup, registration OTP challenges, machine enrollment
  credentials, and durable cloud-sync outbox.
  SQL Server remains the source of truth. No demo or administrator rows are inserted.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.TAI_KHOAN', N'EmailVerified') IS NULL
    BEGIN
        ALTER TABLE dbo.TAI_KHOAN
            ADD EmailVerified BIT NOT NULL
                CONSTRAINT DF_TAI_KHOAN_EmailVerified DEFAULT (0) WITH VALUES;
    END;

    IF OBJECT_ID(N'dbo.SYSTEM_SETTINGS', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.SYSTEM_SETTINGS
        (
            SettingsId TINYINT NOT NULL,
            IsSystemConfigured BIT NOT NULL CONSTRAINT DF_SYSTEM_SETTINGS_IsSystemConfigured DEFAULT (0),
            DefaultHourlyRate DECIMAL(12, 2) NOT NULL CONSTRAINT DF_SYSTEM_SETTINGS_DefaultHourlyRate DEFAULT (0),
            RegistrationOtpLifetimeSeconds INT NOT NULL CONSTRAINT DF_SYSTEM_SETTINGS_OtpLifetime DEFAULT (300),
            HeartbeatIntervalSeconds INT NOT NULL CONSTRAINT DF_SYSTEM_SETTINGS_HeartbeatInterval DEFAULT (30),
            HeartbeatTimeoutSeconds INT NOT NULL CONSTRAINT DF_SYSTEM_SETTINGS_HeartbeatTimeout DEFAULT (60),
            InitializedAtUtc DATETIME2(7) NULL,
            CONSTRAINT PK_SYSTEM_SETTINGS PRIMARY KEY (SettingsId),
            CONSTRAINT CK_SYSTEM_SETTINGS_Singleton CHECK (SettingsId = 1),
            CONSTRAINT CK_SYSTEM_SETTINGS_HourlyRate CHECK (DefaultHourlyRate >= 0),
            CONSTRAINT CK_SYSTEM_SETTINGS_OtpLifetime CHECK (RegistrationOtpLifetimeSeconds BETWEEN 30 AND 3600),
            CONSTRAINT CK_SYSTEM_SETTINGS_HeartbeatInterval CHECK (HeartbeatIntervalSeconds BETWEEN 5 AND 300),
            CONSTRAINT CK_SYSTEM_SETTINGS_HeartbeatTimeout CHECK (HeartbeatTimeoutSeconds > HeartbeatIntervalSeconds)
        );
    END;

    IF OBJECT_ID(N'dbo.REGISTRATION_OTP', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.REGISTRATION_OTP
        (
            Id UNIQUEIDENTIFIER NOT NULL,
            FullName NVARCHAR(100) NOT NULL,
            Username NVARCHAR(50) NOT NULL,
            Email NVARCHAR(255) NOT NULL,
            OtpHashBase64 VARCHAR(64) NOT NULL,
            CreatedAtUtc DATETIME2(7) NOT NULL,
            ExpiresAtUtc DATETIME2(7) NOT NULL,
            ResendAvailableAtUtc DATETIME2(7) NOT NULL,
            FailedAttempts INT NOT NULL CONSTRAINT DF_REGISTRATION_OTP_FailedAttempts DEFAULT (0),
            IsDelivered BIT NOT NULL CONSTRAINT DF_REGISTRATION_OTP_IsDelivered DEFAULT (0),
            IsUsed BIT NOT NULL CONSTRAINT DF_REGISTRATION_OTP_IsUsed DEFAULT (0),
            VerificationTokenHashBase64 VARCHAR(64) NULL,
            CONSTRAINT PK_REGISTRATION_OTP PRIMARY KEY (Id),
            CONSTRAINT CK_REGISTRATION_OTP_FailedAttempts CHECK (FailedAttempts >= 0)
        );
        CREATE INDEX IX_REGISTRATION_OTP_Username_CreatedAtUtc
            ON dbo.REGISTRATION_OTP (Username, CreatedAtUtc DESC);
        CREATE INDEX IX_REGISTRATION_OTP_Email_CreatedAtUtc
            ON dbo.REGISTRATION_OTP (Email, CreatedAtUtc DESC);
        CREATE INDEX IX_REGISTRATION_OTP_ExpiresAtUtc
            ON dbo.REGISTRATION_OTP (ExpiresAtUtc);
    END;

    IF COL_LENGTH(N'dbo.MAY_TINH', N'ConnectionStatus') IS NULL
    BEGIN
        ALTER TABLE dbo.MAY_TINH
            ADD ConnectionStatus NVARCHAR(20) NOT NULL
                CONSTRAINT DF_MAY_TINH_ConnectionStatus DEFAULT (N'ChuaXacDinh') WITH VALUES;
    END;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'StatusVersion') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD StatusVersion BIGINT NOT NULL CONSTRAINT DF_MAY_TINH_StatusVersion DEFAULT (0) WITH VALUES;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'UpdatedAtUtc') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD UpdatedAtUtc DATETIME2(7) NULL;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'CloudSyncedAtUtc') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD CloudSyncedAtUtc DATETIME2(7) NULL;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'ProtectedKeyBase64') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD ProtectedKeyBase64 VARCHAR(256) NULL;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'KeyVersion') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD KeyVersion INT NOT NULL CONSTRAINT DF_MAY_TINH_KeyVersion DEFAULT (1) WITH VALUES;
    IF COL_LENGTH(N'dbo.MAY_TINH', N'KeyRevokedAtUtc') IS NULL
        ALTER TABLE dbo.MAY_TINH ADD KeyRevokedAtUtc DATETIME2(7) NULL;

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE name = N'CK_MAY_TINH_ConnectionStatus'
          AND parent_object_id = OBJECT_ID(N'dbo.MAY_TINH')
    )
    BEGIN
        EXEC(N'
            ALTER TABLE dbo.MAY_TINH
            ADD CONSTRAINT CK_MAY_TINH_ConnectionStatus
            CHECK (ConnectionStatus IN
                (N''ChuaXacDinh'', N''BinhThuong'', N''ChoHeartbeat'', N''MatKetNoi''));
        ');
    END;

    IF NOT EXISTS
    (
        SELECT 1 FROM sys.check_constraints
        WHERE name = N'CK_MAY_TINH_KeyVersion'
          AND parent_object_id = OBJECT_ID(N'dbo.MAY_TINH')
    )
    BEGIN
        EXEC(N'
            ALTER TABLE dbo.MAY_TINH
            ADD CONSTRAINT CK_MAY_TINH_KeyVersion
            CHECK (KeyVersion >= 1);
        ');
    END;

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

    IF OBJECT_ID(N'dbo.SYNC_OUTBOX', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.SYNC_OUTBOX
        (
            Id UNIQUEIDENTIFIER NOT NULL,
            AggregateType NVARCHAR(80) NOT NULL,
            AggregateId NVARCHAR(100) NOT NULL,
            AggregateVersion BIGINT NOT NULL,
            EventType NVARCHAR(100) NOT NULL,
            PayloadJson NVARCHAR(MAX) NOT NULL,
            CreatedAtUtc DATETIME2(7) NOT NULL,
            ProcessedAtUtc DATETIME2(7) NULL,
            AttemptCount INT NOT NULL CONSTRAINT DF_SYNC_OUTBOX_AttemptCount DEFAULT (0),
            LastError NVARCHAR(1000) NULL,
            CONSTRAINT PK_SYNC_OUTBOX PRIMARY KEY (Id),
            CONSTRAINT CK_SYNC_OUTBOX_Version CHECK (AggregateVersion >= 0),
            CONSTRAINT CK_SYNC_OUTBOX_AttemptCount CHECK (AttemptCount >= 0)
        );
        CREATE UNIQUE INDEX UX_SYNC_OUTBOX_AggregateVersion
            ON dbo.SYNC_OUTBOX (AggregateType, AggregateId, AggregateVersion, EventType);
        CREATE INDEX IX_SYNC_OUTBOX_Pending
            ON dbo.SYNC_OUTBOX (CreatedAtUtc)
            WHERE ProcessedAtUtc IS NULL;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
