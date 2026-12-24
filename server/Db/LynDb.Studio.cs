using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Json;
using LynServer.Util;

namespace LynServer.Db;

/// <summary>What Lyn Studio needs of the database: the statements of a request, tables with any name, their columns and
/// rows, and SQL a developer typed.</summary>
public static partial class LynDb
{
    private static readonly Lazy<bool> SqliteProgram = new(() =>
    {
        try
        {
            var psi = new ProcessStartInfo("sqlite3");
            psi.ArgumentList.Add("-version");
            return ChildProcess.Run(psi, null, TimeSpan.FromSeconds(10)).ExitCode == 0;
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException) { return false; }
    });

    /// <summary>Whether the sqlite3 program is on PATH: Connect and lyn.json's "database" run it.</summary>
    public static bool SqliteAvailable() => SqliteProgram.Value;

    /// <summary>One statement a request ran: Rows are those it read (0 for a write), Time is in Unix seconds.</summary>
    public sealed record QueryRecord(string Connection, string Sql, IReadOnlyList<object?> Bindings, int Rows, double DurationMs, double Time);

    private const int MaxRecorded = 200, MaxRecordedSql = 400_000;
    private static readonly AsyncLocal<List<QueryRecord>?> Recording = new();

    /// <summary>Notes the statements of this flow of execution (the first 200) in <paramref name="into"/>; null stops.</summary>
    internal static void RecordQueries(List<QueryRecord>? into) => Recording.Value = into;

    private static T Recorded<T>(Conn on, string sql, IReadOnlyList<object?>? parameters, Func<T> run)
    {
        var log = Recording.Value;
        if (log is null) return run();
        double at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var clock = Stopwatch.StartNew();
        int rows = 0;
        try
        {
            T result = run();
            if (result is System.Collections.ICollection list) rows = list.Count;
            return result;
        }
        finally
        {
            lock (log)
                if (log.Count < MaxRecorded)
                    log.Add(new QueryRecord(NameOf(on), sql.Length > MaxRecordedSql ? sql[..MaxRecordedSql] + "…" : sql, parameters?.ToArray() ?? Array.Empty<object?>(), rows, clock.Elapsed.TotalMilliseconds, at));
        }
    }

    private static string NameOf(Conn conn) =>
        Connections.FirstOrDefault(e => ReferenceEquals(e.Value, conn)).Key ?? "default"; // made with new Conn(), or replaced since

    /// <summary>Every connection of the app, and which database it is where that is known without opening it.</summary>
    internal static List<(string Name, SqlDialect? Dialect)> Registered() => Factories.Keys.Union(Connections.Keys, StringComparer.Ordinal)
        .Select(name => (name, Connections.TryGetValue(name, out var open) ? open.Dialect : Dialects.TryGetValue(name, out var said) ? said : (SqlDialect?)null)).ToList();

    /// <summary>The connections with a transaction that this flow of execution has open.</summary>
    internal static List<Conn> OpenTransactions() => Connections.Values.Where(c => c.InTransaction).ToList();

    /// <summary>Rolls back what a task left open (with a raw BEGIN): the app's own later writes would end up in it.</summary>
    internal static void RollBackAllBut(List<Conn> before)
    {
        foreach (var c in OpenTransactions().Except(before)) c.RollBackOpen();
    }

    public sealed partial class Conn
    {
        /// <summary>Opens it, when a driver has it and it isn't yet.</summary>
        internal void Open()
        {
            if (_ado is not null && _ado.State != ConnectionState.Open) WithAdo(() => { if (_ado.State != ConnectionState.Open) _ado.Open(); return true; });
        }

        /// <summary>As <see cref="HasTable"/>, but a database that doesn't answer is an error, not one without tables.</summary>
        internal bool TableIsThere(string table) => HasTable(table)
            || QueryOne(Dialect == SqlDialect.Sqlite ? "SELECT name FROM sqlite_master WHERE type='table' AND name = ?;" : CatalogSql("tables") + " AND table_name = ?;", new object?[] { table }) is not null;

