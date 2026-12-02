using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Services;
using AriesMagicAppointmentSystem.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// Explicit opt-in: creates a new uniquely named database and intentionally leaves it intact.
internal static class IsolatedScheduleSqlChecks
{
    public static async Task RunAsync()
    {
        var server = Environment.GetEnvironmentVariable("ARIES_TEST_SQL_SERVER") ?? @".\MSSQLSERVER01";
        if (server != "." && !server.Equals(@".\MSSQLSERVER01", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the explicitly authorized local SQL instances are allowed.");
        var name = "AriesMagic_IntegrationTest_" + Guid.NewGuid().ToString("N");
        Console.WriteLine($"ISOLATED SQL TARGET: server={server}; new database={name}; it will be retained.");
        var master = new SqlConnectionStringBuilder { DataSource = server, InitialCatalog = "master",
            IntegratedSecurity = true, TrustServerCertificate = true, Encrypt = SqlConnectionEncryptOption.Optional,
            ConnectTimeout = 10 }.ConnectionString;
        await using (var connection = new SqlConnection(master))
        {
            await connection.OpenAsync();
            await using var check = connection.CreateCommand();
            check.CommandText = "SELECT DB_ID(@name)";
            check.Parameters.AddWithValue("@name", name);
            if (await check.ExecuteScalarAsync() is not DBNull) throw new InvalidOperationException("Generated database already exists; no change made.");
            await using var create = connection.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{name}]"; // name is generated above from a fixed prefix and a GUID.
            await create.ExecuteNonQueryAsync();
        }
        var builder = new SqlConnectionStringBuilder(master) { InitialCatalog = name };
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(builder.ConnectionString).Options;
        await using var first = new ApplicationDbContext(options);
        await first.Database.MigrateAsync();
        Console.WriteLine("PASS: Existing migrations applied to the new isolated database.");
        await using var second = new ApplicationDbContext(options);
        var date = new DateTime(2035, 1, 12);
        await using (var firstTx = await first.Database.BeginTransactionAsync())
        await using (var secondTx = await second.Database.BeginTransactionAsync())
        {
            var a = new SqlServerScheduleApplicationLock(first);
            var b = new SqlServerScheduleApplicationLock(second);
            if (!(await a.AcquireAsync(date)).Acquired) throw new Exception("First transaction did not acquire lock.");
            var waiting = b.AcquireAsync(date);
            await Task.Delay(500);
            if (waiting.IsCompleted) throw new Exception("Competing lock did not wait for the transaction owner.");
            await firstTx.CommitAsync();
            if (!(await waiting).Acquired) throw new Exception("Lock was not released by commit.");
            await secondTx.RollbackAsync();
            Console.WriteLine("PASS: Competing transaction waited; commit and rollback released the date lock.");
        }
        await using (var transaction = await first.Database.BeginTransactionAsync())
        {
            if (!(await new SqlServerScheduleApplicationLock(first).AcquireAsync(date)).Acquired)
                throw new Exception("Lock was not released after rollback.");
            await transaction.RollbackAsync();
        }
        Console.WriteLine("PASS: A fresh transaction acquired the lock after rollback.");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlServer(builder.ConnectionString));
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!(await roles.CreateAsync(new IdentityRole("Owner"))).Succeeded) throw new Exception("Could not create synthetic Owner role.");
        var checks = 0;
        await ArchiveScheduleSqlTests.RunAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
            scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(), (pass, label) =>
            { if (!pass) throw new Exception("SQL CHECK FAILED: " + label); checks++; Console.WriteLine("PASS: " + label); });
        Console.WriteLine($"PASS: {checks} SQL archival checks passed.");
        Console.WriteLine($"RETAINED TEST DATABASE: {name} on {server}. These checks do not establish full application concurrency correctness.");
    }
}
