/*
  Migration 008: add account creation timestamp.
  Existing accounts receive the migration-time UTC timestamp; new accounts use
  the SQL Server UTC default when the application does not explicitly set it.
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.TAI_KHOAN', N'CreatedAtUtc') IS NULL
    BEGIN
        ALTER TABLE dbo.TAI_KHOAN
            ADD CreatedAtUtc DATETIME2(7) NOT NULL
                CONSTRAINT DF_TAI_KHOAN_CreatedAtUtc DEFAULT (SYSUTCDATETIME()) WITH VALUES;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
