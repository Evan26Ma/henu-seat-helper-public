using HenuSeatTurbo.Core;

internal static class BenchmarkTests
{
    public static async Task LocalMetrics()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var metrics = await BenchmarkRunner.MeasureLocalMetricsAsync(BenchmarkRunner.WorkDirectory, deadline.Token);

        Check.True(double.IsFinite(metrics.DpapiMedianMicroseconds) && metrics.DpapiMedianMicroseconds > 0);
        Check.True(double.IsFinite(metrics.HealthMilliseconds) && metrics.HealthMilliseconds > 0);
        Check.True(double.IsFinite(metrics.BookingMedianMilliseconds) && metrics.BookingMedianMilliseconds > 0);
        CheckMicroseconds(metrics.V4.MedianMicroseconds, "/v4 AES 往返");
        CheckMicroseconds(metrics.V4.MeanMicroseconds, "/v4 AES 往返均值");
        CheckMicroseconds(metrics.Cas.MedianMicroseconds, "CAS 加密");
        CheckMicroseconds(metrics.Cas.MeanMicroseconds, "CAS 加密均值");
        CheckMicroseconds(metrics.NearbyMedianMicroseconds, "500 座位最近邻");
    }

    private static void CheckMicroseconds(double value, string operation) =>
        Check.True(value is > 0 and < 1000, $"{operation}耗时 {value:F2} µs，预期为正数且低于 1 毫秒。");
}
