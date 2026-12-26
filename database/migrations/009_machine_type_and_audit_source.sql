/*
  Migration 009: machine type decided by the server, and source machine in the admin log.
  MAY_TINH.LoaiMay is returned by the machine handshake; the desktop setting no longer decides it.
  Machines that customers have already used are Client. The type of any other existing machine
  stays NULL until its first administrator action or its first customer session.
*/
-- MAY_TINH has a filtered index, so these two are needed when sqlcmd runs this file.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.MAY_TINH', N'LoaiMay') IS NULL
    BEGIN
        ALTER TABLE dbo.MAY_TINH
            ADD LoaiMay NVARCHAR(20) NULL
                CONSTRAINT CK_MAY_TINH_LoaiMay CHECK (LoaiMay IN (N'Client', N'Administration'));

        EXEC (N'
            UPDATE computer
            SET LoaiMay = N''Client''
            FROM dbo.MAY_TINH AS computer
            WHERE EXISTS (SELECT 1 FROM dbo.PHIEN_SU_DUNG AS customer_session WHERE customer_session.MaMay = computer.MaMay);');
    END;

    IF COL_LENGTH(N'dbo.MACHINE_ENROLLMENT_TOKENS', N'DeviceType') IS NULL
    BEGIN
        ALTER TABLE dbo.MACHINE_ENROLLMENT_TOKENS
            ADD DeviceType NVARCHAR(20) NULL
                CONSTRAINT CK_MACHINE_ENROLLMENT_TOKENS_DeviceType
                    CHECK (DeviceType IN (N'Client', N'Administration'));
    END;

    IF COL_LENGTH(N'dbo.NHAT_KY_QUAN_TRI', N'MayNguon') IS NULL
    BEGIN
        ALTER TABLE dbo.NHAT_KY_QUAN_TRI
            ADD MayNguon NVARCHAR(100) NULL;
    END;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
