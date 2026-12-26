# SQL Registration Repository (PR #49 contract)

The registration contract files in `src/NetCafeManager.Server/Authentication/Registration/`
are copied verbatim from PR #49. `SqlServerRegistrationRepository` is the SQL Server
adapter owned by the Server layer; Infrastructure does not reference Server.

## Schema

The `RegistrationChallenge` shape is stored in `dbo.REGISTRATION_OTP` and mapped by the
`RegistrationOtp` entity. The current migration 007 creates the table with all of its
columns. A table made by the first published migration 007 gets the missing columns from
migration 008a (or from `009_registration_challenge_repository.sql`, if that ran first)
and keeps its rows. Its old `Identifier` and `OtpHash` columns stay, but are no longer
filled.

`EmailVerified` is retained on `TAI_KHOAN`. Migration 009 adds it only if absent. It
also adds persisted normalized identity columns and unique indexes so username/email
uniqueness is case-insensitive even when the database's default collation is not.
Migration stops with a clear error if existing accounts already collide under
case-insensitive comparison; resolve those identities deliberately before retrying.

## Transaction guarantees

- `ExecuteAsync` opens one SQL transaction and obtains an exclusive transaction-owned
  `sp_getapplock`, shared by every Server process using this database.
- The callback is executed once; it is never implicitly retried.
- Account insertion uses a savepoint so a unique-key conflict can return `false`
  without poisoning the enclosing registration transaction.
- The account row and the challenge's `IsUsed` update are committed together when the
  caller performs both operations inside one `ExecuteAsync` callback.
- Cancellation or any other exception rolls the transaction back.
- Email sending is not performed by this repository.

## Apply and verify

The existing database initializer discovers numbered SQL files automatically. A fresh
or already-baselined database applies migration 009 and records its checksum in
`SCHEMA_MIGRATIONS`. Existing databases with no trustworthy migration history remain
blocked by the initializer's existing safety check; do not bypass that check.

Build with .NET 10:

```powershell
dotnet build src/NetCafeManager.Server/NetCafeManager.Server.csproj --configuration Release
```

SQL integration tests require a disposable SQL Server database and should be run only
after migrations have been applied. Set `NETCAFE_TEST_DB_CONNECTION` to a database
whose name contains `test` before running the registration SQL smoke project.
