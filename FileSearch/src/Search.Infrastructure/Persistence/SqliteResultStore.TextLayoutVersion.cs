using Microsoft.Data.Sqlite;

namespace Search.Infrastructure.Persistence;

public sealed partial class SqliteResultStore
{
    private void UpgradeTextLayoutSemanticVersion(SqliteTransaction tx)
    {
        ValidateScanLayoutSchema(tx);
        Execute("PRAGMA user_version=16;", tx);
    }

    private void UpgradeAsciiObservationSemanticVersion(SqliteTransaction tx)
    {
        ValidateScanLayoutSchema(tx);
        Execute("PRAGMA user_version=17;", tx);
    }
}
