# Database initialization

The Server invokes `SqlServerDatabaseInitializer` before starting the TCP listener.
It creates the configured database when missing and applies `database/migrations/*.sql`
from oldest to newest. Migration files are copied to the application's
`DatabaseMigrations` output directory.

Required environment variable:

- `NETCAFE_DB_CONNECTION`: SQL Server connection string containing `Database` or
  `Initial Catalog`. The SQL login must be allowed to create a database on first run.

Safety behavior:

- A session-owned `sp_getapplock` serializes initialization across Server processes.
- `SCHEMA_MIGRATIONS` records the migration filename, UTC application time,
  SHA-256 checksum, and application version.
- A migration and its history row are committed in one outer transaction.
- `GO` separators are split into batches on the same SQL connection.
- An already-applied migration with a changed checksum stops initialization. Other
  line endings (LF or CRLF) are not a change. The migration 007 of the LAN package
  (server 1.x) is also accepted: migration 008a adds what it lacks.
- An existing application schema without trustworthy migration history stops
  initialization. Do not delete or recreate that database; inspect it and establish
  a verified migration baseline first.
- Seed/demo scripts are not included in the migration runner.

The initializer does not insert a default administrator, sample computer, sample
products, or a default settings row. Setup Wizard / administration flows create
business data later.

## Smoke test

Use a disposable database whose name contains `test`:

```powershell
$env:NETCAFE_TEST_DB_CONNECTION = "Server=.\\SQLEXPRESS;Database=NetCafeManager_Test;Trusted_Connection=True;TrustServerCertificate=True"
dotnet run --project tests/NetCafeManager.DatabaseInitializationSmoke
```

The smoke test expects a fresh empty database. It verifies every migration,
absence of demo account/computer/product rows, that a second initializer run
applies zero migrations, and that databases with migrations 001-008 of the main
branch and of the LAN package are upgraded with their data (in the databases
`<name>_FromMain` and `<name>_FromLan`, which it drops again).
