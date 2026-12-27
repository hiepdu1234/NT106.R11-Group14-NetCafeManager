using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence.Entities;

namespace NetCafeManager.Infrastructure.Persistence;

public sealed class NetCafeDbContext(DbContextOptions<NetCafeDbContext> options)
    : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Computer> Computers => Set<Computer>();
    public DbSet<UsageSession> UsageSessions => Set<UsageSession>();
    public DbSet<ServiceItem> ServiceItems => Set<ServiceItem>();
    public DbSet<ServiceUsage> ServiceUsages => Set<ServiceUsage>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<HourPackage> HourPackages => Set<HourPackage>();
    public DbSet<TopUpTransaction> TopUpTransactions => Set<TopUpTransaction>();
    public DbSet<BalanceRefund> BalanceRefunds => Set<BalanceRefund>();
    public DbSet<PasswordResetOtp> PasswordResetOtps => Set<PasswordResetOtp>();
    public DbSet<RemoteCommand> RemoteCommands => Set<RemoteCommand>();
    public DbSet<BlockPolicy> BlockPolicies => Set<BlockPolicy>();
    public DbSet<PolicyViolation> PolicyViolations => Set<PolicyViolation>();
    public DbSet<AdministrativeAudit> AdministrativeAudits => Set<AdministrativeAudit>();
    public DbSet<MachineStatusHistory> MachineStatusHistories => Set<MachineStatusHistory>();
    public DbSet<SystemSettings> SystemSettings => Set<SystemSettings>();
    public DbSet<RegistrationOtp> RegistrationOtps => Set<RegistrationOtp>();
    public DbSet<RegistrationChallengeEntity> RegistrationChallenges => Set<RegistrationChallengeEntity>();
    public DbSet<MachineEnrollmentToken> MachineEnrollmentTokens => Set<MachineEnrollmentToken>();
    public DbSet<SyncOutbox> SyncOutbox => Set<SyncOutbox>();
    public DbSet<AccountTwoFactor> AccountTwoFactors => Set<AccountTwoFactor>();
    public DbSet<AccountRecoveryCode> AccountRecoveryCodes => Set<AccountRecoveryCode>();
    public DbSet<ClientRollout> ClientRollouts => Set<ClientRollout>();
    public DbSet<ClientRolloutMachine> ClientRolloutMachines => Set<ClientRolloutMachine>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureAccounts(modelBuilder);
        ConfigureComputers(modelBuilder);
        ConfigureUsageSessions(modelBuilder);
        ConfigureServiceItems(modelBuilder);
        ConfigureServiceUsages(modelBuilder);
        ConfigureInvoices(modelBuilder);
        ConfigureHourPackages(modelBuilder);
        ConfigureTopUpTransactions(modelBuilder);
        ConfigureBalanceRefunds(modelBuilder);
        ConfigurePasswordResetOtps(modelBuilder);
        ConfigureRemoteCommands(modelBuilder);
        ConfigureBlockPolicies(modelBuilder);
        ConfigurePolicyViolations(modelBuilder);
        ConfigureAdministrativeAudits(modelBuilder);
        ConfigureMachineStatusHistories(modelBuilder);
        ConfigureSystemSettings(modelBuilder);
        modelBuilder.Ignore<RegistrationOtp>(); // Legacy entity retained only for source compatibility; the shared table is mapped by RegistrationChallengeEntity.
        ConfigureRegistrationChallenges(modelBuilder);
        ConfigureMachineEnrollmentTokens(modelBuilder);
        ConfigureSyncOutbox(modelBuilder);
        ConfigureTwoFactorLogin(modelBuilder);
        ConfigureClientUpdates(modelBuilder);
    }

    private static void ConfigureClientUpdates(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ClientRollout>(entity =>
        {
            entity.ToTable("DOT_CAP_NHAT");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id)
                .HasColumnName("MaDot")
                .UseIdentityColumn();
            entity.Property(row => row.Version)
                .HasColumnName("PhienBan")
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(row => row.PackageSha256)
                .HasColumnName("MaBamGoi")
                .HasMaxLength(64)
                .IsFixedLength()
                .IsUnicode(false)
                .IsRequired();
            entity.Property(row => row.NotBeforeUtc)
                .HasColumnName("CaiTuThoiDiem")
                .HasColumnType("datetime2");
            entity.Property(row => row.AdministratorAccountId)
                .HasColumnName("MaAdmin");
            entity.Property(row => row.CreatedAtUtc)
                .HasColumnName("ThoiDiemTao")
                .HasColumnType("datetime2");
            entity.HasOne(row => row.AdministratorAccount)
                .WithMany()
                .HasForeignKey(row => row.AdministratorAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClientRolloutMachine>(entity =>
        {
            entity.ToTable("CAP_NHAT_MAY");
            entity.HasKey(row => new { row.ComputerId, row.RolloutId });
            entity.Property(row => row.ComputerId)
                .HasColumnName("MaMay");
            entity.Property(row => row.RolloutId)
                .HasColumnName("MaDot");
            entity.Property(row => row.State)
                .HasColumnName("TrangThai")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(row => row.Percent)
                .HasColumnName("TienDo");
            entity.Property(row => row.ErrorCode)
                .HasColumnName("MaLoi")
                .HasMaxLength(64)
                .IsUnicode(false);
            entity.Property(row => row.ChangedAtUtc)
                .HasColumnName("ThoiDiemCapNhat")
                .HasColumnType("datetime2");
            entity.HasOne(row => row.Computer)
                .WithMany(computer => computer.Rollouts)
                .HasForeignKey(row => row.ComputerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(row => row.Rollout)
                .WithMany(rollout => rollout.Machines)
                .HasForeignKey(row => row.RolloutId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureTwoFactorLogin(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AccountTwoFactor>(entity =>
        {
            entity.ToTable("XAC_THUC_HAI_LOP");
            entity.HasKey(row => row.AccountId);
            entity.Property(row => row.AccountId)
                .HasColumnName("MaTK")
                .ValueGeneratedNever();
            entity.Property(row => row.ProtectedSecretBase64)
                .HasColumnName("KhoaBiMatMaHoa")
                .HasMaxLength(256)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(row => row.LastUsedStep)
                .HasColumnName("BuocDaDung");
            entity.Property(row => row.EnabledAtUtc)
                .HasColumnName("ThoiDiemBat")
                .HasColumnType("datetime2");

            entity.HasOne<Account>()
                .WithOne()
                .HasForeignKey<AccountTwoFactor>(row => row.AccountId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(row => row.RecoveryCodes)
                .WithOne()
                .HasForeignKey(code => code.AccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AccountRecoveryCode>(entity =>
        {
            entity.ToTable("MA_KHOI_PHUC_HAI_LOP");
            entity.HasKey(code => code.Id);
            entity.Property(code => code.Id)
                .HasColumnName("MaKhoiPhuc")
                .UseIdentityColumn();
            entity.Property(code => code.AccountId)
                .HasColumnName("MaTK");
            entity.Property(code => code.CodeHashBase64)
                .HasColumnName("MaBam")
                .HasMaxLength(44)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(code => code.UsedAtUtc)
                .HasColumnName("ThoiDiemDung")
                .HasColumnType("datetime2");
            entity.HasIndex(code => new { code.AccountId, code.CodeHashBase64 }).IsUnique();
        });
    }

    private static void ConfigureAccounts(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(entity =>
        {
            entity.ToTable("TAI_KHOAN", table =>
            {
                table.HasCheckConstraint(
                    "CK_TAI_KHOAN_VaiTro",
                    "[VaiTro] IN (N'Administrator', N'Client')");
                table.HasCheckConstraint("CK_TAI_KHOAN_SoDu", "[SoDu] >= 0");
                table.HasCheckConstraint(
                    "CK_TAI_KHOAN_IterationCount",
                    "[IterationCount] BETWEEN 1 AND 10000000");
            });

            entity.HasKey(account => account.Id);
            entity.Property(account => account.Id)
                .HasColumnName("MaTK")
                .ValueGeneratedNever();
            entity.Property(account => account.Username)
                .HasColumnName("TenDangNhap")
                .HasMaxLength(50)
                .IsRequired();
            entity.HasIndex(account => account.Username).IsUnique();
            entity.Property(account => account.PasswordAlgorithm)
                .HasColumnName("PasswordAlgorithm")
                .HasMaxLength(40)
                .IsRequired();
            entity.Property(account => account.PasswordIterations)
                .HasColumnName("IterationCount")
                .HasDefaultValue(100_000);
            entity.Property(account => account.PasswordSaltBase64)
                .HasColumnName("PasswordSaltBase64")
                .HasMaxLength(44)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(account => account.PasswordHashBase64)
                .HasColumnName("PasswordHashBase64")
                .HasMaxLength(44)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(account => account.Email)
                .HasColumnName("Email")
                .HasMaxLength(255)
                .IsRequired();
            entity.HasIndex(account => account.Email).IsUnique();
            entity.Property(account => account.FullName)
                .HasColumnName("HoTen")
                .HasMaxLength(100);
            entity.Property(account => account.Role)
                .HasColumnName("VaiTro")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(account => account.Balance)
                .HasColumnName("SoDu")
                .HasPrecision(12, 2)
                .HasDefaultValue(0m);
            entity.Property(account => account.IsActive)
                .HasColumnName("TrangThai")
                .HasDefaultValue(true);
            entity.Property(account => account.EmailVerified)
                .HasColumnName("EmailVerified")
                .HasDefaultValue(false);
            entity.Property(account => account.CreatedAtUtc)
                .HasColumnName("CreatedAtUtc")
                .HasColumnType("datetime2(7)")
                .HasDefaultValueSql("SYSUTCDATETIME()")
                .ValueGeneratedOnAdd();
        });
    }

    private static void ConfigureComputers(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Computer>(entity =>
        {
            entity.ToTable("MAY_TINH", table =>
            {
                table.HasCheckConstraint(
                    "CK_MAY_TINH_TrangThai",
                    "[TrangThai] IN (N'Trong', N'DangSuDung', N'Khoa', N'BaoTri', N'SuCo', N'MatKetNoi')");
                table.HasCheckConstraint(
                    "CK_MAY_TINH_ConnectionStatus",
                    "[ConnectionStatus] IN (N'ChuaXacDinh', N'BinhThuong', N'ChoHeartbeat', N'MatKetNoi')");
                table.HasCheckConstraint("CK_MAY_TINH_KeyVersion", "[KeyVersion] >= 1");
                table.HasCheckConstraint(
                    "CK_MAY_TINH_LoaiMay",
                    "[LoaiMay] IN (N'Client', N'Administration')");
            });

            entity.HasKey(computer => computer.Id);
            entity.Property(computer => computer.Id)
                .HasColumnName("MaMay")
                .UseIdentityColumn();
            entity.Property(computer => computer.Name)
                .HasColumnName("TenMay")
                .HasMaxLength(50)
                .IsRequired();
            entity.HasIndex(computer => computer.Name).IsUnique();
            entity.Property(computer => computer.IpAddress)
                .HasColumnName("DiaChiIP")
                .HasMaxLength(45)
                .IsUnicode(false);
            entity.HasIndex(computer => computer.IpAddress)
                .IsUnique()
                .HasFilter("[DiaChiIP] IS NOT NULL");
            entity.Property(computer => computer.MacAddress)
                .HasColumnName("DiaChiMAC")
                .HasMaxLength(17)
                .IsUnicode(false);
            entity.HasIndex(computer => computer.MacAddress)
                .IsUnique()
                .HasFilter("[DiaChiMAC] IS NOT NULL");
            entity.Property(computer => computer.Status)
                .HasColumnName("TrangThai")
                .HasMaxLength(20)
                .HasDefaultValue("Trong")
                .IsRequired();
            entity.Property(computer => computer.LastHeartbeatAtUtc)
                .HasColumnName("LanHeartbeatCuoi")
                .HasColumnType("datetime2");
            entity.Property(computer => computer.ConnectionStatus)
                .HasColumnName("ConnectionStatus")
                .HasMaxLength(20)
                .HasDefaultValue("ChuaXacDinh")
                .IsRequired();
            entity.Property(computer => computer.StatusVersion)
                .HasColumnName("StatusVersion")
                .HasDefaultValue(0L);
            entity.Property(computer => computer.UpdatedAtUtc)
                .HasColumnName("UpdatedAtUtc")
                .HasColumnType("datetime2");
            entity.Property(computer => computer.CloudSyncedAtUtc)
                .HasColumnName("CloudSyncedAtUtc")
                .HasColumnType("datetime2");
            entity.Property(computer => computer.ProtectedKeyBase64)
                .HasColumnName("ProtectedKeyBase64")
                .HasMaxLength(256)
                .IsUnicode(false);
            entity.Property(computer => computer.KeyVersion)
                .HasColumnName("KeyVersion")
                .HasDefaultValue(1);
            entity.Property(computer => computer.KeyRevokedAtUtc)
                .HasColumnName("KeyRevokedAtUtc")
                .HasColumnType("datetime2");
            entity.Property(computer => computer.MaintenanceReason)
                .HasColumnName("LyDoBaoTri")
                .HasMaxLength(500);
            entity.Property(computer => computer.DeviceType)
                .HasColumnName("LoaiMay")
                .HasMaxLength(20);
            entity.Property(computer => computer.ProgramVersion)
                .HasColumnName("PhienBanPhanMem")
                .HasMaxLength(32)
                .IsUnicode(false);
        });
    }

    private static void ConfigureUsageSessions(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UsageSession>(entity =>
        {
            entity.ToTable("PHIEN_SU_DUNG", table =>
            {
                table.HasCheckConstraint(
                    "CK_PHIEN_SU_DUNG_TrangThai",
                    "[TrangThai] IN (N'DangSuDung', N'TamDung', N'KetThuc')");
                table.HasCheckConstraint("CK_PHIEN_SU_DUNG_DonGia", "[DonGiaGioApDung] >= 0");
                table.HasCheckConstraint("CK_PHIEN_SU_DUNG_TienGio", "[TienGio] >= 0");
            });

            entity.HasKey(session => session.Id);
            entity.Property(session => session.Id)
                .HasColumnName("MaPhien")
                .UseIdentityColumn();
            entity.Property(session => session.ComputerId).HasColumnName("MaMay");
            entity.Property(session => session.AccountId).HasColumnName("MaTK");
            entity.Property(session => session.StartedAtUtc)
                .HasColumnName("ThoiGianBatDau")
                .HasColumnType("datetime2");
            entity.Property(session => session.EndedAtUtc)
                .HasColumnName("ThoiGianKetThuc")
                .HasColumnType("datetime2");
            entity.Property(session => session.HourlyRateApplied)
                .HasColumnName("DonGiaGioApDung")
                .HasPrecision(12, 2);
            entity.Property(session => session.UsageCost)
                .HasColumnName("TienGio")
                .HasPrecision(12, 2)
                .HasDefaultValue(0m);
            entity.Property(session => session.Status)
                .HasColumnName("TrangThai")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(session => session.EndReason)
                .HasColumnName("LyDoKetThuc")
                .HasMaxLength(30);

            entity.HasOne(session => session.Computer)
                .WithMany(computer => computer.UsageSessions)
                .HasForeignKey(session => session.ComputerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(session => session.Account)
                .WithMany(account => account.UsageSessions)
                .HasForeignKey(session => session.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureServiceItems(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ServiceItem>(entity =>
        {
            entity.ToTable("DICH_VU", table =>
            {
                table.HasCheckConstraint(
                    "CK_DICH_VU_Loai",
                    "[LoaiDV] IN (N'SanPham', N'NguQuaDem')");
                table.HasCheckConstraint("CK_DICH_VU_DonGia", "[DonGia] >= 0");
                table.HasCheckConstraint(
                    "CK_DICH_VU_TonKho",
                    "([LoaiDV] = N'SanPham' AND [SoLuongTon] IS NOT NULL "
                    + "AND [MucTonChuan] IS NOT NULL AND [SoLuongTon] >= 0 AND [MucTonChuan] > 0) "
                    + "OR ([LoaiDV] = N'NguQuaDem' AND [SoLuongTon] IS NULL AND [MucTonChuan] IS NULL)");
            });

            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id)
                .HasColumnName("MaDV")
                .UseIdentityColumn();
            entity.Property(item => item.Name)
                .HasColumnName("TenDV")
                .HasMaxLength(100)
                .IsRequired();
            entity.HasIndex(item => item.Name).IsUnique();
            entity.Property(item => item.Type)
                .HasColumnName("LoaiDV")
                .HasMaxLength(30)
                .IsRequired();
            entity.Property(item => item.Unit)
                .HasColumnName("DonViTinh")
                .HasMaxLength(20);
            entity.Property(item => item.UnitPrice)
                .HasColumnName("DonGia")
                .HasPrecision(12, 2);
            entity.Property(item => item.StockQuantity)
                .HasColumnName("SoLuongTon");
            entity.Property(item => item.ReferenceStockQuantity)
                .HasColumnName("MucTonChuan");
        });
    }

    private static void ConfigureServiceUsages(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ServiceUsage>(entity =>
        {
            entity.ToTable("CHI_TIET_DICH_VU", table =>
            {
                table.HasCheckConstraint("CK_CHI_TIET_DICH_VU_SoLuong", "[SoLuong] > 0");
                table.HasCheckConstraint("CK_CHI_TIET_DICH_VU_DonGia", "[DonGiaApDung] >= 0");
            });

            entity.HasKey(detail => detail.Id);
            entity.Property(detail => detail.Id)
                .HasColumnName("MaCTDV")
                .UseIdentityColumn();
            entity.Property(detail => detail.CommandId)
                .HasColumnName("CommandId")
                .ValueGeneratedNever();
            entity.HasIndex(detail => detail.CommandId).IsUnique();
            entity.Property(detail => detail.UsageSessionId).HasColumnName("MaPhien");
            entity.Property(detail => detail.ServiceItemId).HasColumnName("MaDV");
            entity.Property(detail => detail.Quantity).HasColumnName("SoLuong");
            entity.Property(detail => detail.UnitPriceApplied)
                .HasColumnName("DonGiaApDung")
                .HasPrecision(12, 2);
            entity.Property(detail => detail.TotalAmount)
                .HasColumnName("ThanhTien")
                .HasPrecision(12, 2)
                .HasComputedColumnSql(
                    "CONVERT(decimal(12,2), [SoLuong] * [DonGiaApDung])",
                    stored: true);
            entity.Property(detail => detail.StockAfter)
                .HasColumnName("SoLuongTonSau");
            entity.Property(detail => detail.BalanceAfter)
                .HasColumnName("SoDuSauGiaoDich")
                .HasPrecision(12, 2);
            entity.Property(detail => detail.PurchasedAtUtc)
                .HasColumnName("ThoiDiemMua")
                .HasColumnType("datetime2");

            entity.HasOne(detail => detail.UsageSession)
                .WithMany(session => session.ServiceUsages)
                .HasForeignKey(detail => detail.UsageSessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(detail => detail.ServiceItem)
                .WithMany(item => item.ServiceUsages)
                .HasForeignKey(detail => detail.ServiceItemId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureInvoices(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>(entity =>
        {
            entity.ToTable("HOA_DON", table =>
            {
                table.HasCheckConstraint("CK_HOA_DON_TienGio", "[TienGio] >= 0");
                table.HasCheckConstraint("CK_HOA_DON_TienDichVu", "[TienDichVu] >= 0");
                table.HasCheckConstraint("CK_HOA_DON_GiamGia", "[GiamGia] >= 0");
                table.HasCheckConstraint("CK_HOA_DON_TongTien", "[TongTien] >= 0");
                table.HasCheckConstraint(
                    "CK_HOA_DON_TrangThai",
                    "[TrangThai] IN (N'ChuaThanhToan', N'DaThanhToan')");
            });

            entity.HasKey(invoice => invoice.Id);
            entity.Property(invoice => invoice.Id)
                .HasColumnName("MaHD")
                .UseIdentityColumn();
            entity.Property(invoice => invoice.UsageSessionId).HasColumnName("MaPhien");
            entity.HasIndex(invoice => invoice.UsageSessionId).IsUnique();
            entity.Property(invoice => invoice.UsageCost)
                .HasColumnName("TienGio")
                .HasPrecision(12, 2);
            entity.Property(invoice => invoice.ServiceCost)
                .HasColumnName("TienDichVu")
                .HasPrecision(12, 2);
            entity.Property(invoice => invoice.Discount)
                .HasColumnName("GiamGia")
                .HasPrecision(12, 2);
            entity.Property(invoice => invoice.TotalAmount)
                .HasColumnName("TongTien")
                .HasPrecision(12, 2);
            entity.Property(invoice => invoice.CreatedAtUtc)
                .HasColumnName("ThoiDiemLap")
                .HasColumnType("datetime2");
            entity.Property(invoice => invoice.Status)
                .HasColumnName("TrangThai")
                .HasMaxLength(20)
                .IsRequired();

            entity.HasOne(invoice => invoice.UsageSession)
                .WithOne(session => session.Invoice)
                .HasForeignKey<Invoice>(invoice => invoice.UsageSessionId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureHourPackages(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<HourPackage>(entity =>
        {
            entity.ToTable("GOI_GIO", table =>
            {
                table.HasCheckConstraint("CK_GOI_GIO_SoGio", "[SoGio] > 0");
                table.HasCheckConstraint("CK_GOI_GIO_GiaTien", "[GiaTien] >= 0");
            });

            entity.HasKey(package => package.Id);
            entity.Property(package => package.Id)
                .HasColumnName("MaGoi")
                .UseIdentityColumn();
            entity.Property(package => package.Name)
                .HasColumnName("TenGoi")
                .HasMaxLength(100)
                .IsRequired();
            entity.HasIndex(package => package.Name).IsUnique();
            entity.Property(package => package.Hours).HasColumnName("SoGio");
            entity.Property(package => package.Price)
                .HasColumnName("GiaTien")
                .HasPrecision(12, 2);
            entity.Property(package => package.IsActive)
                .HasColumnName("TrangThai")
                .HasDefaultValue(true);
        });
    }

    private static void ConfigureTopUpTransactions(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TopUpTransaction>(entity =>
        {
            entity.ToTable("GIAO_DICH_NAP", table =>
            {
                table.HasCheckConstraint("CK_GIAO_DICH_NAP_SoTien", "[SoTien] >= 0");
                table.HasCheckConstraint("CK_GIAO_DICH_NAP_SoGio", "[SoGioNap] > 0");
                table.HasCheckConstraint("CK_GIAO_DICH_NAP_SoDuSau", "[SoDuSauGiaoDich] >= 0");
            });

            entity.HasKey(transaction => transaction.Id);
            entity.Property(transaction => transaction.Id)
                .HasColumnName("MaNap")
                .UseIdentityColumn();
            entity.Property(transaction => transaction.CommandId)
                .HasColumnName("CommandId")
                .ValueGeneratedNever();
            entity.HasIndex(transaction => transaction.CommandId).IsUnique();
            entity.Property(transaction => transaction.BalanceAfter)
                .HasColumnName("SoDuSauGiaoDich")
                .HasPrecision(12, 2);
            entity.Property(transaction => transaction.AccountId).HasColumnName("MaTK");
            entity.Property(transaction => transaction.HourPackageId).HasColumnName("MaGoi");
            entity.Property(transaction => transaction.Amount)
                .HasColumnName("SoTien")
                .HasPrecision(12, 2);
            entity.Property(transaction => transaction.HoursAdded).HasColumnName("SoGioNap");
            entity.Property(transaction => transaction.PerformedByAccountId)
                .HasColumnName("NguoiThucHien");
            entity.Property(transaction => transaction.CreatedAtUtc)
                .HasColumnName("ThoiDiem")
                .HasColumnType("datetime2");
            entity.Property(transaction => transaction.Note)
                .HasColumnName("GhiChu")
                .HasMaxLength(500);

            entity.HasOne(transaction => transaction.Account)
                .WithMany(account => account.ReceivedTopUps)
                .HasForeignKey(transaction => transaction.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(transaction => transaction.PerformedByAccount)
                .WithMany(account => account.PerformedTopUps)
                .HasForeignKey(transaction => transaction.PerformedByAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(transaction => transaction.HourPackage)
                .WithMany(package => package.TopUpTransactions)
                .HasForeignKey(transaction => transaction.HourPackageId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureBalanceRefunds(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BalanceRefund>(entity =>
        {
            entity.ToTable("GIAO_DICH_HOAN_TIEN", table =>
            {
                table.HasCheckConstraint("CK_GIAO_DICH_HOAN_TIEN_SoTien", "[SoTien] > 0");
                table.HasCheckConstraint("CK_GIAO_DICH_HOAN_TIEN_SoDuTruoc", "[SoDuTruocGiaoDich] > 0");
                table.HasCheckConstraint("CK_GIAO_DICH_HOAN_TIEN_SoDuSau", "[SoDuSauGiaoDich] = 0");
                table.HasCheckConstraint(
                    "CK_GIAO_DICH_HOAN_TIEN_SoTienKhopSoDu",
                    "[SoTien] = [SoDuTruocGiaoDich] - [SoDuSauGiaoDich]");
                table.HasCheckConstraint(
                    "CK_GIAO_DICH_HOAN_TIEN_PhuongThuc",
                    "[PhuongThuc] IN (N'TienMat', N'ChuyenKhoan')");
                table.HasCheckConstraint(
                    "CK_GIAO_DICH_HOAN_TIEN_LyDo",
                    "LEN(LTRIM(RTRIM([LyDo]))) > 0");
            });

            entity.HasKey(refund => refund.Id);
            entity.Property(refund => refund.Id)
                .HasColumnName("MaHoan")
                .UseIdentityColumn();
            entity.Property(refund => refund.CommandId)
                .HasColumnName("CommandId")
                .ValueGeneratedNever();
            entity.HasIndex(refund => refund.CommandId).IsUnique();
            entity.Property(refund => refund.AccountId).HasColumnName("MaTK");
            entity.Property(refund => refund.Amount)
                .HasColumnName("SoTien")
                .HasPrecision(12, 2);
            entity.Property(refund => refund.BalanceBefore)
                .HasColumnName("SoDuTruocGiaoDich")
                .HasPrecision(12, 2);
            entity.Property(refund => refund.BalanceAfter)
                .HasColumnName("SoDuSauGiaoDich")
                .HasPrecision(12, 2);
            entity.Property(refund => refund.PerformedByAccountId)
                .HasColumnName("NguoiThucHien");
            entity.Property(refund => refund.Method)
                .HasColumnName("PhuongThuc")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(refund => refund.Reason)
                .HasColumnName("LyDo")
                .HasMaxLength(500)
                .IsRequired();
            entity.Property(refund => refund.CreatedAtUtc)
                .HasColumnName("ThoiDiem")
                .HasColumnType("datetime2");

            entity.HasOne(refund => refund.Account)
                .WithMany(account => account.ReceivedRefunds)
                .HasForeignKey(refund => refund.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(refund => refund.PerformedByAccount)
                .WithMany(account => account.PerformedRefunds)
                .HasForeignKey(refund => refund.PerformedByAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigurePasswordResetOtps(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PasswordResetOtp>(entity =>
        {
            entity.ToTable("PASSWORD_RESET_OTP", table =>
                table.HasCheckConstraint("CK_PASSWORD_RESET_OTP_SoLanThuSai", "[SoLanThuSai] >= 0"));

            entity.HasKey(otp => otp.Id);
            entity.Property(otp => otp.Id)
                .HasColumnName("MaOTP")
                .UseIdentityColumn();
            entity.Property(otp => otp.AccountId).HasColumnName("MaTK");
            entity.Property(otp => otp.OtpHash)
                .HasColumnName("OTPHash")
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(otp => otp.ExpiresAtUtc)
                .HasColumnName("ExpiresAt")
                .HasColumnType("datetime2");
            entity.Property(otp => otp.IsUsed)
                .HasColumnName("IsUsed")
                .HasDefaultValue(false);
            entity.Property(otp => otp.FailedAttemptCount)
                .HasColumnName("SoLanThuSai")
                .HasDefaultValue(0);
            entity.Property(otp => otp.CreatedAtUtc)
                .HasColumnName("CreatedAt")
                .HasColumnType("datetime2");

            entity.HasOne(otp => otp.Account)
                .WithMany(account => account.PasswordResetOtps)
                .HasForeignKey(otp => otp.AccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureRemoteCommands(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RemoteCommand>(entity =>
        {
            entity.ToTable("LENH_DIEU_KHIEN", table =>
                table.HasCheckConstraint(
                    "CK_LENH_DIEU_KHIEN_TrangThai",
                    "[TrangThai] IN (N'ChoGui', N'DaGui', N'DaACK', N'ThanhCong', N'ThatBai')"));

            entity.HasKey(command => command.Id);
            entity.Property(command => command.Id)
                .HasColumnName("MaLenh")
                .ValueGeneratedNever();
            entity.Property(command => command.ComputerId).HasColumnName("MaMay");
            entity.Property(command => command.AdministratorAccountId).HasColumnName("MaAdmin");
            entity.Property(command => command.CommandType)
                .HasColumnName("LoaiLenh")
                .HasMaxLength(30)
                .IsRequired();
            entity.Property(command => command.Payload)
                .HasColumnName("DuLieu")
                .HasColumnType("nvarchar(max)");
            entity.Property(command => command.Status)
                .HasColumnName("TrangThai")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(command => command.SentAtUtc)
                .HasColumnName("ThoiDiemGui")
                .HasColumnType("datetime2");
            entity.Property(command => command.AcknowledgedAtUtc)
                .HasColumnName("ThoiDiemACK")
                .HasColumnType("datetime2");
            entity.Property(command => command.CompletedAtUtc)
                .HasColumnName("ThoiDiemKetQua")
                .HasColumnType("datetime2");
            entity.Property(command => command.ErrorCode)
                .HasColumnName("MaLoi")
                .HasMaxLength(10);

            entity.HasOne(command => command.Computer)
                .WithMany(computer => computer.RemoteCommands)
                .HasForeignKey(command => command.ComputerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(command => command.AdministratorAccount)
                .WithMany(account => account.RemoteCommands)
                .HasForeignKey(command => command.AdministratorAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureBlockPolicies(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BlockPolicy>(entity =>
        {
            entity.ToTable("CHINH_SACH_CHAN", table =>
            {
                table.HasCheckConstraint(
                    "CK_CHINH_SACH_CHAN_Loai",
                    "[Loai] IN (N'TienTrinh', N'Website')");
                table.HasCheckConstraint(
                    "CK_CHINH_SACH_CHAN_CheDo",
                    "[CheDo] IN (N'Chan', N'CanhBao')");
            });

            entity.HasKey(policy => policy.Id);
            entity.Property(policy => policy.Id)
                .HasColumnName("MaChinhSach")
                .UseIdentityColumn();
            entity.Property(policy => policy.Type)
                .HasColumnName("Loai")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(policy => policy.Value)
                .HasColumnName("GiaTri")
                .HasMaxLength(255)
                .IsRequired();
            entity.Property(policy => policy.Mode)
                .HasColumnName("CheDo")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(policy => policy.IsActive)
                .HasColumnName("TrangThai")
                .HasDefaultValue(true);
            entity.Property(policy => policy.CreatedByAccountId).HasColumnName("CreatedBy");
            entity.Property(policy => policy.CreatedAtUtc)
                .HasColumnName("CreatedAt")
                .HasColumnType("datetime2");

            entity.HasIndex(policy => new { policy.Type, policy.Value }).IsUnique();
            entity.HasOne(policy => policy.CreatedByAccount)
                .WithMany(account => account.CreatedBlockPolicies)
                .HasForeignKey(policy => policy.CreatedByAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigurePolicyViolations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PolicyViolation>(entity =>
        {
            entity.ToTable("VI_PHAM_CHINH_SACH");

            entity.HasKey(violation => violation.Id);
            entity.Property(violation => violation.Id)
                .HasColumnName("MaViPham")
                .UseIdentityColumn();
            entity.Property(violation => violation.ComputerId).HasColumnName("MaMay");
            entity.Property(violation => violation.AccountId).HasColumnName("MaTK");
            entity.Property(violation => violation.BlockPolicyId).HasColumnName("MaChinhSach");
            entity.Property(violation => violation.DetectedValue)
                .HasColumnName("GiaTriPhatHien")
                .HasMaxLength(255)
                .IsRequired();
            entity.Property(violation => violation.DetectedAtUtc)
                .HasColumnName("ThoiDiem")
                .HasColumnType("datetime2");
            entity.Property(violation => violation.ActionTaken)
                .HasColumnName("HanhDongXuLy")
                .HasMaxLength(50)
                .IsRequired();

            entity.HasOne(violation => violation.Computer)
                .WithMany(computer => computer.PolicyViolations)
                .HasForeignKey(violation => violation.ComputerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(violation => violation.Account)
                .WithMany(account => account.PolicyViolations)
                .HasForeignKey(violation => violation.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(violation => violation.BlockPolicy)
                .WithMany(policy => policy.PolicyViolations)
                .HasForeignKey(violation => violation.BlockPolicyId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureAdministrativeAudits(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AdministrativeAudit>(entity =>
        {
            entity.ToTable("NHAT_KY_QUAN_TRI");
            entity.HasKey(audit => audit.Id);
            entity.Property(audit => audit.Id)
                .HasColumnName("MaNhatKy")
                .UseIdentityColumn();
            entity.Property(audit => audit.AdministratorAccountId)
                .HasColumnName("MaAdmin");
            entity.Property(audit => audit.Action)
                .HasColumnName("HanhDong")
                .HasMaxLength(80)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(audit => audit.TargetType)
                .HasColumnName("LoaiDoiTuong")
                .HasMaxLength(50)
                .IsUnicode(false)
                .IsRequired();
            entity.Property(audit => audit.TargetId)
                .HasColumnName("MaDoiTuong")
                .HasMaxLength(100);
            entity.Property(audit => audit.Succeeded)
                .HasColumnName("ThanhCong");
            entity.Property(audit => audit.Description)
                .HasColumnName("MoTa")
                .HasMaxLength(500)
                .IsRequired();
            entity.Property(audit => audit.CreatedAtUtc)
                .HasColumnName("ThoiDiem")
                .HasColumnType("datetime2");
            entity.Property(audit => audit.SourceMachine)
                .HasColumnName("MayNguon")
                .HasMaxLength(100);

            entity.HasIndex(audit => audit.CreatedAtUtc);
            entity.HasOne(audit => audit.AdministratorAccount)
                .WithMany(account => account.AdministrativeAudits)
                .HasForeignKey(audit => audit.AdministratorAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureMachineStatusHistories(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MachineStatusHistory>(entity =>
        {
            entity.ToTable("LICH_SU_TRANG_THAI_MAY");
            entity.HasKey(history => history.Id);
            entity.Property(history => history.Id)
                .HasColumnName("MaLichSu")
                .UseIdentityColumn();
            entity.Property(history => history.ComputerId)
                .HasColumnName("MaMay");
            entity.Property(history => history.AdministratorAccountId)
                .HasColumnName("MaAdmin");
            entity.Property(history => history.PreviousStatus)
                .HasColumnName("TrangThaiCu")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(history => history.NewStatus)
                .HasColumnName("TrangThaiMoi")
                .HasMaxLength(20)
                .IsRequired();
            entity.Property(history => history.Reason)
                .HasColumnName("LyDo")
                .HasMaxLength(500);
            entity.Property(history => history.ChangedAtUtc)
                .HasColumnName("ThoiDiem")
                .HasColumnType("datetime2");

            entity.HasIndex(history => new { history.ComputerId, history.ChangedAtUtc });
            entity.HasOne(history => history.Computer)
                .WithMany(computer => computer.StatusHistory)
                .HasForeignKey(history => history.ComputerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(history => history.AdministratorAccount)
                .WithMany(account => account.MachineStatusChanges)
                .HasForeignKey(history => history.AdministratorAccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureSystemSettings(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SystemSettings>(entity =>
        {
            entity.ToTable("SYSTEM_SETTINGS");
            entity.HasKey(item => item.SettingsId);
            entity.Property(item => item.SettingsId).HasColumnName("SettingsId");
            entity.Property(item => item.IsSystemConfigured).HasColumnName("IsSystemConfigured");
            entity.Property(item => item.DefaultHourlyRate).HasColumnName("DefaultHourlyRate").HasPrecision(12, 2);
            entity.Property(item => item.RegistrationOtpLifetimeSeconds).HasColumnName("RegistrationOtpLifetimeSeconds");
            entity.Property(item => item.HeartbeatIntervalSeconds).HasColumnName("HeartbeatIntervalSeconds");
            entity.Property(item => item.HeartbeatTimeoutSeconds).HasColumnName("HeartbeatTimeoutSeconds");
            entity.Property(item => item.InitializedAtUtc).HasColumnName("InitializedAtUtc").HasColumnType("datetime2");
        });
    }

    private static void ConfigureRegistrationOtps(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RegistrationOtp>(entity =>
        {
            entity.ToTable("LEGACY_REGISTRATION_OTP");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("Id").ValueGeneratedNever();
            entity.Property(item => item.Identifier).HasColumnName("Identifier").HasMaxLength(255).IsRequired();
            entity.Property(item => item.Email).HasColumnName("Email").HasMaxLength(255).IsRequired();
            entity.Property(item => item.OtpHash).HasColumnName("OtpHash").HasMaxLength(128).IsUnicode(false).IsRequired();
            entity.Property(item => item.ExpiresAtUtc).HasColumnName("ExpiresAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.FailedAttempts).HasColumnName("FailedAttempts");
            entity.Property(item => item.ResendAvailableAtUtc).HasColumnName("ResendAvailableAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.IsUsed).HasColumnName("IsUsed");
            entity.Property(item => item.CreatedAtUtc).HasColumnName("CreatedAtUtc").HasColumnType("datetime2");
            entity.HasIndex(item => new { item.Identifier, item.CreatedAtUtc });
        });
    }


    private static void ConfigureRegistrationChallenges(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RegistrationChallengeEntity>(entity =>
        {
            entity.ToTable("REGISTRATION_OTP", table =>
            {
                table.HasCheckConstraint("CK_REGISTRATION_OTP_FailedAttempts_V2", "[FailedAttempts] >= 0");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("Id").ValueGeneratedNever();
            entity.Property(item => item.Identifier).HasColumnName("Identifier").HasMaxLength(255).IsRequired();
            entity.Property(item => item.OtpHash).HasColumnName("OtpHash").HasMaxLength(128).IsUnicode(false).IsRequired();
            entity.Property(item => item.FullName).HasColumnName("FullName").HasMaxLength(100).IsRequired();
            entity.Property(item => item.Username).HasColumnName("Username").HasMaxLength(50).IsRequired();
            entity.Property(item => item.Email).HasColumnName("Email").HasMaxLength(255).IsRequired();
            entity.Property(item => item.OtpHashBase64).HasColumnName("OtpHashBase64").HasMaxLength(128).IsUnicode(false).IsRequired();
            entity.Property(item => item.CreatedAtUtc).HasColumnName("CreatedAtUtc").HasColumnType("datetime2(7)");
            entity.Property(item => item.ExpiresAtUtc).HasColumnName("ExpiresAtUtc").HasColumnType("datetime2(7)");
            entity.Property(item => item.ResendAvailableAtUtc).HasColumnName("ResendAvailableAtUtc").HasColumnType("datetime2(7)");
            entity.Property(item => item.FailedAttempts).HasColumnName("FailedAttempts");
            entity.Property(item => item.IsDelivered).HasColumnName("IsDelivered");
            entity.Property(item => item.IsUsed).HasColumnName("IsUsed");
            entity.Property(item => item.VerificationTokenHashBase64).HasColumnName("VerificationTokenHashBase64").HasMaxLength(128).IsUnicode(false);
            entity.HasIndex(item => new { item.Username, item.CreatedAtUtc });
            entity.HasIndex(item => new { item.Email, item.CreatedAtUtc });
            entity.HasIndex(item => item.ExpiresAtUtc);
        });
    }

    private static void ConfigureMachineEnrollmentTokens(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MachineEnrollmentToken>(entity =>
        {
            entity.ToTable("MACHINE_ENROLLMENT_TOKENS");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("Id").ValueGeneratedNever();
            entity.Property(item => item.ComputerName).HasColumnName("ComputerName").HasMaxLength(50).IsRequired();
            entity.Property(item => item.TokenHashBase64).HasColumnName("TokenHashBase64").HasMaxLength(64).IsUnicode(false).IsRequired();
            entity.Property(item => item.CreatedByAccountId).HasColumnName("CreatedByAccountId");
            entity.Property(item => item.CreatedAtUtc).HasColumnName("CreatedAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.ExpiresAtUtc).HasColumnName("ExpiresAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.ConsumedAtUtc).HasColumnName("ConsumedAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.RevokedAtUtc).HasColumnName("RevokedAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.ComputerId).HasColumnName("ComputerId");
            entity.Property(item => item.DeviceType).HasColumnName("DeviceType").HasMaxLength(20);
            entity.HasIndex(item => new { item.ComputerName, item.CreatedAtUtc });

            entity.HasOne(item => item.CreatedByAccount)
                .WithMany()
                .HasForeignKey(item => item.CreatedByAccountId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.Computer)
                .WithMany(computer => computer.EnrollmentTokens)
                .HasForeignKey(item => item.ComputerId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureSyncOutbox(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SyncOutbox>(entity =>
        {
            entity.ToTable("SYNC_OUTBOX");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasColumnName("Id").ValueGeneratedNever();
            entity.Property(item => item.AggregateType).HasColumnName("AggregateType").HasMaxLength(80).IsRequired();
            entity.Property(item => item.AggregateId).HasColumnName("AggregateId").HasMaxLength(100).IsRequired();
            entity.Property(item => item.AggregateVersion).HasColumnName("AggregateVersion");
            entity.Property(item => item.EventType).HasColumnName("EventType").HasMaxLength(100).IsRequired();
            entity.Property(item => item.PayloadJson).HasColumnName("PayloadJson").HasColumnType("nvarchar(max)").IsRequired();
            entity.Property(item => item.CreatedAtUtc).HasColumnName("CreatedAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.ProcessedAtUtc).HasColumnName("ProcessedAtUtc").HasColumnType("datetime2");
            entity.Property(item => item.AttemptCount).HasColumnName("AttemptCount");
            entity.Property(item => item.LastError).HasColumnName("LastError").HasMaxLength(1000);
            entity.HasIndex(item => new { item.AggregateType, item.AggregateId, item.AggregateVersion, item.EventType }).IsUnique();
            entity.HasIndex(item => item.CreatedAtUtc).HasFilter("[ProcessedAtUtc] IS NULL");
        });
    }
}
