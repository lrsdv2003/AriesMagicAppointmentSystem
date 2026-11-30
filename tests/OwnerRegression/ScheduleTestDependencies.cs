using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Services;
using Microsoft.Extensions.Options;

internal static class ScheduleTestDependencies
{
    public static IScheduleApplicationLock Lock(ApplicationDbContext db) => new SqlServerScheduleApplicationLock(db);
    public static IVenueDistanceService Distance() => new VenueDistanceService(Options.Create(new VenueDistanceOptions
    {
        BaseLatitude = 14.58125, BaseLongitude = 121.1258
    }));
}
