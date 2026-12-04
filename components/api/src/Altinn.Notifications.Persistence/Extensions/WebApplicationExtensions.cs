using Altinn.Notifications.Persistence.Configuration;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

using Npgsql;

using Yuniql.AspNetCore;
using Yuniql.PostgreSql;

namespace Altinn.Notifications.Persistence.Extensions;

/// <summary>
/// Extension class for web application
/// </summary>
public static class WebApplicationExtensions
{
    /// <summary>
    /// Configure and set up db
    /// </summary>
    /// <param name="app">app</param>
    /// <param name="isDevelopment">is environment dev</param>
    /// <param name="config">the configuration collection</param>
    public static void SetUpPostgreSql(this IApplicationBuilder app, bool isDevelopment, IConfiguration config)
    {
        PostgreSqlSettings? settings = config.GetSection("PostgreSQLSettings")
            .Get<PostgreSqlSettings>()
            ?? throw new ArgumentNullException(nameof(config), "Required PostgreSQLSettings is missing from application configuration");

        if (settings.EnableDBConnection)
        {
            ConsoleTraceService traceService = new() { IsDebugEnabled = true };

            string connectionString = string.Format(settings.AdminConnectionString, settings.NotificationsDbAdminPwd);

            string fullWorkspacePath = isDevelopment
                ? Path.Combine(Directory.GetParent(Environment.CurrentDirectory)!.FullName, settings.MigrationScriptPath)
                : Path.Combine(Environment.CurrentDirectory, settings.MigrationScriptPath);

            app.UseYuniql(
                new PostgreSqlDataService(traceService),
                new PostgreSqlBulkImportService(traceService),
                traceService,
                new Yuniql.AspNetCore.Configuration
                {
                    Workspace = fullWorkspacePath,
                    ConnectionString = connectionString,
                    IsAutoCreateDatabase = false,
                    IsDebug = settings.EnableDebug,
                    TransactionMode = GetTransactionMode(connectionString)
                });
        }
    }

    /// <summary>
    /// PostgreSQL only lets a new enum value be used after the transaction that added it is committed, unless the
    /// enum type was created in the same transaction. An existing database therefore commits each version on its own,
    /// so a value added in one version can be used in the next. A new database runs all versions in one transaction,
    /// because some of the early versions add an enum value and use it in the same version.
    /// </summary>
    private static string GetTransactionMode(string connectionString)
    {
        using NpgsqlConnection connection = new(connectionString);
        connection.Open();

        using NpgsqlCommand command = new("SELECT to_regclass('public.__yuniql_schema_version') IS NOT NULL", connection);
        return command.ExecuteScalar() is true ? "version" : "session";
    }
}
