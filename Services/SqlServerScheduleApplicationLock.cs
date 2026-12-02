using AriesMagicAppointmentSystem.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>Transaction-owned SQL Server mutex for final same-day confirmation.</summary>
public sealed class SqlServerScheduleApplicationLock(ApplicationDbContext context) : IScheduleApplicationLock
{
    public async Task<ScheduleApplicationLockResult> AcquireAsync(DateTime eventDate, CancellationToken cancellationToken = default)
    {
        if (!context.Database.IsSqlServer())
            return new(false, "Schedule confirmation requires the configured SQL Server database.");
        var transaction = context.Database.CurrentTransaction
            ?? throw new InvalidOperationException("An active transaction is required before acquiring a schedule lock.");
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = "DECLARE @result int; EXEC @result = sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000, @DbPrincipal='public'; SELECT @result;";
        var resource = command.CreateParameter();
        resource.ParameterName = "@resource";
        resource.Value = $"AriesMagicAppointmentSystem:Schedule:{eventDate:yyyyMMdd}";
        command.Parameters.Add(resource);
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        return result >= 0 ? new(true) : new(false, "Another booking confirmation is in progress for this date. Please try again.");
    }
}
