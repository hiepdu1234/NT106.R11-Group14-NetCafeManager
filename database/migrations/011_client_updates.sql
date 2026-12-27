/*
  Migration 011: signed updates of the client program.
  MAY_TINH.PhienBanPhanMem is the version the machine told at its last handshake.
  DOT_CAP_NHAT is one decision of an administrator, tied to one exact package by its SHA-256.
  CAP_NHAT_MAY has one row for each machine of it; a machine has at most one unfinished row.
*/
-- Filtered indexes need these two when sqlcmd runs this file.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.MAY_TINH', N'PhienBanPhanMem') IS NULL
    BEGIN
        ALTER TABLE dbo.MAY_TINH
            ADD PhienBanPhanMem VARCHAR(32) NULL;
    END;

    IF OBJECT_ID(N'dbo.DOT_CAP_NHAT', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.DOT_CAP_NHAT
        (
            MaDot BIGINT IDENTITY(1, 1) NOT NULL,
            PhienBan VARCHAR(20) NOT NULL,
            MaBamGoi CHAR(64) NOT NULL,
            CaiTuThoiDiem DATETIME2 NULL,
            MaAdmin UNIQUEIDENTIFIER NOT NULL,
            ThoiDiemTao DATETIME2 NOT NULL,
            CONSTRAINT PK_DOT_CAP_NHAT PRIMARY KEY (MaDot),
            CONSTRAINT FK_DOT_CAP_NHAT_TAI_KHOAN FOREIGN KEY (MaAdmin)
                REFERENCES dbo.TAI_KHOAN (MaTK)
        );
    END;

    IF OBJECT_ID(N'dbo.CAP_NHAT_MAY', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.CAP_NHAT_MAY
        (
            MaMay INT NOT NULL,
            MaDot BIGINT NOT NULL,
            TrangThai NVARCHAR(20) NOT NULL,
            TienDo TINYINT NOT NULL CONSTRAINT DF_CAP_NHAT_MAY_TienDo DEFAULT (0),
            MaLoi VARCHAR(64) NULL,
            ThoiDiemCapNhat DATETIME2 NOT NULL,
            CONSTRAINT PK_CAP_NHAT_MAY PRIMARY KEY (MaMay, MaDot),
            CONSTRAINT FK_CAP_NHAT_MAY_MAY_TINH FOREIGN KEY (MaMay)
                REFERENCES dbo.MAY_TINH (MaMay),
            CONSTRAINT FK_CAP_NHAT_MAY_DOT_CAP_NHAT FOREIGN KEY (MaDot)
                REFERENCES dbo.DOT_CAP_NHAT (MaDot),
            CONSTRAINT CK_CAP_NHAT_MAY_TrangThai CHECK (TrangThai IN
                (N'ChoNhan', N'DangTai', N'SanSang', N'DangCai', N'ThanhCong', N'ThatBai', N'DaQuayLai', N'DaHuy')),
            CONSTRAINT CK_CAP_NHAT_MAY_TienDo CHECK (TienDo <= 100)
        );

        CREATE UNIQUE INDEX UX_CAP_NHAT_MAY_ChuaXong
            ON dbo.CAP_NHAT_MAY (MaMay)
            WHERE TrangThai IN (N'ChoNhan', N'DangTai', N'SanSang', N'DangCai');
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
