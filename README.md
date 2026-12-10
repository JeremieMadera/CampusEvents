# Campus Events Management System (CEMS)

CEMS is a server-rendered ASP.NET Core MVC/Razor application with Identity, EF Core, SQL Server, project-owned CSS, and an xUnit test project.

## Repository layout

- `CampusEvents.slnx`: solution file
- `src/CampusEvents/`: MVC application (`net10.0`)
- `tests/CampusEvents.Tests/`: relational, concurrency, and authenticated HTTP tests (`net10.0`)
- `RTM.md`: SRS v1.4.0 Requirements Traceability Matrix and verification evidence
- `.github/workflows/cems-ci.yml`: CI quality gate and Release packaging workflow
- `.github/workflows/cems-deploy-azure.yml`: CI-gated OIDC deployment workflow to Azure App Service

## Prerequisites and Development configuration

- .NET SDK `10.0.200` targeting `net10.0`
- SQL Server 2025 Express LocalDB (`(localdb)\MSSQLLocalDB`, v17.0.1000.7)
- EF Core CLI tools (`dotnet-ef` `10.0.13` via `.config/dotnet-tools.json`)
- NuGet packages pinned to `10.0.13` (`Microsoft.EntityFrameworkCore.SqlServer`, `Microsoft.EntityFrameworkCore.Design`, `Microsoft.AspNetCore.Identity.EntityFrameworkCore`, `Microsoft.AspNetCore.Mvc.Testing`)

From `src/CampusEvents`, initialize User Secrets if needed and configure non-committed local secrets:

```cmd
cd src\CampusEvents
dotnet user-secrets init
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Server=(localdb)\MSSQLLocalDB;Database=CampusEventsDb;Trusted_Connection=True;MultipleActiveResultSets=true"
dotnet user-secrets set "SeedAccounts:Organizer:Email" "<organizer-email>"
dotnet user-secrets set "SeedAccounts:Organizer:Password" "<organizer-password>"
dotnet user-secrets set "SeedAccounts:Administrator:Email" "<admin-email>"
dotnet user-secrets set "SeedAccounts:Administrator:Password" "<admin-password>"
```

## Database and application

From the repository root:

```cmd
dotnet ef migrations list -p src\CampusEvents -s src\CampusEvents
dotnet ef database update -p src\CampusEvents -s src\CampusEvents
dotnet run --project src\CampusEvents
```

Before running production schema migrations, verify the target database identity, `__EFMigrationsHistory`, backup/recovery status, and schema compatibility. Never use `EnsureCreated` or recreate a live database.

## Automated tests

```cmd
dotnet restore .\CampusEvents.slnx
dotnet build .\CampusEvents.slnx --no-restore
dotnet test .\tests\CampusEvents.Tests\CampusEvents.Tests.csproj --no-build --logger "console;verbosity=normal"
```

Isolated SQL Server tests automatically create and drop temporary GUID-named databases on `(localdb)\MSSQLLocalDB` (or `CEMS_TEST_SQLSERVER` if explicitly configured for an isolated test endpoint).

## Roles, hardening, and quality checks

- Participant access follows registration; Organizer and Administrator roles are assigned through protected administrative workflows (`AdminUsersController`).
- Account POST endpoints (`/Account/Login`, `/Account/Register`) enforce the `account-post` fixed-window rate limiter (`PermitLimit = 5` per minute by default) returning HTTP `429`.
- Metadata-only HTTP logging records request method, path, response status code, and duration (`CombineLogs = true`) without logging bodies, headers, cookies, tokens, or query strings.
- Non-Development unhandled exceptions route to `/Home/Error` returning HTTP `500` with `Views/Shared/Error.cshtml` without leaking stack traces or connection details.
- Shared Event row coordination uses `EventWriteLock.LoadAsync` (`WITH (UPDLOCK, HOLDLOCK)`) across `RegistrationService`, `EventsController` (`Edit`, `Publish`, `Cancel`, `DeleteConfirmed`), `RegistrationsController.Cancel`, and `AdminController.CancelEvent`.

## Release and Azure deployment (Lesson 10)

```cmd
dotnet publish .\src\CampusEvents\CampusEvents.csproj -c Release -o .\artifacts\CampusEvents-Release
dotnet ef migrations script --idempotent --project .\src\CampusEvents\CampusEvents.csproj --startup-project .\src\CampusEvents\CampusEvents.csproj -o .\artifacts\cems-idempotent.sql
```

- **Azure App Service & SQL configuration (App settings):**
  - `ASPNETCORE_ENVIRONMENT=Production`
  - `ConnectionStrings__DefaultConnection` pointing to the Azure SQL database using the least-privilege `cems_runtime` contained user (`db_datareader` + `db_datawriter`).
- **GitHub Actions OIDC configuration (`CEMS Azure Deploy`):**
  - Repository secrets: `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`
  - Repository variable: `AZURE_WEBAPP_NAME`
- **Deployed URL:** <https://cems-jm-2026.azurewebsites.net>
- **Azure environment (`spaincentral`, `rg-cems-jeremie`):**
  - App Service: `cems-jm-2026` (`Windows Free F1`, `.NET 10`, HTTPS Only)
  - Azure SQL: `cems-sql-jm-spaincentral.database.windows.net` / `cemsdb` (`Basic`, 5 DTUs, `db_datareader` + `db_datawriter` runtime user `cems_runtime`)
- **Latest verified manual Release ZIP SHA-256:** `979bb87cc1a0352ffd67290ad9a986b2eede2b6b1aef90ab2b418d759fd4d6a1`

Record the source commit, artifact SHA-256 digest, live deployment URL, and verification evidence in `RTM.md`.