        internal void RollBackOpen()
        {
            if (_tx.Value is { Depth: > 0 } open) RollbackOuter(open);
        }

        private static readonly Regex WritesRowsRe = new(@"\A(?:\s|--[^\n]*(?:\n|\z)|/\*.*?\*/)*(?:INSERT|UPDATE|DELETE|REPLACE|WITH)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

        private const int RunnerSeconds = 30;
        private const int RunnerBytes = 64 * 1024 * 1024;

        private static List<Dictionary<string, object?>> JsonRows(string raw) =>
            raw.Length == 0 ? new() : LynJson.ParseArray(raw).OfType<Dictionary<string, object?>>().ToList();

        /// <summary>The number of "SELECT changes() AS lyn_changes" after a statement's own output, whatever that was.</summary>
        private static long ChangesIn(string raw)
        {
            var m = Regex.Match(raw, @"\[\{""lyn_changes"":(\d+)\}\]\s*\z");
            return m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        }

        /// <summary>Quotes any name, one with spaces or quotes too: only for names the database gave.</summary>
        private string QuoteAny(string name)
        {
            char q = Dialect == SqlDialect.MySql ? '`' : '"';
            return q + name.Replace(q.ToString(), new string(q, 2)) + q;
        }

        /// <summary>The tables of the database by name, whatever they are called (not SQLite's own, sqlite_*).</summary>
        public List<string> TableNames()
        {
            var rows = QueryRows(Dialect switch
            {
                SqlDialect.Sqlite => "SELECT name FROM sqlite_master WHERE type = 'table';",
                // All that a statement finds without naming a schema: the search_path can hold several
                SqlDialect.Postgres => "SELECT c.relname AS name FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace"
                    + " WHERE c.relkind IN ('r', 'p') AND n.nspname = ANY (current_schemas(false)) AND pg_catalog.pg_table_is_visible(c.oid);",
                _ => CatalogSql("tables") + ";"
            });
            return rows.Select(r => Convert.ToString(r.GetValueOrDefault("name"), CultureInfo.InvariantCulture) ?? "")
                .Where(n => n.Length > 0 && (Dialect != SqlDialect.Sqlite || !n.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        /// <summary>A column as Studio shows it. PrimaryKey is right for a user who may only read, too.</summary>
        public sealed record ColumnInfo(string Name, string Type, bool Nullable, string? Default, bool PrimaryKey);

        /// <summary>The columns of a table that <see cref="TableNames"/> gave, in their order.</summary>
        public List<ColumnInfo> ColumnDetails(string table)
        {
            if (Dialect == SqlDialect.Sqlite)
                return QueryRows($"PRAGMA table_xinfo({QuoteAny(table)});")
                    .Where(r => Whole(r, "hidden") != 1) // a virtual table's: not in *
                    .Select(r => new ColumnInfo(Text(r, "name")!, Text(r, "type")!, Whole(r, "notnull") == 0, Text(r, "dflt_value"), Whole(r, "pk") > 0)).ToList();
            // Each from the server's own catalogue: information_schema's key views show only the keys of tables one owns
            string sql = Dialect switch
            {
                SqlDialect.Postgres => """
                    SELECT a.attname AS name, format_type(a.atttypid, a.atttypmod) AS type, CASE WHEN a.attnotnull THEN 0 ELSE 1 END AS nullable,
                      pg_get_expr(d.adbin, d.adrelid) AS dflt, CASE WHEN i.indrelid IS NULL THEN 0 ELSE 1 END AS pk
                    FROM pg_catalog.pg_class c
                    JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                    LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
                    LEFT JOIN pg_catalog.pg_index i ON i.indrelid = c.oid AND i.indisprimary AND a.attnum = ANY (i.indkey)
                    WHERE pg_catalog.pg_table_is_visible(c.oid) AND c.relname = ? AND c.relkind IN ('r', 'p') ORDER BY a.attnum;
                    """,
                SqlDialect.MySql => """
                    SELECT column_name AS name, column_type AS type, CASE WHEN is_nullable = 'YES' THEN 1 ELSE 0 END AS nullable,
                      column_default AS dflt, CASE WHEN column_key = 'PRI' THEN 1 ELSE 0 END AS pk
                    FROM information_schema.columns WHERE table_schema = DATABASE() AND table_name = ? ORDER BY ordinal_position;
                    """,
                _ => """
                    SELECT c.name AS name, t.name AS type, CAST(c.is_nullable AS INT) AS nullable, d.definition AS dflt,
                      CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns x JOIN sys.indexes i ON i.object_id = x.object_id AND i.index_id = x.index_id
                        WHERE i.is_primary_key = 1 AND x.object_id = c.object_id AND x.column_id = c.column_id) THEN 1 ELSE 0 END AS pk
                    FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
                    LEFT JOIN sys.default_constraints d ON d.object_id = c.default_object_id
                    WHERE c.object_id = OBJECT_ID(QUOTENAME(SCHEMA_NAME()) + '.' + QUOTENAME(?)) ORDER BY c.column_id;
                    """
            };
            return QueryRows(sql, new object?[] { table })
                .Select(r => new ColumnInfo(Text(r, "name") ?? "", Text(r, "type") ?? "", Whole(r, "nullable") != 0, Text(r, "dflt"), Whole(r, "pk") != 0)).ToList();
        }

        private static string? Text(Dictionary<string, object?> row, string key) =>
            row.GetValueOrDefault(key) is { } v and not DBNull ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

        private static long Whole(Dictionary<string, object?> row, string key) =>
            row.GetValueOrDefault(key) is { } v and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;

        /// <summary>The number of rows of a table that <see cref="TableNames"/> gave.</summary>
        public long RowCount(string table) => Whole(QueryOne($"SELECT COUNT(*) AS n FROM {QuoteAny(table)};") ?? new(), "n");

        /// <summary>One page of a table that <see cref="TableNames"/> gave, by its primary key when it has one.</summary>
        public List<Dictionary<string, object?>> PageOf(string table, IReadOnlyList<ColumnInfo> columns, long page, int perPage)
        {
            long skip = (Math.Max(1, page) - 1) * perPage;
            string order = string.Join(", ", columns.Where(c => c.PrimaryKey).Select(c => QuoteAny(c.Name)));
            if (Dialect == SqlDialect.SqlServer)
                return ReadOnlySelect($"SELECT * FROM {QuoteAny(table)} ORDER BY {(order.Length == 0 ? "(SELECT NULL)" : order)} OFFSET {skip} ROWS FETCH NEXT {perPage} ROWS ONLY", perPage).Rows;
            return ReadOnlySelect($"SELECT {(_ado is null ? ShownColumns(columns) : "*")} FROM {QuoteAny(table)}{(order.Length == 0 ? "" : " ORDER BY " + order)} LIMIT {perPage} OFFSET {skip}", perPage).Rows;
        }

        // The sqlite3 program would write all of a BLOB: its size and first bytes instead
        private string ShownColumns(IReadOnlyList<ColumnInfo> columns) => columns.Count == 0 ? "*" : string.Join(", ", columns.Select(c =>
        {
            string n = QuoteAny(c.Name);
            return $"CASE WHEN typeof({n}) = 'blob' THEN 'binary, ' || length({n}) || ' bytes: 0x' || lower(hex(substr({n}, 1, 32))) || CASE WHEN length({n}) > 32 THEN '...' ELSE '' END ELSE {n} END AS {n}";
        }));

        /// <summary>
        /// Runs one SELECT that can't write: SQLite with PRAGMA query_only, PostgreSQL and MySQL in a read-only transaction,
        /// and what is left is rolled back. Whether it is a single read is for the caller to check first (SqlGuard). At most
        /// 30 seconds. Gives the first <paramref name="keep"/> rows and the count of all it read.
        /// </summary>
        public (List<Dictionary<string, object?>> Rows, long Count) ReadOnlySelect(string sql, int keep)
        {
            if (_ado is null)
            {
                bool quoted = !JsonIsExact.Value;
                string raw = CliRunner((quoted ? ".mode quote\n.headers on\n" : "") + "PRAGMA query_only = ON;\n", sql + "\n;").Trim();
                var all = quoted ? QuotedRows(raw) : JsonRows(raw);
                return (all.Take(keep).ToList(), all.Count);
            }
            return WithAdo(() =>
            {
                if (_ado.State != ConnectionState.Open) _ado.Open();
                string? queryOnly = null; // as the app set it
                if (Dialect == SqlDialect.Sqlite)
                {
                    queryOnly = Convert.ToString(AdoRows("PRAGMA query_only;", null).FirstOrDefault()?.Values.FirstOrDefault(), CultureInfo.InvariantCulture);
                    RunInTxRaw("PRAGMA query_only = ON;");
                }
                else
                {
                    RunInTxRaw(Dialect switch { SqlDialect.Postgres => "BEGIN READ ONLY;", SqlDialect.MySql => "START TRANSACTION READ ONLY;", _ => "BEGIN TRANSACTION;" });
                }
                try
                {
                    using var cmd = CreateAdoCommand(sql, null);
                    cmd.CommandTimeout = RunnerSeconds;
                    using var reader = cmd.ExecuteReader();
                    var rows = new List<Dictionary<string, object?>>();
                    long count = 0;
                    while (reader.Read())
                    {
                        if (count++ < keep) rows.Add(AdoRow(reader));
                    }
                    return (rows, count);
                }
                finally
                {
                    // Whatever happened, the app gets its connection back as it was: read-only, it could not write any more
                    RunInTxRaw(Dialect == SqlDialect.Sqlite ? $"PRAGMA query_only = {(queryOnly is "1" ? "ON" : "OFF")};" : EndTransaction);
                }
            });
        }

        private string EndTransaction => Dialect == SqlDialect.SqlServer ? "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;" : "ROLLBACK;";

        private static Dictionary<string, object?> AdoRow(DbDataReader reader)
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            return row;
        }

        /// <summary>Runs SQL as it is written and says how many rows it changed. At most 30 seconds. A transaction
        /// that it leaves open is rolled back: with a driver, the app's own later writes would end up in it.</summary>
        public long Statement(string sql) => Statement(sql, out _);

        /// <param name="sql">What a developer typed.</param>
        /// <param name="leftOpen">Whether it left a transaction open, as far as the database says so: SQLite does.</param>
        internal long Statement(string sql, out bool leftOpen)
        {
            bool open = false;
            long changed;
            if (_ado is null)
            {
                // The program ends after it, and with it what is open. (Its last BEGIN only asks whether something is)
                try { changed = ChangesIn(CliRunner("", sql + "\n;\nBEGIN;\nSELECT changes() AS lyn_changes;").Trim()); }
                catch (InvalidOperationException e) when (e.Message.Contains("within a transaction", StringComparison.Ordinal)) { (changed, open) = (0, true); }
            }
            else
            {
                changed = WithAdo(() =>
                {
                    try
                    {
                        using var cmd = CreateAdoCommand(sql, null);
                        cmd.CommandTimeout = RunnerSeconds;
                        return Math.Max(0L, cmd.ExecuteNonQuery());
                    }
                    finally
                    {
                        if (!InTransaction)
                            try { RunInTxRaw(EndTransaction); open = Dialect == SqlDialect.Sqlite; } catch (Exception) { /* none was open */ }
                    }
                });
            }
            leftOpen = open;
            return changed;
        }

        /// <summary>
        /// SQL a developer typed, through the sqlite3 program: its own dot-commands are refused, and it can't run on.
        /// </summary>
        /// <param name="before">What Lyn sends ahead of it, commands of the program included.</param>
        private string CliRunner(string before, string sql)
        {
            foreach (string line in sql.Split('\n', '\r'))
                if (line.StartsWith('.')) throw new ArgumentException("A line can't start with a dot: sqlite3 would read it as one of its own commands");
            EnsureWal();
            // .explain off: EXPLAIN's rows as JSON too, not as the program's own table
            var r = ChildProcess.Run(SqlitePsi(true), ".timeout 5000\n.explain off\n" + before + sql + "\n", TimeSpan.FromSeconds(RunnerSeconds), RunnerBytes);
            if (r.ExitCode == 0) return r.Stdout;
            // Without the program's own line number: it counts the lines sent before the developer's
            string first = r.Stderr.Trim().Split('\n', 2)[0].Trim();
            throw new InvalidOperationException("SQLite error: " + Regex.Replace(first, @"^(?:Error: )?(?:(?:Parse|Runtime) error )?near line \d+: ", ""));
        }

        /// <summary>
        /// The sqlite3 program before 3.48 writes a BLOB in -json so that it can't be read back: a byte past 0x7f as it is
        /// (not UTF-8), or, from 3.44 on, every control character as u001b without the backslash, in a text too. Its quote
        /// mode says all of it; newer versions have an exact -json, and another quote mode.
        /// </summary>
        private static readonly Lazy<bool> JsonIsExact = new(() =>
        {
            var psi = new ProcessStartInfo("sqlite3");
            foreach (string a in new[] { "-json", ":memory:", "SELECT x'1bff' AS b;" }) psi.ArgumentList.Add(a);
            var r = ChildProcess.Run(psi, null, TimeSpan.FromSeconds(10));
            return r.ExitCode != 0 || r.Stdout.Contains("\"\\u001b\\u00ff\"", StringComparison.Ordinal);
        });

        /// <summary>
        /// The rows of sqlite3's quote mode, the column names first: 'text' with each quote doubled, X'00ff', NULL and
        /// numbers, with commas between them and a line for each row (a text has its line breaks as they are).
        /// </summary>
        internal static List<Dictionary<string, object?>> QuotedRows(string raw)
        {
            var rows = new List<Dictionary<string, object?>>();
            List<object?>? names = null;
            var values = new List<object?>();
            int at = 0, end = raw.Length;
            while (at < end)
            {
                if (raw[at] == '\'')
                {
                    var text = new StringBuilder();
                    for (at++; at < end; at++)
                    {
                        if (raw[at] == '\'' && (++at >= end || raw[at] != '\'')) break;
                        text.Append(raw[at]);
                    }
                    values.Add(text.ToString());
                }
                else
                {
                    int from = at;
                    while (at < end && raw[at] is not (',' or '\r' or '\n')) at++;
                    values.Add(QuotedValue(raw[from..at]));
                }
                if (at < end && raw[at] == ',') { at++; continue; }
                while (at < end && raw[at] is '\r' or '\n') at++;
                if (names is null) names = values;
                else
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (int i = 0; i < names.Count && i < values.Count; i++) row[names[i]?.ToString() ?? ""] = values[i];
                    rows.Add(row);
                }
                values = new List<object?>();
            }
            return rows;
        }

        private static object? QuotedValue(string word)
        {
            if (word == "NULL") return null;
            if (word.EndsWith("Inf", StringComparison.Ordinal)) return word.StartsWith('-') ? double.NegativeInfinity : double.PositiveInfinity;
            if (word.StartsWith("X'", StringComparison.OrdinalIgnoreCase)) return Convert.FromHexString(word[2..^1]);
            return LynJson.Parse(word); // as -json's numbers are read
        }
    }
}
