using NetCafeManager.Shared.Billing;

namespace NetCafeManager.Server.Billing;

public static class BalanceWarningEvaluator
{
    public static readonly TimeSpan FirstWarningThreshold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan UrgentWarningThreshold = TimeSpan.FromMinutes(5);

    public static BalanceWarningState Evaluate(
        decimal balance,
        decimal hourlyRate,
        TimeSpan? warningWindow = null,
        TimeSpan? urgentWindow = null)
    {
        if (balance < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(balance));
        }

        if (hourlyRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hourlyRate));
        }

        TimeSpan firstThreshold = warningWindow ?? FirstWarningThreshold;
        if (firstThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(warningWindow));
        }

        TimeSpan secondThreshold = urgentWindow ?? UrgentWarningThreshold;
        if (secondThreshold <= TimeSpan.Zero || secondThreshold > firstThreshold)
        {
            secondThreshold = TimeSpan.FromTicks(Math.Min(UrgentWarningThreshold.Ticks, firstThreshold.Ticks));
        }

        if (balance == 0m)
        {
            return new BalanceWarningState(
                ShouldWarn: true,
                EstimatedRemaining: TimeSpan.Zero,
                Message: "Số dư đã hết. Phiên sử dụng sẽ tự động kết thúc.",
                WarningLevel: BalanceWarningLevels.Exhausted);
        }

        double remainingHours = decimal.ToDouble(balance / hourlyRate);
        TimeSpan remaining = TimeSpan.FromHours(remainingHours);

        if (remaining <= secondThreshold)
        {
            return new BalanceWarningState(
                ShouldWarn: true,
                EstimatedRemaining: remaining,
                Message: "Cảnh báo khẩn: Thời gian chơi dự kiến chỉ còn từ 5 phút trở xuống! Vui lòng nạp thêm gói giờ.",
                WarningLevel: BalanceWarningLevels.Minutes5);
        }

        if (remaining <= firstThreshold)
        {
            return new BalanceWarningState(
                ShouldWarn: true,
                EstimatedRemaining: remaining,
                Message: "Tài khoản sắp hết tiền (còn dưới 15 phút), vui lòng nạp thêm gói giờ.",
                WarningLevel: BalanceWarningLevels.Minutes15);
        }

        return new BalanceWarningState(
            ShouldWarn: false,
            EstimatedRemaining: remaining,
            Message: "Số dư vẫn đủ cho phiên sử dụng hiện tại.",
            WarningLevel: BalanceWarningLevels.None);
    }
}
