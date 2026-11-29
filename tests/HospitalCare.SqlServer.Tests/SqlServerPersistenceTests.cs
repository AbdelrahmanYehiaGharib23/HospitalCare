using System.Data;
using HospitalCare.Application.Common.Interfaces;
using HospitalCare.Infrastructure.Persistence;
using HospitalCare.Infrastructure.Persistence.DbInitializer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace HospitalCare.SqlServer.Tests;

public sealed class SqlServerPersistenceTests
{
    private const string ConnectionStringVariable =
        "SQLSERVER_TEST_CONNECTION_STRING";

    public static bool IsSqlServerConfigured =>
        !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable(ConnectionStringVariable));

    [Fact(
        SkipUnless = nameof(IsSqlServerConfigured),
        Skip = "Set SQLSERVER_TEST_CONNECTION_STRING to run SQL Server integration tests.")]
    public async Task MigrationsAndSerializableTransactions_WorkAgainstSqlServer()
    {
        var configuredConnectionString =
            Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.False(
            string.IsNullOrWhiteSpace(configuredConnectionString),
            $"Set {ConnectionStringVariable} to a SQL Server connection string.");

        var databaseName = $"HospitalCareSqlTests_{Guid.NewGuid():N}";
        var masterConnectionString = new SqlConnectionStringBuilder(
            configuredConnectionString)
        {
            InitialCatalog = "master"
        };
        await CreateDatabaseAsync(masterConnectionString.ConnectionString, databaseName);

        try
        {
            var testConnectionString = new SqlConnectionStringBuilder(
                configuredConnectionString)
            {
                InitialCatalog = databaseName
            };
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlServer(testConnectionString.ConnectionString)
                .Options;

            await using var dbContext = new ApplicationDbContext(options);
            await dbContext.Database.MigrateAsync(
                TestContext.Current.CancellationToken);

            var appliedMigrations = await dbContext.Database
                .GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);
            Assert.Contains(
                appliedMigrations,
                migration => migration.EndsWith(
                    "_AddPaymentRefundRecovery",
                    StringComparison.Ordinal));

            await using var command = dbContext.Database
                .GetDbConnection()
                .CreateCommand();
            command.CommandText = """
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_NAME = 'PaymentTransactions'
                  AND COLUMN_NAME IN (
                      'RefundAttemptCount',
                      'RefundNextAttemptAt',
                      'RefundLeaseUntil',
                      'RefundLastError')
                """;
            if (command.Connection!.State != ConnectionState.Open)
            {
                await command.Connection.OpenAsync(
                    TestContext.Current.CancellationToken);
            }

            var refundColumnCount = Convert.ToInt32(
                await command.ExecuteScalarAsync(
                    TestContext.Current.CancellationToken));
            Assert.Equal(4, refundColumnCount);

            var unitOfWork = new UnitOfWork(dbContext);
            var isolationLevel =
                await unitOfWork.ExecuteSerializableTransactionAsync(
                    _ => Task.FromResult(
                        dbContext.Database.CurrentTransaction!
                            .GetDbTransaction()
                            .IsolationLevel),
                    TestContext.Current.CancellationToken);

            Assert.Equal(IsolationLevel.Serializable, isolationLevel);
            Assert.Null(dbContext.Database.CurrentTransaction);
        }
        finally
        {
            await DropDatabaseAsync(
                masterConnectionString.ConnectionString,
                databaseName);
        }
    }

    private static async Task CreateDatabaseAsync(
        string masterConnectionString,
        string databaseName)
    {
        await using var connection = new SqlConnection(masterConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{databaseName}]";
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task DropDatabaseAsync(
        string masterConnectionString,
        string databaseName)
    {
        await using var connection = new SqlConnection(masterConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE [{databaseName}];
            """;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
