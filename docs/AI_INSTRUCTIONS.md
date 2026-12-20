# Waltti Analyzer — AI Instructions

Read [docs/AI_DOCUMENTATION_CONTEXT.md](docs/AI_DOCUMENTATION_CONTEXT.md) before substantial work.
When project direction changes, update existing documentation in the same change instead of creating parallel docs that drift.

## Project Overview

A web application that collects and analyzes the punctuality of buses at stops in Vaasa, Finland. It polls the Digitransit Waltti GraphQL API, stores timetable and realtime delay data in SQLite (locally) or Azure SQL (production), and displays timeliness reports in a single-page web dashboard.

The Digitransit API does **not** retain historical delay data. Realtime delay values are only available while buses are actively running. Once a service day passes, the API reverts to static schedule data. This means the application **must** actively poll during service hours to capture delay data before it disappears.

The current direction is feed-wide coverage for Vaasa. A default stop may still be used in the UI, but collection and reporting should be designed around all discovered stops and routes.

## Tech Stack

- **C# / .NET 10** with **ASP.NET Core** (minimal APIs + BackgroundService)
- **SQLite** database locally (via EF Core); **Azure SQL** in production (via EF Core)
- `BackgroundService` for periodic data synchronization (every 3 minutes) and the daily retention purge
- Minimal API endpoints as REST API backend
- **SPA frontend** with vanilla JavaScript, **Chart.js** (CDN) for charts, **Tom-Select** (CDN) for dropdowns
- **xUnit** for testing
- No frontend build step — all JS via CDN

## Architecture

```
src/WalttiAnalyzer.Core/              # Shared library
├── WalttiAnalyzer.Core.csproj
├── Data/
│   └── WalttiDbContext.cs            # EF Core DbContext (schema + model config)
├── Models/
│   ├── WalttiSettings.cs             # Configuration (bound from "Waltti:" config section)
│   ├── Stop.cs                       # EF entity
│   ├── Trip.cs                       # EF entity
│   ├── RealtimeState.cs              # EF entity (seeded: SCHEDULED/UPDATED/CANCELED)
│   ├── ObservationRecord.cs          # EF entity (observations table)
│   ├── Observation.cs                # Read DTO (denormalized, joins stops+trips+states)
│   ├── FacetResult.cs                # Read DTO for /api/facets (stops, routes, headsigns)
│   └── CollectionLogEntry.cs         # EF entity
└── Services/
    ├── DatabaseService.cs            # Data access (set-based upserts and batched purge via raw SQL, reads via LINQ/raw SQL)
    ├── ReportSql.cs                  # Shared FROM/WHERE builder, plan hint and timed query helper for report queries
    ├── DelayStats.cs                 # Timeliness classification and statistics over delay histograms
    ├── RetentionService.cs           # Deletes data older than Waltti:RetentionMonths
    ├── SyncSchedule.cs               # Decides when recurring sync work (stop discovery) is due
    ├── DigitransitClient.cs          # GraphQL API client (typed HttpClient)
    ├── CollectorService.cs           # Data collection orchestration
    └── AnalyzerService.cs            # Statistics and reporting (histogram queries + DelayStats)

src/WalttiAnalyzer.Web/               # ASP.NET Core host
├── WalttiAnalyzer.Web.csproj
├── Program.cs                        # DI setup, EF Core config, minimal API routes
├── appsettings.json
└── Services/
    └── DataSyncBackgroundService.cs  # Periodic sync (3 min, IHostedService) + daily retention purge

frontend/
├── index.html           # SPA entry point (served as static files by the web app)
├── style.css            # Stylesheet
└── app.js               # Client-side JavaScript

tests/WalttiAnalyzer.Tests/
├── WalttiAnalyzer.Tests.csproj      # References WalttiAnalyzer.Core
├── TestDbFixture.cs                 # In-memory SQLite by default; SQL Server when WALTTI_TEST_SQLSERVER is set
├── DatabaseTests.cs                 # DB layer tests: upserts, facets, purge (async)
├── AnalyzerTests.cs                 # Statistics tests (async)
├── RetentionTests.cs                # Retention cutoff and purge tests (async)
└── SyncScheduleTests.cs             # Stop discovery schedule tests

infra/
├── main.bicep           # Azure infrastructure (App Service, Azure SQL, App Insights)
└── parameters.json      # Deployment parameters
```

## Coding Conventions

