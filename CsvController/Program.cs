using System.Diagnostics; // Provides process APIs to spawn the worker console app
using System.Text.Json; // Used to parse JSON configuration (appsettings.json)
using Microsoft.VisualBasic.FileIO; // TextFieldParser for safe CSV reading
using System.Threading; // Threading utilities for coordination and timing
using System.Threading.Tasks; // Task-based async/await primitives

class Program // Application entry point container
{
    static async Task<int> Main(string[] args) // Returns an exit code indicating success/failure
    {
        var configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json"); // Resolve config file near the built executable
        if (!File.Exists(configPath)) return 1; // Fail if config is missing
        var json = File.ReadAllText(configPath); // Load raw JSON text
        var cfg = JsonSerializer.Deserialize<Config>(json); // Deserialize into strongly-typed config object
        if (cfg == null || cfg.Instances < 1) return 2; // Validate config contents
        var csvPath = string.IsNullOrWhiteSpace(cfg.CsvPath)
            ? Path.Combine(Environment.CurrentDirectory, "employees.csv")
            : cfg.CsvPath; // Default to employees.csv when CsvPath not provided
        if (!File.Exists(csvPath)) return 3; // Fail if CSV path does not exist

        var dir = Path.GetDirectoryName(csvPath) ?? Environment.CurrentDirectory; // Directory containing the CSV
        var shardFiles = Directory.GetFiles(dir, "employees_shard_*.csv").OrderBy(f => f).ToList(); // Discover shard files if present
        var jobs = new List<(string file, int start, int end)>(); // Work units: file plus inclusive row range
        if (shardFiles.Count == 0) // No shards: schedule over the single CSV
        {
            var totalRows = CountDataRows(csvPath); // Count data rows in the main CSV
            if (cfg.BatchSize == 0) // Window mode: derive batch size from IndexStart/IndexEnd
            {
                var window = Math.Max(1, cfg.IndexEnd - cfg.IndexStart + 1); // Window length when BatchSize=0
                var s = Math.Max(0, cfg.IndexStart); // Starting index for first window
                while (s < totalRows) // Emit sequential windows until end of file
                { // Begin window emission block
                    var e = Math.Min(s + window - 1, totalRows - 1); // Compute inclusive end for this window
                    jobs.Add((csvPath, s, e)); // Queue job for the current window
                    s = e + 1; // Advance to next window start
                }
            }
            else
            {
                var rangeStart = Math.Max(0, cfg.IndexStart); // Lower bound (clamped to zero)
                var rangeEnd = cfg.IndexEnd >= 0 ? Math.Min(cfg.IndexEnd, totalRows - 1) : totalRows - 1; // Upper bound (clamped to last row)
                if (rangeEnd >= rangeStart) // Only schedule if range is valid
                {
                    var s = rangeStart; // Current batch start within range
                    while (s <= rangeEnd) // Emit fixed-size batches
                    {
                        var e = Math.Min(s + cfg.BatchSize - 1, rangeEnd); // Inclusive end capped at rangeEnd
                        jobs.Add((csvPath, s, e)); // Queue job for this batch
                        s = e + 1; // Move to next batch start
                    }
                }
            }
        }
        else
        {
            foreach (var shardFile in shardFiles) // Iterate over shard files and schedule per shard
            {
                var totalRows = CountDataRows(shardFile); // Count rows in this shard
                if (cfg.BatchSize == 0) // Window mode across this shard
                {
                    var window = Math.Max(1, cfg.IndexEnd - cfg.IndexStart + 1); // Window length derived from index range
                    var s = Math.Max(0, cfg.IndexStart); // Starting index for first window
                    while (s < totalRows) // Emit windows until shard end
                    {
                        var e = Math.Min(s + window - 1, totalRows - 1); // Compute inclusive end for this window
                        jobs.Add((shardFile, s, e)); // Queue job for this shard window
                        s = e + 1; // Advance to next window start
                    }
                }
                else
                {
                    var rangeStart = Math.Max(0, cfg.IndexStart); // Lower bound within shard
                    var rangeEnd = cfg.IndexEnd >= 0 ? Math.Min(cfg.IndexEnd, totalRows - 1) : totalRows - 1; // Upper bound within shard
                    if (rangeEnd < rangeStart) continue; // Skip invalid ranges
                    var s = rangeStart; // Current batch start
                    while (s <= rangeEnd) // Emit fixed-size batches within range
                    {
                        var e = Math.Min(s + cfg.BatchSize - 1, rangeEnd); // Inclusive end for this batch
                        jobs.Add((shardFile, s, e)); // Queue job for this shard batch
                        s = e + 1; // Move to next batch start
                    }
                }
            }
        }

        var cores = Environment.ProcessorCount;
        var maxParallel = Math.Max(1, Math.Min(cfg.Instances, cores));
        await RunJobsAdaptive(jobs, maxParallel);

        return 0; // Success
    }

    static int CountDataRows(string csvPath) // Counts valid data rows, skipping header
    {
        var count = 0; // Initialize counter
        using var parser = new TextFieldParser(csvPath); // Create CSV parser
        parser.SetDelimiters(","); // Use comma as delimiter
        parser.HasFieldsEnclosedInQuotes = true; // Support quoted fields
        if (!parser.EndOfData) parser.ReadFields(); // Skip header row
        while (!parser.EndOfData) // Iterate through all data rows
        {
            var fields = parser.ReadFields(); // Read a row
            if (fields != null && fields.Length >= 4) count++; // Count only rows with all expected fields
        }
        return count; // Return total data rows
    }


