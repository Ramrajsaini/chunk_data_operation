# CSV Controller & Worker

This repository contains a controller that schedules CSV processing work and a worker that parses rows and inserts them into SQL Server. The design emphasizes speed using SQL bulk insert, while managing stability through CPU‑adaptive concurrency.

## Projects
- `CsvController`: Schedules work across a single CSV or per‑shard files and adapts concurrency based on CPU usage.
- `CsvWorker`: Reads a row range from a CSV and writes to `dbo.employee` in the `test` database.

## Data Flow
- Controller discovers shards `employees_shard_*.csv` in the CSV directory; otherwise it uses `employees.csv`.
- When `BatchSize=0`, controller derives a “window” size from `IndexStart..IndexEnd` and emits sequential windows across the entire file.
- Controller runs workers concurrently and adjusts parallelism based on current CPU usage.
- Worker uses `SqlBulkCopy` for high‑throughput inserts, tuned by the current concurrency level.

## Configuration
Edit `CsvController/appsettings.json` (kept minimal):
- `Instances`: Max desired parallel workers; capped by CPU cores.
- `BatchSize`: Fixed batch size; set to `0` to use window mode driven by `IndexStart..IndexEnd`.
- `IndexStart`, `IndexEnd`: Inclusive range used as the window size when `BatchSize=0`.

Notes:
- `CsvPath` is optional; when omitted, the controller defaults to `employees.csv` in the current working directory. To use a custom path, you may add `CsvPath` back to `appsettings.json`.
- CPU thresholds are set in code: high at 80% and low at 40%; initial concurrency starts at `min(2, Instances)`.

## Running
- Build projects:
```
dotnet build "CsvWorker/CsvWorker.csproj"
dotnet build "CsvController/CsvController.csproj"
```
- Run the controller:
```
dotnet run --project "CsvController/CsvController.csproj"
```
- Or run the built exe:
```
"CsvController/bin/Debug/net6.0/CsvController.exe"
```

## Performance
- Controller prefers launching `CsvWorker.exe` directly to avoid `dotnet run` overhead.
- CPU‑adaptive scheduler scales concurrency down when CPU is high (≥80%) and up when CPU is low (≤40%).
- Worker inserts rows via `SqlBulkCopy` with streaming and instance‑aware options to minimize lock contention.

## CPU‑Adaptive Concurrency (Controller)
- Job scheduling call: `CsvController/Program.cs:86–89`
- Adaptive loop: `CsvController/Program.cs:180–210`
- CPU usage read: `CsvController/Program.cs:200–203`
- Batching logic:
  - Window mode (`BatchSize=0`): `CsvController/Program.cs:26–36`, `61–68`
  - Fixed size (`BatchSize>0`): `CsvController/Program.cs:40–51`, `72–81`

## Worker Details
- CSV range parsing: `CsvWorker/Program.cs:20–41`
- Database/table ensure: `CsvWorker/Program.cs:51–74`
- Bulk insert with instance awareness: `CsvWorker/Program.cs:93–119`
- Arguments: `startIndex endIndex csvPath instances`

## CSV Format
Expected columns in `employees.csv` (comma‑delimited):
- `empname` (string)
- `empdob` (DateTime)
- `empdepartment` (string)
- `empsalary` (decimal)

## Sharding
- If files matching `employees_shard_*.csv` exist in the CSV directory, controller schedules each shard independently with the same batching strategy.

## Troubleshooting
- Build locks (file in use): Stop running controller/worker processes, then rebuild.
- CPU counter unavailable: The controller handles missing `PerformanceCounter` gracefully; run on Windows with proper permissions. If needed, add NuGet `System.Diagnostics.PerformanceCounter` to `CsvController.csproj`.
- NET6 EOL warning: Consider upgrading TargetFramework to `net8.0` and bumping `Microsoft.Data.SqlClient` to a secure version.

## Security
- No secrets are committed; SQL Server connects via LocalDB integrated security.