- Use dependency injection for services (registered in Program.cs)
- `WalttiDbContext` is scoped; `DatabaseService` and `AnalyzerService` are scoped; `DigitransitClient` is a typed HttpClient (scoped by AddHttpClient)
- `DataSyncBackgroundService` uses `IServiceScopeFactory` to create a new scope per sync cycle
- All times stored in DB as UTC unix timestamps or seconds-since-midnight (as from API)
- All display output uses Europe/Helsinki timezone
- Measure elapsed time between instants (`DateTimeOffset` in UTC) and use Helsinki time only for calendar-day decisions. Never subtract a Helsinki wall-clock `DateTime` from a `DateTimeOffset`: the wall clock is read in the server's zone (UTC in Azure), which made stop discovery run on every sync cycle. Keep such decisions in testable static methods like `SyncSchedule.ShouldDiscover`
- The code uses upserts keyed on `(stop_id, trip_id, service_date)` via `ON CONFLICT` (SQLite) or `MERGE` (SQL Server)
- Upserts are set-based: each batch is sent as one JSON parameter and applied by one statement (`OPENJSON` on SQL Server, `json_each` on SQLite). Do not reintroduce per-row statements or per-row lookups; a poll cycle writes thousands of rows and production runs on Azure SQL Basic (5 DTU)
- Trip and observation upserts skip rows whose values are unchanged, so most of a poll cycle writes nothing. Keep the change checks when adding columns (stops always refresh `updated_at`)
- Report queries aggregate in two levels: the database returns a small delay histogram (`COUNT(*) GROUP BY departure_delay, delay_source, realtime_state_id`, plus route or hour) and `DelayStats` classifies it in C#. Put timeliness rules in `DelayStats`, not in SQL
- Range scans over `observations` end with `ReportDb.RangeScanHint` (`OPTION (OPTIMIZE FOR UNKNOWN)` on SQL Server): a plan compiled for the default 2-day view is otherwise reused for long ranges and was measured 2–3× slower there. The stop facet query with a route or headsign filter is the measured exception and stays unhinted
- Anything that deletes or rewrites many rows must work in small batches (see `DatabaseService.DeleteInBatchesAsync`): 1000 rows per statement stays below SQL Server lock escalation, and a time budget keeps it from delaying the next realtime poll
- **Always work on a feature branch — never commit directly to `main`.**
- **Always open a pull request** for your branch when the work is ready.

## Key API Details

- **Endpoint**: `POST https://api.digitransit.fi/routing/v2/waltti/gtfs/v1`
- **Auth header**: `digitransit-subscription-key: <key>`
- **Content-Type**: `application/json`
- **Body**: `{"query": "<graphql>"}`
- **Stop ID format**: `Vaasa:309392` (no `GTFS:` prefix)
- **Realtime fields**: `realtime` (bool), `departureDelay` (seconds, positive=late), `realtimeState` (SCHEDULED/UPDATED/CANCELED)
- **No-service days**: All patterns return empty `stoptimes` arrays (not an error)

## Environment Variables

| Variable | Default | Required |
|---|---|---|
| `DIGITRANSIT_API_KEY` | — | Yes |
| `DIGITRANSIT_API_URL` | `https://api.digitransit.fi/routing/v2/waltti/gtfs/v1` | No |
| `FEED_ID` | `Vaasa` | No |
| `DEFAULT_STOP_ID` | `Vaasa:309392` | No |
| `DATABASE_PATH` | `data/waltti.db` | No (local SQLite only) |
| `Waltti__RetentionMonths` | `6` | No (`0` keeps all data) |

**Database per environment — never confuse these:**
- **Local development**: SQLite only. `WalttiDbContext` uses `UseSqlite(DatabasePath)`. No extra setup required.
- **Azure (production)**: Azure SQL only. The `DATABASE` connection string is injected by Bicep (ADO.NET format for EF Core SQL Server provider). `Waltti__DatabasePath` and SQLite are **not used** in Azure. Do not add `Waltti__DatabasePath` to Bicep or any production config.

### Production Azure scope

- **Tenant ID**: `f48f1007-7eff-4537-a4dc-d93101320193`
- **Subscription ID**: `299c01f5-22c1-49c0-815c-b43516b61607`
- Before running production Azure commands, authenticate to this tenant and explicitly select this subscription. Do not rely on the Azure CLI default subscription:

```bash
az login --tenant f48f1007-7eff-4537-a4dc-d93101320193
az account set --subscription 299c01f5-22c1-49c0-815c-b43516b61607
az account show --query "{tenantId:tenantId, subscriptionId:id, subscriptionName:name}" --output table
```

## Building and Testing

```bash
dotnet build src/WalttiAnalyzer.Web/WalttiAnalyzer.Web.csproj
dotnet test tests/WalttiAnalyzer.Tests/WalttiAnalyzer.Tests.csproj
```

Tests run on in-memory SQLite by default. The upsert, report and purge SQL differs per provider, so when changing it also run the suite against SQL Server by setting `WALTTI_TEST_SQLSERVER` to a connection string without a database name (each test class creates and drops its own `waltti_test_*` database). CI runs SQLite only.

## Database Schema

Five tables: `stops`, `trips`, `realtime_states`, `observations`, `collection_log`. See `WalttiDbContext.cs` for full model configuration and `DatabaseService.cs` for upsert SQL.
The `observations` table has a `UNIQUE(stop_id, trip_id, service_date)` constraint for upserts.

## Data Retention

`RetentionService` deletes `observations` with `service_date` before the cutoff (Helsinki day minus `Waltti:RetentionMonths`, default 6) and `collection_log` rows queried before that day. `DataSyncBackgroundService` runs it after the poll, once a day from 03:00 Helsinki time, and on every cycle while a backlog remains. Each run is bounded to 20 batches of 1000 rows and 45 seconds. Deletion is permanent and Digitransit keeps no history, so never shorten the default or widen what is purged without the owner asking for it. `stops`, `routes` and `trips` are not purged.

## Important Edge Cases

- Holiday/no-service detection: all patterns have empty stoptimes → log as no-service, skip
- API returns null for stop → stop ID may be wrong (check GTFS: prefix stripping)
- `realtime=false` means static schedule only — exclude from delay statistics
- Seconds-since-midnight can exceed 86400 for trips past midnight
- Helsinki timezone: UTC+2 in winter (EET), UTC+3 in summer (EEST)

Read [docs/AI_DOCUMENTATION_CONTEXT.md](docs/AI_DOCUMENTATION_CONTEXT.md) before substantial work.
