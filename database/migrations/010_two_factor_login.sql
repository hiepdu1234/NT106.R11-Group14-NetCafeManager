/*
  Migration 010: two-factor login for administrators.
  XAC_THUC_HAI_LOP has one row for each account that turned it on. The secret is encrypted
  with a key that is not in the database. MA_KHOI_PHUC_HAI_LOP keeps hashes only.
  Existing accounts are not changed.
*/
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.XAC_THUC_HAI_LOP', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.XAC_THUC_HAI_LOP
        (
            MaTK UNIQUEIDENTIFIER NOT NULL,
            KhoaBiMatMaHoa VARCHAR(256) NOT NULL,
            BuocDaDung BIGINT NOT NULL,
            ThoiDiemBat DATETIME2 NOT NULL,
            CONSTRAINT PK_XAC_THUC_HAI_LOP PRIMARY KEY (MaTK),
            CONSTRAINT FK_XAC_THUC_HAI_LOP_TAI_KHOAN FOREIGN KEY (MaTK)
                REFERENCES dbo.TAI_KHOAN (MaTK)
                ON DELETE CASCADE
        );
    END;

    IF OBJECT_ID(N'dbo.MA_KHOI_PHUC_HAI_LOP', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.MA_KHOI_PHUC_HAI_LOP
        (
            MaKhoiPhuc BIGINT IDENTITY(1, 1) NOT NULL,
            MaTK UNIQUEIDENTIFIER NOT NULL,
            MaBam VARCHAR(44) NOT NULL,
            ThoiDiemDung DATETIME2 NULL,
            CONSTRAINT PK_MA_KHOI_PHUC_HAI_LOP PRIMARY KEY (MaKhoiPhuc),
            CONSTRAINT UQ_MA_KHOI_PHUC_HAI_LOP_MaTK_MaBam UNIQUE (MaTK, MaBam),
            CONSTRAINT FK_MA_KHOI_PHUC_HAI_LOP_XAC_THUC FOREIGN KEY (MaTK)
                REFERENCES dbo.XAC_THUC_HAI_LOP (MaTK)
                ON DELETE CASCADE
        );
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
