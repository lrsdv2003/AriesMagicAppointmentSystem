using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Services;
using Microsoft.EntityFrameworkCore;

// Invoked only by the guarded isolated SQL test runner.
internal static class LockFailureSqlTests
{
    public static async Task RunAsync(string connection, Action<bool,string> check)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(connection).Options;
        var date = new DateTime(2036, 2, 18);
        await using var first = new ApplicationDbContext(options);
        await using var second = new ApplicationDbContext(options);
        var withoutTransaction = false;
        try { await new SqlServerScheduleApplicationLock(first).AcquireAsync(date); }
        catch (InvalidOperationException) { withoutTransaction = true; }
        check(withoutTransaction, "Schedule lock requires an active transaction");
        await using (var firstTransaction = await first.Database.BeginTransactionAsync())
        await using (var secondTransaction = await second.Database.BeginTransactionAsync())
        {
            check((await new SqlServerScheduleApplicationLock(first).AcquireAsync(date)).Acquired,
                "First transaction acquires the date lock for timeout test");
            var denied = await new SqlServerScheduleApplicationLock(second).AcquireAsync(date);
            check(!denied.Acquired, "Competing date lock times out without acquiring it");
            await firstTransaction.RollbackAsync();
            check((await new SqlServerScheduleApplicationLock(second).AcquireAsync(date)).Acquired,
                "Competing transaction can acquire the lock after rollback");
            await secondTransaction.CommitAsync();
        }
        try
        {
            await using var transaction = await first.Database.BeginTransactionAsync();
            if (!(await new SqlServerScheduleApplicationLock(first).AcquireAsync(date)).Acquired)
                throw new Exception("Could not acquire exception test lock");
            throw new InvalidOperationException("Synthetic transaction failure");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Synthetic transaction failure") { }
        await using var finalTransaction = await second.Database.BeginTransactionAsync();
        check((await new SqlServerScheduleApplicationLock(second).AcquireAsync(date)).Acquired,
            "Transaction disposal after exception releases the lock");
        await finalTransaction.RollbackAsync();
    }
}
