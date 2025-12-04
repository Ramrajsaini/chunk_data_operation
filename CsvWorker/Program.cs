using System.Globalization; // Culture-aware parsing for DateTime and decimal
using System.Data; // DataTable for SqlBulkCopy
using Microsoft.Data.SqlClient; // SQL Server client for LocalDB connectivity
using Microsoft.VisualBasic.FileIO; // TextFieldParser for robust CSV handling

class Program // Application entry point container
{
    static int Main(string[] args) // Returns exit code indicating success or failure
    {
        if (args.Length < 2) return 1; // Require startIndex and endIndex arguments
        if (!int.TryParse(args[0], out var startIndex)) return 2; // Parse startIndex (zero-based)
        if (!int.TryParse(args[1], out var endIndex)) return 3; // Parse endIndex (inclusive)
        var csvPath = args.Length >= 3 && !string.IsNullOrWhiteSpace(args[2])
            ? Path.GetFullPath(args[2])
            : Path.Combine(Environment.CurrentDirectory, "employees.csv");
        if (!File.Exists(csvPath)) return 4; // Fail if CSV not found
        var instances = (args.Length >= 4 && int.TryParse(args[3], out var inst) && inst > 0) ? inst : 1; // Optional instance count

        var rows = new List<(string name, DateTime dob, string dept, decimal salary)>(); // Buffer for rows to insert
        using (var parser = new TextFieldParser(csvPath)) // Initialize CSV parser
        {
            parser.SetDelimiters(","); // Use comma delimiter
            parser.HasFieldsEnclosedInQuotes = true; // Support quoted values
            if (!parser.EndOfData) parser.ReadFields(); // Skip header row
            var idx = 0; // Zero-based index over data rows
            while (!parser.EndOfData) // Iterate rows until end
            {
                var fields = parser.ReadFields(); // Read next row
                if (fields == null || fields.Length < 4) { idx++; continue; } // Skip invalid rows
                if (idx >= startIndex && idx <= endIndex) // Process only rows in target range
                {
                    var name = fields[0]; // empname
                    var dob = DateTime.Parse(fields[1], CultureInfo.InvariantCulture); // empdob
                    var dept = fields[2]; // empdepartment
                    var salary = decimal.Parse(fields[3], CultureInfo.InvariantCulture); // empsalary
                    rows.Add((name, dob, dept, salary)); // Collect row for insertion
                } // End range guard block
                idx++; // Advance data row index
                if (idx > endIndex) break; // Early exit once past endIndex
            } // End row read loop
        } // End CSV parser using scope

        EnsureDatabaseAndTable(); // Create database/table if missing
        InsertRowsBulk(rows, instances); // Fast bulk insert buffered rows into dbo.employee
        return 0; // Success
    }

    static string MasterConnection() => "Server=(localdb)\\mssqllocaldb;Database=master;Integrated Security=true;TrustServerCertificate=true;"; // Connect to master to create DB
    static string TestDbConnection() => "Server=(localdb)\\mssqllocaldb;Database=test;Integrated Security=true;TrustServerCertificate=true;"; // Connect to the target 'test' DB

    static void EnsureDatabaseAndTable() // Idempotently ensure DB and dbo.employee exist
    {
        using var master = new SqlConnection(MasterConnection()); // Connect to master database
        master.Open(); // Open connection
        using var cmd = master.CreateCommand(); // Create SQL command
        cmd.CommandText = "IF DB_ID(N'test') IS NULL CREATE DATABASE test;"; // Create 'test' DB if missing
        cmd.ExecuteNonQuery(); // Execute command
        master.Close(); // Close connection

        using var conn = new SqlConnection(TestDbConnection()); // Connect to 'test' database
        conn.Open(); // Open connection
        using var tcmd = conn.CreateCommand(); // Create SQL command
        tcmd.CommandText = @"IF OBJECT_ID(N'dbo.employee', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.employee (
        Id INT IDENTITY(1,1) PRIMARY KEY,
        empname VARCHAR(300) NULL,
        empdob DATETIME NULL,
        empdepartment VARCHAR(300) NULL,
        empsalary DECIMAL(9,2) NULL
    )
END";
        tcmd.ExecuteNonQuery(); // Create table if not already present
    }

    static void InsertRows(List<(string name, DateTime dob, string dept, decimal salary)> rows) // Inserts buffered rows
    {
        if (rows.Count == 0) return; // No-op if nothing parsed
        using var conn = new SqlConnection(TestDbConnection()); // Open DB connection once
        conn.Open(); // Open connection
        foreach (var r in rows) // Insert each parsed row
        {
            using var cmd = conn.CreateCommand(); // Create parameterized insert command
            cmd.CommandText = "INSERT INTO dbo.employee (empname, empdob, empdepartment, empsalary) VALUES (@n, @d, @dep, @s)"; // Insert statement
            cmd.Parameters.AddWithValue("@n", r.name); // empname
            cmd.Parameters.AddWithValue("@d", r.dob); // empdob
            cmd.Parameters.AddWithValue("@dep", r.dept); // empdepartment
            cmd.Parameters.AddWithValue("@s", r.salary); // empsalary
            cmd.ExecuteNonQuery(); // Execute insert
        }
    }

    static void InsertRowsBulk(List<(string name, DateTime dob, string dept, decimal salary)> rows, int instances) // Bulk insert buffered rows
    {
        if (rows.Count == 0) return; // Nothing to insert
        using var conn = new SqlConnection(TestDbConnection()); // Open DB connection once
        conn.Open(); // Open connection
        var dt = new DataTable(); // Prepare in-memory table schema
        dt.Columns.Add("empname", typeof(string)); // Column: empname
        dt.Columns.Add("empdob", typeof(DateTime)); // Column: empdob
        dt.Columns.Add("empdepartment", typeof(string)); // Column: empdepartment
        dt.Columns.Add("empsalary", typeof(decimal)); // Column: empsalary
        foreach (var r in rows) // Populate rows
        {
            dt.Rows.Add(r.name, r.dob, r.dept, r.salary); // Add row to DataTable
        }
        var opts = instances > 1 ? SqlBulkCopyOptions.CheckConstraints : SqlBulkCopyOptions.TableLock | SqlBulkCopyOptions.CheckConstraints; // Reduce lock contention when many instances
        using var bulk = new SqlBulkCopy(conn, opts, null); // Configure bulk copy
        bulk.DestinationTableName = "dbo.employee"; // Target table
        bulk.EnableStreaming = true; // Stream data to server
        var targetBatch = instances > 1 ? 1000 : 4000; // Larger batches when single writer
        bulk.BatchSize = Math.Min(rows.Count, targetBatch); // Batch size for network/DB efficiency
        bulk.BulkCopyTimeout = 0; // No timeout for large operations
        bulk.ColumnMappings.Add("empname", "empname"); // Map columns by name
        bulk.ColumnMappings.Add("empdob", "empdob");
        bulk.ColumnMappings.Add("empdepartment", "empdepartment");
        bulk.ColumnMappings.Add("empsalary", "empsalary");
        bulk.WriteToServer(dt); // Perform bulk insert
    }
}
