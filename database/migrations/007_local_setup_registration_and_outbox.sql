/*
  Migration 007: local setup/registration schema and durable cloud-sync outbox.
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
            Identifier NVARCHAR(255) NOT NULL,
            Email NVARCHAR(255) NOT NULL,
            OtpHash VARCHAR(128) NOT NULL,
            ExpiresAtUtc DATETIME2(7) NOT NULL,
            FailedAttempts INT NOT NULL CONSTRAINT DF_REGISTRATION_OTP_FailedAttempts DEFAULT (0),
            ResendAvailableAtUtc DATETIME2(7) NOT NULL,
            IsUsed BIT NOT NULL CONSTRAINT DF_REGISTRATION_OTP_IsUsed DEFAULT (0),
            CreatedAtUtc DATETIME2(7) NOT NULL,
            CONSTRAINT PK_REGISTRATION_OTP PRIMARY KEY (Id),
            CONSTRAINT CK_REGISTRATION_OTP_FailedAttempts CHECK (FailedAttempts >= 0)
        );
        CREATE INDEX IX_REGISTRATION_OTP_Identifier_Active
            ON dbo.REGISTRATION_OTP (Identifier, CreatedAtUtc DESC)
            INCLUDE (Email, OtpHash, ExpiresAtUtc, FailedAttempts, ResendAvailableAtUtc)
            WHERE IsUsed = 0;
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
