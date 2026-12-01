using DbUp;
using DbUp.Engine;
using Microsoft.Data.Sqlite;

namespace AblStatus.DataAccess;

/// <summary>
/// Applies embedded SQL migrations to the SQLite database, mirroring ablapi's
/// DbUp-based DbMigrationHandler.
/// </summary>
public class DbMigrationHandler(string connectionString)
{
    private readonly string _connectionString = connectionString;
    private readonly UpgradeEngine _upgradeEngine = DeployChanges.To
            .SqliteDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(typeof(DbMigrationHandler).Assembly)
            .LogToConsole()
            .WithTransactionPerScript()
            .Build();

    /// <summary>Applies any pending migrations.</summary>
    public void Migrate()
    {
        // Create the database file if it does not exist.
        using (var connection = new SqliteConnection(_connectionString))
        {
            connection.Open();
        }

        if (_upgradeEngine.IsUpgradeRequired())
        {
            _upgradeEngine.PerformUpgrade();
        }
    }
}
