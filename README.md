# AWS Findings Portal

Angular front end and ASP.NET Core API for exploring AWS Security Hub CSV snapshots in the local `AWSDashboardDb` SQL Server Express database. The overview page provides snapshot-level record, severity, account, region, source-status, and finding-type summaries, with a paginated source finding explorer.

The upload screen is available from the main navigation at `/upload`. This development host should bind only to localhost. Add organization SSO and authorization before shared access.

The raw findings importer accepts the nine-column simplified exports and the later ten-column export with `Finding ID`. It recognizes columns by header name, preserves account IDs as text, and records logical CSV record numbers. Multiple CSV files selected together are imported into one dated batch. A separate weekly workbook importer stores populated worksheet rows and the original workbook without counting grouped workbook rows as raw findings.

## Database

The local database is expected at `localhost\SQLEXPRESS`, with Windows Integrated Authentication. Run `database/001_initial_schema.sql` in `AWSDashboardDb`:

    sqlcmd -S '.\SQLEXPRESS' -d 'AWSDashboardDb' -E -C -i '.\database\001_initial_schema.sql'

The schema contains `ImportBatch`, `AwsFinding`, and `ImportError`. Only completed batches are available through `dbo.vw_CompletedAwsFinding`. The original CSV is retained under the backend's `storage/uploads` directory, while parsed finding rows, checksum, and import metadata are stored in SQL.

Run `database/004_findings_explorer_performance.sql` before starting the updated API. It adds normalized computed columns and an index used by the status/severity filters and source-record ordering:

    sqlcmd -S '.\SQLEXPRESS' -d 'AWSDashboardDb' -E -C -i '.\database\004_findings_explorer_performance.sql'

To enable workbook uploads, also run `database/002_workbook_import.sql` in `AWSDashboardDb`:

    sqlcmd -S '.\SQLEXPRESS' -d 'AWSDashboardDb' -E -C -i '.\database\002_workbook_import.sql'

Workbook imports create separate weekly batches in `WorkbookImportBatch`; `WorkbookSheet` records worksheet metadata and `WorkbookSheetRow` stores each populated row as a JSON array in source column order. The original `.xlsx` file is retained under `backend/storage/uploads/workbooks`. Workbook values remain supplemental source data and are not automatically joined into raw finding counts.

## Dashboard data

- The snapshot selector uses completed import batches; each batch remains an independent snapshot.
- The overview and attack-path analysis exclude only CVE vulnerability candidates still within their estimated patch window, retaining due, past, unknown, not-evaluated, and non-CVE findings. SLA analysis stays limited to CVE candidates and uses the same within-window filter. Their shared checkbox includes within-window findings across those views. The duplicate-findings page is unchanged and does not use this scope.
- Patch windows use `Created at` as an estimate against the selected snapshot date: Critical 14 days, High 30 days, and Medium/Low 90 days. This does not establish verified SLA compliance, current finding state, first-fix availability, or approved exceptions.
- Summary measures count in-scope source finding records and distinct accounts/regions represented in those records. They are not resource, issue-group, or remediation counts. The raw source record count remains visible in the snapshot context.
- Finding-type totals load separately so they do not delay the main snapshot overview, and use the same scope as the overview summaries.
- Severity, status, region, and finding-type summaries reflect labels from the export. Source status is not used to infer active remediation or verified closure.
- The findings explorer pages through source records and can filter by severity, source status, region, account prefix, and title/finding ID search. Expanding a row exposes the original CSV record number, source, and resource ID.

Dashboard API routes:

    GET /api/dashboard/{batchId}/summary?includeWithinSla=false
    GET /api/dashboard/{batchId}/types?includeWithinSla=false
    GET /api/dashboard/{batchId}/findings?page=1&pageSize=25&severity=HIGH&status=ACTIVE&region=us-east-1&accountPrefix=1234&search=CVE&includeWithinSla=false
    GET /api/analysis/{batchId}/attack-path?signal=ALL&includeWithinSla=false
    GET /api/analysis/{batchId}/sla-status?bucket=ALL&includeWithinSla=false

## Local development

The API targets .NET 9. Install the .NET 9 SDK before running it. In one terminal, start the API:

    cd backend\AwsFindings.Api
    dotnet run --launch-profile AwsFindings.Api

In a second terminal, install and start the Angular project:

    cd frontend
    npm install
    npm start

Open `http://localhost:4200/` for the overview or `http://localhost:4200/upload` for the direct upload route. The development front end proxies `/api` calls to the local API at `http://localhost:5047`.

To serve the built Angular site and API from one local host, run `npm run build` in `frontend`, then run the API. The project copies `frontend/dist/aws-findings-portal/browser` into its output `wwwroot` directory. During local development, use `http://localhost:5047/` for the overview and `http://localhost:5047/upload` for the direct upload route.

## Import behavior

- Raw CSV uploads are limited to 2 GiB by default. Workbook uploads are limited to 300 MiB; the current workbook is about 60 MB.
- The `/upload` page can clear all findings, workbook rows, and import history from the database after confirmation. It refuses to clear while imports are active; retained source files stay in local upload storage.
- Upload bytes stream to disk; parsing and SQL bulk copy run in a background service.
- A failed import remains out of dashboard results. Partial SQL rows are deleted, a diagnostic is recorded, and the original file is retained for diagnosis.
- Each upload creates a dated snapshot. Repeated snapshots are not silently merged; select related CSV files together when they should form one snapshot.

Before production or shared access, add SSO, role-based upload access, retention controls, audit review, and operational recovery for long-running imports.
