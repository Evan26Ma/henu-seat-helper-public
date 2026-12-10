using HenuSeatTurbo.Core;

internal static class SchedulerTests
{
    private static AppConfig Config(bool dryRun) => new()
    {
        AreaId = "A", DateChoice = "tomorrow", DryRun = dryRun, SeatPreference = new() { Mode = "any" }
    };

    public static async Task DryRun()
    {
        await using var school = new SchoolMock();
        using var api = school.Connect();
        using var scheduler = new BookingScheduler(api, Config(true));
        var opens = DateTimeOffset.UtcNow.AddMilliseconds(1200);
        var result = await scheduler.RunBookingAsync(opens);
        Check.Equal(BookingStatus.Skipped, result.Status);
        Check.Equal("09", result.Seat?.Number);
        Check.Equal<double?>(2, result.Seat?.X);
        Check.Equal(0, school.Count(ApiTests.Confirm));
        Check.Equal(1, school.Count("/v4/Space/map"));
        Check.True(school.Observed.Single(item => item.Path == "/v4/Space/map").At < opens);
        // HTTP Date has whole-second precision.
        Check.True(school.Observed.Single(item => item.Path == "/v4/Space/seat").At >= opens.AddMilliseconds(-50));
    }

    public static async Task RunAndCancel()
    {
        await using var school = new SchoolMock();
        using var api = school.Connect();
        using var scheduler = new BookingScheduler(api, Config(false));

        var previous = scheduler.RunBookingAsync(DateTimeOffset.UtcNow.AddMinutes(2));
        Check.Equal(1L, scheduler.UpdateConfiguration(Config(false)));
        Check.Equal(ErrorKind.Cancelled, (await previous).Error);
        using (var token = new CancellationTokenSource())
        {
            var cancelled = scheduler.RunBookingAsync(DateTimeOffset.UtcNow.AddMinutes(2), token.Token);
            token.Cancel();
            Check.Equal(ErrorKind.Cancelled, (await cancelled).Error);
        }
        var stopped = scheduler.RunBookingAsync(DateTimeOffset.UtcNow.AddMinutes(2));
        scheduler.Stop();
        Check.Equal(ErrorKind.Cancelled, (await stopped).Error);
        Check.Equal(2L, scheduler.ConfigurationVersion);
        Check.Equal(0, school.Count(ApiTests.Confirm));

        var success = await scheduler.RunBookingAsync(DateTimeOffset.UtcNow.AddMilliseconds(100));
        Check.Equal(BookingStatus.Success, success.Status);
        Check.Equal(1, school.Count(ApiTests.Confirm));
    }

    public static async Task Checkout()
    {
        foreach (var dryRun in new[] { true, false })
        {
            await using var school = new SchoolMock();
            school.SetInitial("in-use");
            using var api = school.Connect();
            var beijing = DateTimeOffset.UtcNow.ToOffset(HenuCrypto.BeijingOffset);
            var time = TimeOnly.FromDateTime(beijing.AddSeconds(2).DateTime);
            using var scheduler = new BookingScheduler(api, Config(dryRun) with { CheckoutAt = time });
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            BookingResult? result = null;

            await scheduler.RunDailyCheckoutAsync((item, _) =>
            {
                result = item;
                stop.Cancel();
                return Task.CompletedTask;
            }, stop.Token);

            Check.Equal(dryRun ? BookingStatus.Skipped : BookingStatus.Success, result?.Status);
            Check.Equal(dryRun ? 0 : 1, school.Count("/v4/space/checkout"));
        }
    }
}
