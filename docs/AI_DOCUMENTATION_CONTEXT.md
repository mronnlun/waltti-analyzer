# Shared Documentation Context

## What This Project Is Trying To Achieve

- Build a usable punctuality dataset for Vaasa Waltti buses covering the most recent months (6 by default).
- Capture whether each bus trip was early, on time, late, or canceled at each stop for each service day.
- Work around the Digitransit limitation that realtime delays disappear after service ends by collecting data while buses are running.
- Keep using SQLite locally; Azure SQL is used in the production Azure deployment.

## Current Direction

- The backend runs on **ASP.NET Core** with a periodic `BackgroundService` for data sync and minimal API endpoints for the REST API.
- The frontend is a static SPA (vanilla JS, no build step) **served directly by the ASP.NET Core app** from `wwwroot/` (the `frontend/` directory is included at build time).
- Treat the app as a network-wide collector for the Vaasa feed, not only as a single-stop demo.
- Discover all stops for the configured `FEED_ID`.
- Seed daily scheduled stop-times before service starts.
- Poll realtime during service hours and upgrade scheduled rows into observed rows.
- Treat each `observations` row as the best known result for one `(stop_id, trip_id, service_date)` combination.
- Distinguish clearly between scheduled-only rows and rows backed by realtime observations when reporting punctuality.
- Keep only the last `Waltti:RetentionMonths` months of observations (default 6). Older data is deleted permanently, without a summary, to keep reports fast and the Azure SQL Basic database small. Long-term history is not a goal unless the owner changes this.
- Design for the production database tier (Azure SQL Basic, 5 DTU): aggregate in the database, send batches as single set-based statements, and keep background writes small and bounded.

## Documentation Maintenance Rules

- Search existing docs before creating a new document.
- Update the existing source-of-truth document when the topic already has a home.
- When direction changes, update old documentation in the same change instead of leaving stale guidance behind.
- Remove or rewrite outdated guidance instead of adding a second, conflicting explanation elsewhere.
- If a new document is necessary, keep its purpose narrow and link to it from the existing source-of-truth document.

## Documentation Ownership By File

- `README.md`: human-facing onboarding, setup, operations, and high-level behavior
- `docs/AI_INSTRUCTIONS.md`: agent-facing repo instructions, architecture, and implementation caveats
- `docs/AI_DOCUMENTATION_CONTEXT.md`: shared product intent, current direction, and documentation maintenance rules for all agents

## Known Drift To Watch For

- The database backend differs by environment: SQLite (via EF Core) locally and Azure SQL (via EF Core SQL Server provider) in production. Do not assume SQLite-only when working on deployment or database connection code.
- The schema includes `realtime_states`; schema descriptions should list all five tables (stops, trips, realtime_states, observations, collection_log).
- Upserts use `ON CONFLICT` syntax for SQLite and `MERGE` syntax for SQL Server. Provider is detected via `_context.Database.ProviderName`. Report, facet and purge SQL also differs per provider; the default test run covers SQLite only (see `WALTTI_TEST_SQLSERVER`).
- The sync interval is 3 minutes (`DataSyncBackgroundService`); older text may say 10 minutes.