    class Config // Strongly-typed view of appsettings.json
    {
        public int Instances { get; set; } // Max concurrent workers requested
        public int BatchSize { get; set; } // Rows per batch; 0 enables window mode
        public int IndexStart { get; set; } // Inclusive start index for range/window
        public int IndexEnd { get; set; } // Inclusive end index for range/window
        public string CsvPath { get; set; } = string.Empty; // Optional path to employees.csv
    }

    

    static async Task RunWorkerAsync(int startIndex, int endIndex, string csvPath, int instances) // Spawn CsvWorker for the given row range
    {
        var workerExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "CsvWorker", "bin", "Debug", "net6.0", "CsvWorker.exe"));
        var useExe = File.Exists(workerExe);
        var psi = new ProcessStartInfo
        {
            FileName = useExe ? workerExe : "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(csvPath) ?? Environment.CurrentDirectory
        };
        if (useExe)
        {
            psi.ArgumentList.Add(startIndex.ToString());
            psi.ArgumentList.Add(endIndex.ToString());
            psi.ArgumentList.Add(csvPath);
            psi.ArgumentList.Add(instances.ToString());
        } // End exe launch argument list
        else // Fallback to launching worker via dotnet run when exe not found
        {
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "CsvWorker", "CsvWorker.csproj")));
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(startIndex.ToString());
            psi.ArgumentList.Add(endIndex.ToString());
            psi.ArgumentList.Add(csvPath);
            psi.ArgumentList.Add(instances.ToString());
        } // End dotnet run fallback argument list
        using var proc = Process.Start(psi); // Launch worker process
        if (proc == null) throw new InvalidOperationException("Failed to start worker process.");
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { } // Reduce priority to be CPU friendly
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(); // Start reading stdout asynchronously
        var stderrTask = proc.StandardError.ReadToEndAsync(); // Start reading stderr asynchronously
        await proc.WaitForExitAsync(); // Await process completion
        var stdout = await stdoutTask; // Collect stdout content
        var stderr = await stderrTask; // Collect stderr content
        if (stdout.Length > 0) Console.WriteLine(stdout); // Print worker stdout
        if (stderr.Length > 0) Console.Error.WriteLine(stderr); // Print worker stderr
        if (proc.ExitCode != 0) throw new InvalidOperationException($"Worker failed with exit code {proc.ExitCode}");
    }

    
    static async Task RunJobsFixed(List<(string file, int start, int end)> jobs, int maxParallel) // Fixed concurrency scheduler
    {
        var sem = new SemaphoreSlim(Math.Max(1, maxParallel)); // Limit concurrent workers to maxParallel
        var tasks = new List<Task>(); // Track launched worker tasks
        foreach (var job in jobs) // Iterate all scheduled jobs
        {
            await sem.WaitAsync(); // Acquire a slot before launching
            tasks.Add(Task.Run(async () => // Launch worker asynchronously
            { // Begin worker task body
                try { await RunWorkerAsync(job.start, job.end, job.file, maxParallel); } // Execute worker for the job range
                finally { sem.Release(); } // Always release slot when done
            })); // End worker task creation
        }
        await Task.WhenAll(tasks); // Wait for all workers to complete
    }

    static async Task RunJobsAdaptive(List<(string file, int start, int end)> jobs, int maxParallel) // Adaptive concurrency scheduler
    {
        var running = new List<Task>(); // Currently running worker tasks
        var high = 80f; // High CPU threshold (%) to throttle
        var low = 40f; // Low CPU threshold (%) to scale up
        int allowed = Math.Min(2, maxParallel); // Initial allowed concurrency
        int next = 0; // Index of next job to start
        PerformanceCounter? cpu = null; // CPU monitor instance
        try { cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpu.NextValue(); } catch { cpu = null; } // Initialize counter (first call primes it)
        while (next < jobs.Count || running.Count > 0) // Continue until all jobs started and finished
        { // Begin adaptive scheduling loop
            while (running.Count < allowed && next < jobs.Count) // Launch up to 'allowed' concurrent tasks
            { // Begin launch loop
                var job = jobs[next++]; // Fetch next job
                running.Add(RunWorkerAsync(job.start, job.end, job.file, allowed)); // Start worker passing current allowed concurrency
            } // End launch loop
            if (running.Count == 0) break; // Exit if nothing running
            var finished = await Task.WhenAny(running); // Wait for any task to finish
            running.Remove(finished); // Remove completed task from tracking
            float? usage = null; // Observed CPU usage
            if (cpu != null) // If CPU counter available
            { // Begin CPU reading block
                try { usage = cpu.NextValue(); } catch { usage = null; } // Read CPU usage safely
            } // End CPU reading block
            if (usage.HasValue) // Adjust concurrency based on CPU
            { // Begin adjustment block
                if (usage.Value >= high && allowed > 1) allowed--; // Throttle when CPU high
                else if (usage.Value <= low && allowed < maxParallel) allowed++; // Scale up when CPU low
            } // End adjustment block
        } // End adaptive scheduling loop
    }
}
