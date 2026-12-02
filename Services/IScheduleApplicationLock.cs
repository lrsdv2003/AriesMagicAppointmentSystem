namespace AriesMagicAppointmentSystem.Services;

public interface IScheduleApplicationLock
{
    Task<ScheduleApplicationLockResult> AcquireAsync(DateTime eventDate, CancellationToken cancellationToken = default);
}

public sealed record ScheduleApplicationLockResult(bool Acquired, string? ErrorMessage = null);
