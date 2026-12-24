using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Json;
using LynServer.Runtime;
using LynServer.Util;

namespace LynServer.Db;

/// <summary>
/// Zero-dependency database layer supporting hardened SQLite3 + pluggable ADO.NET DbConnection
/// (SQL Server, PostgreSQL, MySQL, SQLite), lazy registration, transactions with savepoints,
/// fluent Query Builder, Schema Builder, Migrator, and ActiveRecord LynModel ORM with LiveHub auto-notify.
/// </summary>
public static partial class LynDb
{
    private static readonly ConcurrentDictionary<string, Func<Conn>> Factories = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Conn> Connections = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, object> Opening = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SqlDialect> Dialects = new(StringComparer.Ordinal);
    private static readonly Regex IdentRe = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "=", "!=", "<>", "<", "<=", ">", ">=", "LIKE", "NOT LIKE", "IN", "NOT IN", "IS", "IS NOT"
    };

    public static void Register(Func<Conn> factory, string name = "default")
    {
        Factories[name] = factory;
        Dialects.TryRemove(name, out _);
        Connections.TryRemove(name, out _);
        DatabaseChanged();
    }

    /// <summary>As the other one, and tells Lyn Studio which database it is before it is opened.</summary>
    public static void Register(Func<Conn> factory, string name, SqlDialect dialect)
    {
        Register(factory, name);
        Dialects[name] = dialect;
    }

    public static Conn Connect(string sqlitePath, string name = "default", bool wal = false)
    {
        var c = new Conn(sqlitePath, wal, null);
        Connections[name] = c;
        DatabaseChanged();
        return c;
    }

    /// <summary>The SQL a connection speaks: identifier quotes, auto-increment ids, upserts, LIMIT and catalog queries.</summary>
    public enum SqlDialect { Sqlite, Postgres, MySql, SqlServer }

    /// <summary>
    /// Any ADO.NET connection. The dialect comes from the connection's type (Npgsql, MySqlConnector / MySql.Data,
    /// SqlClient, Microsoft.Data.Sqlite) unless <paramref name="dialect"/> names it.
    /// </summary>
    public static Conn ConnectAdo(DbConnection dbConn, string name = "default", SqlDialect? dialect = null)
    {
        var c = new Conn(":ado:", false, dbConn, dialect);
        Connections[name] = c;
        DatabaseChanged();
        return c;
    }

    // Values read from one database must not answer for another (another tenant, another test suite)
    private static void DatabaseChanged() => Permissions.ResetDatabaseCaches();

    /// <summary>True while a transaction is open on the connection in the current flow (see Conn.InTransaction).</summary>
    public static bool InTransaction(string connName = "default") =>
        Connections.TryGetValue(connName, out var c) && c.InTransaction;

    public static bool HasConnection(string name = "default") =>
        Connections.ContainsKey(name) || Factories.ContainsKey(name);

    public static Conn Connection(string name = "default")
    {
        if (Connections.TryGetValue(name, out var c)) return c;
        // One request opens it, and the others wait for that: two at once would each have a connection of their own
        lock (Opening.GetOrAdd(name, _ => new object()))
        {
            if (Connections.TryGetValue(name, out c)) return c;
            if (Factories.TryGetValue(name, out var f))
            {
                c = f() ?? throw new InvalidOperationException($"The LynDb connection '{name}' wasn't opened: its factory returned null");
                if (ReferenceEquals(Factories.GetValueOrDefault(name), f)) Connections[name] = c; // (registered anew meanwhile)
                return c;
            }
        }
        throw new InvalidOperationException($"No LynDb connection registered for '{name}'");
    }

    public static bool HasTable(string tableName, string connName = "default") =>
        HasConnection(connName) && Connection(connName).HasTable(tableName);

    public static List<string> Columns(string tableName, string connName = "default") =>
        HasConnection(connName) ? Connection(connName).Columns(tableName) : new List<string>();

    public static Query Table(string tableName, string connName = "default") =>
        Connection(connName).Table(tableName);

    /// <summary>Runs <paramref name="action"/> after the open transaction commits (never if it rolls back), or now.</summary>
    public static void AfterCommit(Action action, string connName = "default") => Connection(connName).AfterCommit(action);

    public static T Transaction<T>(Func<Conn, T> work, bool immediate = false, string connName = "default") =>
        Connection(connName).Transaction(work, immediate);

    public static void Transaction(Action<Conn> work, bool immediate = false, string connName = "default") =>
        Connection(connName).Transaction(c => { work(c); return true; }, immediate);

    public static void Reset()
    {
        Factories.Clear();
        Dialects.Clear();
        Connections.Clear();
        DatabaseChanged();
    }

    public static string QuoteIdent(string? name)
    {
        if (string.IsNullOrEmpty(name) || !IdentRe.IsMatch(name))
            throw new ArgumentException($"Invalid SQL identifier: {(name is null ? "null" : name[..Math.Min(name.Length, 40)])}");
        return $"\"{name}\"";
    }

    public sealed partial class Conn
    {
        private static bool? _sqliteSafeSupported;
        private static readonly Regex TxControlRe = new(@"^\s*(BEGIN|COMMIT|END|ROLLBACK)\b(?!\s+TO\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private readonly string _path;
        private readonly bool _wal;
        private readonly DbConnection? _ado;
        // One ADO connection serves every request, and no driver allows using it from two threads at once: each
        // statement takes the gate, and a transaction keeps it, so another request's write can't land inside it.
        private readonly SemaphoreSlim _adoGate = new(1, 1);
        private static readonly TimeSpan AdoGateTimeout = TimeSpan.FromSeconds(30);
        private readonly object _walLock = new();
        private bool _walApplied;

        // The transaction open in this flow of execution (thread or async flow), if any: its depth, the ADO
        // transaction or the sqlite3 process that holds it, and the live notifications waiting for COMMIT.
        private readonly AsyncLocal<TxState?> _tx = new();

        private sealed class TxState
        {
            public int Depth;
            public bool Manual;
            public bool HoldsGate;
            public DbTransaction? AdoTx;
            public SqliteSession? Cli;
            public readonly List<(string Channel, object? Payload)> Pending = new();
            public readonly List<Action> AfterCommit = new();
        }

        public bool IsAdo => _ado is not null;
        public string PathSpec => _path;

        /// <summary>True while a transaction is open on this connection in the current flow: one begun by
        /// Transaction() (nested ones and savepoints included) or by a raw BEGIN passed to Execute().</summary>
        public bool InTransaction => _tx.Value is { Depth: > 0 };

        public SqlDialect Dialect { get; }

        public Conn(string path, bool wal, DbConnection? ado) : this(path, wal, ado, null) { }

        public Conn(string path, bool wal, DbConnection? ado, SqlDialect? dialect)
        {
            _path = path;
            _wal = wal;
            _ado = ado;
            Dialect = dialect ?? DetectDialect(ado);
            if (ado is null && path != ":memory:")
            {
                string? parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            }
        }

        private static SqlDialect DetectDialect(DbConnection? ado)
        {
            if (ado is null) return SqlDialect.Sqlite;
            string t = (ado.GetType().FullName ?? "").ToLowerInvariant();
            if (t.Contains("npgsql") || t.Contains("postgres")) return SqlDialect.Postgres;
            if (t.Contains("mysql") || t.Contains("mariadb")) return SqlDialect.MySql;
            if (t.Contains("sqlclient") || t.Contains("sqlserver")) return SqlDialect.SqlServer;
            return SqlDialect.Sqlite;
        }

        /// <summary>A checked identifier, quoted for this connection's dialect ("name", or `name` on MySQL).</summary>
        public string Ident(string? name)
        {
            string q = QuoteIdent(name);
            return Dialect == SqlDialect.MySql ? "`" + q[1..^1] + "`" : q;
        }

        private static bool SqliteSafeSupported()
        {
            if (_sqliteSafeSupported.HasValue) return _sqliteSafeSupported.Value;
            try
            {
                var psi = new ProcessStartInfo("sqlite3");
                psi.ArgumentList.Add("-safe");
                psi.ArgumentList.Add(":memory:");
                psi.ArgumentList.Add("SELECT 1;");
                var r = ChildProcess.Run(psi, null, TimeSpan.FromSeconds(10));
                _sqliteSafeSupported = r.ExitCode == 0 && r.Stdout.Trim() == "1";
            }
            catch
            {
                _sqliteSafeSupported = false;
            }
            return _sqliteSafeSupported.Value;
        }

        public static string QuoteVal(object? val)
        {
            if (val is null || val is DBNull) return "NULL";
            if (val is bool b) return b ? "1" : "0";
            if (val is byte or sbyte or short or ushort or int or uint or long or ulong)
                return Convert.ToString(val, CultureInfo.InvariantCulture)!;
            if (val is double d) return double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "NULL";
            if (val is float f) return float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "NULL";
            if (val is decimal m) return m.ToString(CultureInfo.InvariantCulture);
            if (val is byte[] bytes) return $"X'{Convert.ToHexString(bytes)}'";
            string s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
            // SQLite text stops at a NUL: the value would be stored cut short without an error
            if (s.Contains('\0')) throw new ArgumentException("NUL byte in an SQL text value");
            foreach (char c in s)
            {
                if (c < 0x20 || c == 0x7f || c is '\u2028' or '\u2029')
                    return $"CAST(X'{Convert.ToHexString(Encoding.UTF8.GetBytes(s))}' AS TEXT)";
            }
            return $"'{s.Replace("'", "''")}'";
        }

        /// <summary>
        /// The SQL with each `?` placeholder written by <paramref name="name"/> (0-based). A `?` inside a string
        /// literal, a quoted identifier or a comment is text, not a placeholder.
        /// </summary>
        internal static string NamePlaceholders(string sql, int count, Func<int, string> name)
        {
            var outSb = new StringBuilder(sql.Length + count * 4);
            int idx = 0;
            for (int i = 0; i < sql.Length; i++)
            {
                char c = sql[i];
                char close = c switch { '\'' => '\'', '"' => '"', '`' => '`', _ => '\0' };
                if (close != '\0')
                {
                    int end = sql.IndexOf(close, i + 1);
                    end = end < 0 ? sql.Length - 1 : end;
                    outSb.Append(sql, i, end - i + 1);
                    i = end; // '' inside a literal is two literals in a row: the same text
                    continue;
                }
                if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
                {
                    int end = sql.IndexOf('\n', i);
                    end = end < 0 ? sql.Length - 1 : end;
                    outSb.Append(sql, i, end - i + 1);
                    i = end;
                    continue;
                }
                if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? sql.Length - 1 : end + 1;
                    outSb.Append(sql, i, end - i + 1);
                    i = end;
                    continue;
                }
                if (c == '?')
                {
                    if (idx >= count) throw new ArgumentException("Not enough bind params for SQL: " + sql);
                    outSb.Append(name(idx++));
                    continue;
                }
                outSb.Append(c);
            }
            return outSb.ToString();
        }

        /// <summary>
        /// The sqlite3 CLI driver binds values too: each one goes into the shell's parameter table as a literal that
        /// holds no character of the value (text as hex), and the statement reads it as ?1, ?2, ... So no value is
        /// ever part of the SQL text.
        /// </summary>
        private static string BindForCli(string sql, IReadOnlyList<object?>? parameters)
        {
            if (parameters is null || parameters.Count == 0) return sql;
            var sb = new StringBuilder();
            sb.Append(".parameter clear\n");
            for (int i = 0; i < parameters.Count; i++)
                sb.Append(".parameter set ?").Append(i + 1).Append(' ').Append(CliLiteral(parameters[i])).Append('\n');
            sb.Append(NamePlaceholders(sql, parameters.Count, i => "?" + (i + 1).ToString(CultureInfo.InvariantCulture)));
            return sb.ToString();
        }

        /// <summary>A value as the sqlite3 shell's .parameter set reads it: a number, NULL, or hex.</summary>
        private static string CliLiteral(object? val)
        {
            if (val is null || val is DBNull) return "NULL";
            if (val is bool b) return b ? "1" : "0";
            if (val is byte or sbyte or short or ushort or int or uint or long or ulong)
                return Convert.ToString(val, CultureInfo.InvariantCulture)!;
            if (val is double d) return double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "NULL";
            if (val is float f) return float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "NULL";
            if (val is decimal m) return m.ToString(CultureInfo.InvariantCulture);
            if (val is byte[] bytes) return $"X'{Convert.ToHexString(bytes)}'";
            string s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
            // Stored whole, but the sqlite3 shell prints text only up to a NUL: it would read back cut short
            if (s.Contains('\0')) throw new ArgumentException("NUL byte in an SQL text value (the sqlite3 CLI driver can't read it back; store it as byte[] or use LynDb.ConnectAdo)");
            return $"\"CAST(X'{Convert.ToHexString(Encoding.UTF8.GetBytes(s))}' AS TEXT)\"";
        }

        private void EnsureWal()
        {
            if (!_wal || _walApplied || _path == ":memory:" || _ado is not null) return;
            lock (_walLock)
            {
                if (_walApplied) return;
                _walApplied = true;
                RunSqliteCli("PRAGMA journal_mode = WAL;", "PRAGMA journal_mode = WAL;", false);
            }
        }

        internal static string RedactStderr(string stderr)
        {
            string first = stderr.Split('\n', 2)[0].Trim();
            first = Regex.Replace(first, @"'(?:[^']|'')*'", "'…'");
            return first.Length > 300 ? first[..300] + "…" : first;
        }

        private ProcessStartInfo SqlitePsi(bool asJson)
        {
            var psi = new ProcessStartInfo("sqlite3");
            psi.ArgumentList.Add("-bail");
            if (SqliteSafeSupported()) psi.ArgumentList.Add("-safe");
            if (asJson) psi.ArgumentList.Add("-json");
            psi.ArgumentList.Add(_path.StartsWith('-') ? "./" + _path : _path);
            return psi;
        }

        private string RunSqliteCli(string sql, string template, bool asJson)
        {
            var tx = _tx.Value;
            if (tx is not null && tx.Depth > 0)
            {
                if (tx.Cli is null) throw new InvalidOperationException("The transaction was aborted by an earlier error; roll it back");
                return tx.Cli.Run(sql, template);
            }
            // .timeout: wait for a lock another process (or an open transaction) holds instead of failing at once
            var r = ChildProcess.Run(SqlitePsi(asJson), ".timeout 5000\n" + sql + "\n");
            if (r.ExitCode != 0)
                throw new InvalidOperationException($"SQLite error: {RedactStderr(r.Stderr)} (SQL: {template})");
            return r.Stdout;
        }

        private void EnterAdoGate()
        {
            if (!_adoGate.Wait(AdoGateTimeout))
                throw new TimeoutException("The database connection was busy for 30s: a transaction on it is still open");
        }

        private T WithAdo<T>(Func<T> work)
        {
            if (InTransaction) return work(); // this flow has the gate
            EnterAdoGate();
            try { return work(); }
            finally { _adoGate.Release(); }
        }

        private DbCommand CreateAdoCommand(string sql, IReadOnlyList<object?>? parameters)
        {
            if (_ado!.State != ConnectionState.Open) _ado.Open();
            var cmd = _ado.CreateCommand();
            var tx = _tx.Value;
            if (tx?.AdoTx is not null) cmd.Transaction = tx.AdoTx;
            if (parameters is { Count: > 0 })
            {
                cmd.CommandText = NamePlaceholders(sql, parameters.Count, i =>
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = "@p" + i.ToString(CultureInfo.InvariantCulture);
                    p.Value = parameters[i] ?? DBNull.Value;
                    cmd.Parameters.Add(p);
                    return p.ParameterName;
                });
            }
            else
            {
                cmd.CommandText = sql;
            }
            return cmd;
        }

        public int Execute(string sql, IReadOnlyList<object?>? parameters = null)
        {
            var ctl = TxControlRe.Match(sql);
            if (ctl.Success) return ExecuteTxControl(ctl.Groups[1].Value.ToUpperInvariant(), sql);
            return Recorded(this, sql, parameters, () => ExecuteNow(sql, parameters));
        }

        private int ExecuteNow(string sql, IReadOnlyList<object?>? parameters)
        {
            if (_ado is not null)
            {
                return WithAdo(() =>
                {
                    using var cmd = CreateAdoCommand(sql, parameters);
                    return cmd.ExecuteNonQuery();
                });
            }
            EnsureWal();
            // Only these set changes(): after another statement it still says what the one before changed
            if (!WritesRowsRe.IsMatch(sql))
            {
                RunSqliteCli(BindForCli(sql, parameters), sql, false);
                return 0;
            }
            string raw = RunSqliteCli(BindForCli(sql, parameters) + "\n;\nSELECT changes() AS lyn_changes;", sql, true).Trim();
            return (int)Math.Min(int.MaxValue, ChangesIn(raw));
        }

        public List<Dictionary<string, object?>> QueryRows(string sql, IReadOnlyList<object?>? parameters = null) =>
            Recorded(this, sql, parameters, () => QueryNow(sql, parameters));

        private List<Dictionary<string, object?>> QueryNow(string sql, IReadOnlyList<object?>? parameters)
        {
            if (_ado is not null) return WithAdo(() => AdoRows(sql, parameters));

            EnsureWal();
            return JsonRows(RunSqliteCli(BindForCli(sql, parameters), sql, true).Trim());
        }

        private List<Dictionary<string, object?>> AdoRows(string sql, IReadOnlyList<object?>? parameters)
        {
            using var cmd = CreateAdoCommand(sql, parameters);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Dictionary<string, object?>>();
            while (reader.Read())
                rows.Add(AdoRow(reader));
            return rows;
        }

        public Dictionary<string, object?>? QueryOne(string sql, IReadOnlyList<object?>? parameters = null)
        {
            var rows = QueryRows(sql, parameters);
            return rows.Count > 0 ? rows[0] : null;
        }

        public long InsertReturningId(string sql, IReadOnlyList<object?>? parameters = null) =>
            Recorded(this, sql, parameters, () => InsertNow(sql, parameters));

        private long InsertNow(string sql, IReadOnlyList<object?>? parameters)
        {
            if (_ado is not null)
            {
                // Both statements under one gate: another insert in between would give this caller its id
                return WithAdo<long>(() =>
                {
                    string insert = sql.TrimEnd().TrimEnd(';');
                    Dictionary<string, object?>? row;
                    switch (Dialect)
                    {
                        case SqlDialect.Postgres: // the table's "id", as Laravel's insertGetId
                            row = AdoRows(insert + " RETURNING \"id\";", parameters).FirstOrDefault();
                            break;
                        case SqlDialect.SqlServer: // SCOPE_IDENTITY() is only known in the batch of the INSERT
                            row = AdoRows(insert + "; SELECT CAST(SCOPE_IDENTITY() AS BIGINT) AS id;", parameters).FirstOrDefault();
                            break;
                        default:
                            using (var cmd = CreateAdoCommand(sql, parameters))
                                if (cmd.ExecuteNonQuery() == 0) return 0L; // a trigger left the row out: the last id is another row's
                            row = AdoRows(Dialect == SqlDialect.MySql ? "SELECT LAST_INSERT_ID() AS id;" : "SELECT last_insert_rowid() AS id;", null).FirstOrDefault();
                            break;
                    }
                    object? v = row?.Values.FirstOrDefault();
                    // 0 for an id that is no number: a uuid, a text
                    return long.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out long id) ? id : 0;
                });
            }
            EnsureWal();
            string combined = BindForCli(sql.TrimEnd(';'), parameters) + "; SELECT CASE WHEN changes() > 0 THEN last_insert_rowid() ELSE 0 END AS id;";
            string raw = RunSqliteCli(combined, sql, true).Trim();
            if (raw.Length == 0) return 0;
            var arr = LynJson.ParseArray(raw);
            if (arr.Count > 0 && arr[0] is Dictionary<string, object?> d && d.TryGetValue("id", out var idv) && idv is not null)
                return Convert.ToInt64(idv);
            return 0;
        }

        /// <summary>
        /// Runs work in a transaction: committed when it returns, rolled back when it throws. Nested calls use
        /// savepoints. On the sqlite3 CLI driver one sqlite3 process holds the transaction for its whole length, so
        /// it really is one transaction (before, each statement ran in a process of its own and nothing rolled back).
        /// Live notifications for writes inside it are sent after the outermost COMMIT, and dropped on ROLLBACK.
        /// </summary>
        public T Transaction<T>(Func<Conn, T> work, bool immediate = false)
        {
            var st = _tx.Value;
            if (st is null || st.Depth == 0)
            {
                st = new TxState();
                BeginOuter(st, immediate ? "BEGIN IMMEDIATE;" : "BEGIN;");
                try
                {
                    T r = work(this);
                    CommitOuter(st);
                    return r;
                }
                catch
                {
                    RollbackOuter(st);
                    throw;
                }
            }

            string sp = "lyn_sp_" + (++st.Depth);
            int mark = st.Pending.Count;
            int actionMark = st.AfterCommit.Count;
            try
            {
                RunInTx(Dialect == SqlDialect.SqlServer ? $"SAVE TRANSACTION {sp};" : $"SAVEPOINT {sp};");
                T r = work(this);
                if (Dialect != SqlDialect.SqlServer) RunInTx($"RELEASE SAVEPOINT {sp};");
                return r;
            }
            catch
            {
                try
                {
                    if (Dialect == SqlDialect.SqlServer) RunInTx($"ROLLBACK TRANSACTION {sp};");
                    else { RunInTx($"ROLLBACK TO SAVEPOINT {sp};"); RunInTx($"RELEASE SAVEPOINT {sp};"); }
                }
                catch { /* the outer rollback undoes it */ }
                if (st.Pending.Count > mark) st.Pending.RemoveRange(mark, st.Pending.Count - mark);
                if (st.AfterCommit.Count > actionMark) st.AfterCommit.RemoveRange(actionMark, st.AfterCommit.Count - actionMark);
                throw;
            }
            finally
            {
                st.Depth--;
            }
        }

        private void RunInTx(string sql)
        {
            if (_ado is not null)
            {
                using var cmd = CreateAdoCommand(sql, null);
                cmd.ExecuteNonQuery();
            }
            else
            {
                RunSqliteCli(sql, sql, false);
            }
        }

        private void BeginOuter(TxState st, string beginSql)
        {
            if (_ado is not null)
            {
                EnterAdoGate();
                try
                {
                    if (_ado.State != ConnectionState.Open) _ado.Open();
                    if (st.Manual)
                    {
                        using var cmd = _ado.CreateCommand();
                        cmd.CommandText = beginSql;
                        cmd.ExecuteNonQuery();
                    }
                    else
                    {
                        st.AdoTx = _ado.BeginTransaction();
                    }
                }
                catch { _adoGate.Release(); throw; }
                st.HoldsGate = true;
            }
            else
            {
                EnsureWal();
                st.Cli = new SqliteSession(SqlitePsi(true));
                try { st.Cli.Run(beginSql, beginSql); }
                catch { st.Cli.Dispose(); throw; }
            }
            st.Depth = 1;
            _tx.Value = st;
        }

        private void CommitOuter(TxState st)
        {
            try
            {
                if (st.AdoTx is not null) st.AdoTx.Commit();
                else if (_ado is not null) RunInTxRaw("COMMIT;");
                else if (st.Cli is not null) st.Cli.Run("COMMIT;", "COMMIT;");
                else throw new InvalidOperationException("The transaction was aborted by an earlier error and was rolled back");
            }
            catch
            {
                EndOuter(st);
                throw;
            }
            var pending = st.Pending.ToList();
            var after = st.AfterCommit.ToList();
            EndOuter(st);
            foreach (var (ch, payload) in pending) LiveHub.Global.Notify(ch, payload);
            foreach (var action in after) action();
        }

        private void RollbackOuter(TxState st)
        {
            try
            {
                if (st.AdoTx is not null) st.AdoTx.Rollback();
                else if (_ado is not null) RunInTxRaw("ROLLBACK;");
                else st.Cli?.Run("ROLLBACK;", "ROLLBACK;");
            }
            catch { /* a sqlite3 process that died already rolled back */ }
            EndOuter(st);
        }

        private void RunInTxRaw(string sql)
        {
            using var cmd = _ado!.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private void EndOuter(TxState st)
        {
            st.Pending.Clear();
            st.AfterCommit.Clear();
            st.Depth = 0;
            try { st.AdoTx?.Dispose(); } catch { /* ignore */ }
            st.AdoTx = null;
            st.Cli?.Dispose();
            st.Cli = null;
            _tx.Value = null;
            if (st.HoldsGate) { st.HoldsGate = false; _adoGate.Release(); }
        }

        // A raw BEGIN / COMMIT / ROLLBACK passed to Execute(): opens or ends a transaction the framework tracks
        // like its own, so writes and live notifications inside it wait for COMMIT on every driver.
        private int ExecuteTxControl(string verb, string sql)
        {
            var st = _tx.Value;
            if (verb == "BEGIN")
            {
                if (st is { Depth: > 0 })
                    throw new InvalidOperationException("A transaction is already open on this connection (use Transaction() to nest)");
                BeginOuter(new TxState { Manual = true }, sql.TrimEnd().TrimEnd(';') + ";");
                return 0;
            }
            if (st is null || st.Depth == 0)
            {
                if (verb == "ROLLBACK") return 0;
                throw new InvalidOperationException($"{verb} without an open transaction");
            }
            if (!st.Manual)
                throw new InvalidOperationException($"Raw {verb} inside Transaction(): return or throw from the callback instead");
            if (verb == "ROLLBACK") RollbackOuter(st);
            else CommitOuter(st);
            return 0;
        }

        /// <summary>
        /// Sends a live notification, or holds it until the outermost COMMIT when a transaction is open in this
        /// flow (dropped on ROLLBACK), so no client hears about a write that never happened.
        /// </summary>
        /// <summary>
        /// Runs <paramref name="action"/> after the outermost COMMIT of the transaction open in this flow (dropped on
        /// ROLLBACK, or when the savepoint it was registered in rolls back), or at once when none is open. Use it
        /// for mail, queued jobs and cache keys that must only follow a write that happened.
        /// </summary>
        public void AfterCommit(Action action)
        {
            var st = _tx.Value;
            if (st is { Depth: > 0 }) st.AfterCommit.Add(action);
            else action();
        }

        public void Notify(string channel, object? payload)
        {
            var st = _tx.Value;
            if (st is { Depth: > 0 }) st.Pending.Add((channel, payload));
            else LiveHub.Global.Notify(channel, payload);
        }

        /// <summary>One sqlite3 -json process that holds a transaction open between statements.</summary>
        private sealed class SqliteSession : IDisposable
        {
            private readonly Process _proc;
            private readonly Task<string> _stderr;
            private readonly string _nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            private bool _dead;

            public SqliteSession(ProcessStartInfo psi)
            {
                psi.UseShellExecute = false;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                _proc = ChildProcess.Start(psi);
                _stderr = _proc.StandardError.ReadToEndAsync();
                _proc.StandardInput.WriteLine(".timeout 5000");
            }

            public string Run(string sql, string template)
            {
                if (_dead) throw new InvalidOperationException("The transaction was aborted by an earlier error and was rolled back");
                string marker = $"[{{\"__lyn_sync\":\"{_nonce}\"}}]";
                try
                {
                    _proc.StandardInput.WriteLine(sql);
                    // A statement without its ; (or ending in a -- comment) ends here, not inside the marker
                    _proc.StandardInput.WriteLine(";");
                    _proc.StandardInput.WriteLine($"SELECT '{_nonce}' AS __lyn_sync;");
                    _proc.StandardInput.Flush();
                }
                catch (IOException) { /* the process exited: reported below */ }

                var sb = new StringBuilder();
                var deadline = DateTime.UtcNow.AddSeconds(60);
                while (true)
                {
                    var lineTask = _proc.StandardOutput.ReadLineAsync();
                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !lineTask.Wait(left))
                    {
                        Fail();
                        throw new TimeoutException($"SQLite did not answer within 60s (SQL: {template})");
                    }
                    string? line = lineTask.Result;
                    if (line is null)
                    {
                        Fail();
                        string err = _stderr.Wait(5000) ? _stderr.Result : "";
                        throw new InvalidOperationException($"SQLite error: {RedactStderr(err)} (SQL: {template})");
                    }
                    if (line == marker) return sb.ToString();
                    sb.Append(line).Append('\n');
                }
            }

            private void Fail()
            {
                _dead = true;
                ChildProcess.Kill(_proc);
            }

            public void Dispose()
            {
                if (!_dead)
                {
                    try { _proc.StandardInput.Close(); } catch { /* ignore */ }
                    if (!_proc.WaitForExit(10_000)) ChildProcess.Kill(_proc);
                }
                _dead = true;
                _proc.Dispose();
            }
        }

        public Query Table(string name) => new(this, name);

        public bool HasTable(string tableName)
        {
            if (string.IsNullOrEmpty(tableName) || !IdentRe.IsMatch(tableName)) return false;
            if (Dialect != SqlDialect.Sqlite)
            {
                try { return QueryOne(CatalogSql("tables") + " AND table_name = ?;", new object?[] { tableName }) is not null; }
                catch { return false; }
            }
            try
            {
                var row = QueryOne("SELECT name FROM sqlite_master WHERE type='table' AND name = ?;", new object?[] { tableName });
                if (row is not null) return true;
            }
            catch { /* fallback below */ }
            try
            {
                QueryRows($"SELECT 1 FROM {Ident(tableName)} WHERE 1=0;");
                return true;
            }
            catch { return false; }
        }

        public List<string> Columns(string tableName)
        {
            if (!HasTable(tableName)) return new List<string>();
            try
            {
                var rows = Dialect == SqlDialect.Sqlite
                    ? QueryRows($"PRAGMA table_info({QuoteIdent(tableName)});")
                    : QueryRows(CatalogSql("columns") + " AND table_name = ? ORDER BY ordinal_position;", new object?[] { tableName });
                return rows.Select(r => r.TryGetValue("name", out var n) ? n?.ToString() ?? "" : "").Where(n => n.Length > 0).ToList();
            }
            catch { return new List<string>(); }
        }

        // information_schema, in the schema (Postgres) or database (MySQL) the connection uses
        private string CatalogSql(string what)
        {
            string scope = Dialect switch
            {
                SqlDialect.Postgres => "table_schema = current_schema()",
                SqlDialect.MySql => "table_schema = DATABASE()",
                _ => "table_schema = SCHEMA_NAME()",
            };
            return what == "columns"
                ? $"SELECT column_name AS name FROM information_schema.columns WHERE {scope}"
                : $"SELECT table_name AS name FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND {scope}";
        }

        public List<string> Tables()
        {
            try
            {
                var rows = Dialect == SqlDialect.Sqlite
                    ? QueryRows("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;")
                    : QueryRows(CatalogSql("tables") + " ORDER BY table_name;");
                return rows.Select(r => r.TryGetValue("name", out var n) ? n?.ToString() ?? "" : "").Where(n => n.Length > 0).ToList();
            }
            catch { return new List<string>(); }
        }
    }

    public sealed class Query
    {
        private readonly Conn _conn;
        private readonly string _table;
        private readonly List<string> _selects = new();
        private readonly List<string> _aliased = new(); // those of them with AS
        private readonly List<string> _joins = new();
        private readonly List<(string Conj, string Sql)> _wheres = new();
        private readonly List<object?> _binds = new();
        private readonly List<string> _orders = new();
        private int? _limit;
        private int? _offset;
        private bool _forUpdate;
        private object? _trackedId;

        private readonly List<string> _groups = new();
        private readonly List<string> _havings = new();
        private readonly List<object?> _havingBinds = new();

        private static readonly Regex AggregateRe = new(@"\A\s*(COUNT|SUM|AVG|MIN|MAX)\s*\(\s*(\*|[A-Za-z_][A-Za-z0-9_]*)\s*\)\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex AliasRe = new(@"\A(.+?)\s+AS\s+([A-Za-z_][A-Za-z0-9_]*)\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public Query(Conn conn, string table)
        {
            _conn = conn;
            _table = table;
            _conn.Ident(table);
        }

        /// <summary>
        /// Columns to read: "title", "*", "title AS t", or an aggregate such as "COUNT(*) AS n" or "SUM(total) AS sum"
        /// (COUNT, SUM, AVG, MIN, MAX of one column or *). Anything else is refused.
        /// </summary>
        public Query Select(params string[] cols)
        {
            foreach (string c in cols)
            {
                if (c == "*") { _selects.Add("*"); continue; }
                var alias = AliasRe.Match(c);
                string expr = alias.Success ? alias.Groups[1].Value.Trim() : c;
                string sql = AggregateRe.IsMatch(expr) ? Aggregate(expr) : _conn.Ident(expr);
                if (alias.Success) _aliased.Add(sql = $"{sql} AS {_conn.Ident(alias.Groups[2].Value)}");
                _selects.Add(sql);
            }
            return this;
        }

        private string Aggregate(string expr)
        {
            var m = AggregateRe.Match(expr);
            if (!m.Success) throw new ArgumentException("Expected COUNT/SUM/AVG/MIN/MAX of a column or *: " + expr);
            string arg = m.Groups[2].Value == "*" ? "*" : _conn.Ident(m.Groups[2].Value);
            return $"{m.Groups[1].Value.ToUpperInvariant()}({arg})";
        }

        public Query GroupBy(params string[] cols)
        {
            foreach (string c in cols) _groups.Add(_conn.Ident(c));
            return this;
        }

        /// <summary>A condition on a group: an aggregate ("COUNT(*)", "SUM(total)") or a selected alias, compared to a value.</summary>
        public Query Having(string aggregateOrAlias, string op, object? val)
        {
            string cleanOp = op.Trim().ToUpperInvariant();
            if (!AllowedOps.Contains(cleanOp) || cleanOp is "IN" or "NOT IN")
                throw new ArgumentException($"Unsupported SQL operator: {op}");
            string lhs = AggregateRe.IsMatch(aggregateOrAlias) ? Aggregate(aggregateOrAlias) : _conn.Ident(aggregateOrAlias);
            _havings.Add($"{lhs} {cleanOp} ?");
            _havingBinds.Add(val);
            return this;
        }

        public Query Join(string otherTable, string leftCol, string rightCol, string kind = "INNER")
        {
            string k = kind.ToUpperInvariant() is "INNER" or "LEFT" or "RIGHT" ? kind.ToUpperInvariant() : "INNER";
            _joins.Add($"{k} JOIN {_conn.Ident(otherTable)} ON {_conn.Ident(_table)}.{_conn.Ident(leftCol)} = {_conn.Ident(otherTable)}.{_conn.Ident(rightCol)}");
            return this;
        }

        public Query Where(string col, object? val) => Where(col, "=", val);

        public Query Where(string col, string op, object? val) => AddWhere("AND", col, op, val);

        public Query OrWhere(string col, object? val) => AddWhere("OR", col, "=", val);

        public Query OrWhere(string col, string op, object? val) => AddWhere("OR", col, op, val);

        public Query WhereIn(string col, IEnumerable<object?> values) => Where(col, "IN", values.ToList());

        public Query WhereNull(string col)
        {
            _wheres.Add(("AND", $"{_conn.Ident(col)} IS NULL"));
            return this;
        }

        public Query WhereNotNull(string col)
        {
            _wheres.Add(("AND", $"{_conn.Ident(col)} IS NOT NULL"));
            return this;
        }

        private Query AddWhere(string conj, string col, string op, object? val)
        {
            string cleanOp = op.Trim().ToUpperInvariant();
            if (!AllowedOps.Contains(cleanOp))
                throw new ArgumentException($"Unsupported SQL operator: {op}");
            string qCol = _conn.Ident(col);

            if (cleanOp is "IN" or "NOT IN")
            {
                var items = (val as System.Collections.IEnumerable)?.Cast<object?>().ToList() ?? new List<object?>();
                if (items.Count == 0)
                {
                    _wheres.Add((conj, cleanOp == "IN" ? "1=0" : "1=1"));
                    return this;
                }
                string placeholders = string.Join(", ", Enumerable.Repeat("?", items.Count));
                _wheres.Add((conj, $"{qCol} {cleanOp} ({placeholders})"));
                _binds.AddRange(items);
                return this;
            }

            if (col.Equals("id", StringComparison.OrdinalIgnoreCase) && cleanOp == "=" && val is not null)
                _trackedId = val;

            _wheres.Add((conj, $"{qCol} {cleanOp} ?"));
            _binds.Add(val);
            return this;
        }

        public Query OrderBy(string col, string dir = "ASC")
        {
            string d = dir.Trim().Equals("DESC", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";
            _orders.Add($"{_conn.Ident(col)} {d}");
            return this;
        }

        public Query Limit(int n) { _limit = Math.Max(0, n); return this; }
        public Query Offset(int n) { _offset = Math.Max(0, n); return this; }
        public Query LockForUpdate() { _forUpdate = true; return this; }

        private string BuildWhereSql()
        {
            if (_wheres.Count == 0) return "";
            var sb = new StringBuilder(" WHERE ");
            for (int i = 0; i < _wheres.Count; i++)
            {
                if (i > 0) sb.Append(' ').Append(_wheres[i].Conj).Append(' ');
                sb.Append(_wheres[i].Sql);
            }
            return sb.ToString();
        }

        private string FromSql() => $" FROM {_conn.Ident(_table)}{string.Concat(_joins.Select(j => " " + j))}{BuildWhereSql()}";

        private string GroupSql() =>
            (_groups.Count > 0 ? " GROUP BY " + string.Join(", ", _groups) : "") + (_havings.Count > 0 ? " HAVING " + string.Join(" AND ", _havings) : "");

        public List<Dictionary<string, object?>> Get()
        {
            LiveHub.TrackTable(_table);
            if (_trackedId is not null) LiveHub.TrackRow(_table, _trackedId);

            string cols = _selects.Count == 0 ? "*" : string.Join(", ", _selects);
            var sb = new StringBuilder($"SELECT {cols}{FromSql()}{GroupSql()}");
            if (_conn.Dialect == SqlDialect.SqlServer)
            {
                if (_orders.Count > 0 || _limit.HasValue || _offset.HasValue)
                    sb.Append(" ORDER BY ").Append(_orders.Count > 0 ? string.Join(", ", _orders) : "(SELECT NULL)");
                if (_limit.HasValue || _offset.HasValue) sb.Append(" OFFSET ").Append(_offset ?? 0).Append(" ROWS");
                if (_limit.HasValue) sb.Append(" FETCH NEXT ").Append(_limit.Value).Append(" ROWS ONLY");
            }
            else
            {
                if (_orders.Count > 0) sb.Append(" ORDER BY ").Append(string.Join(", ", _orders));
                if (_limit.HasValue) sb.Append(" LIMIT ").Append(_limit.Value);
                // MySQL takes OFFSET only after a LIMIT
                else if (_offset.HasValue && _conn.Dialect == SqlDialect.MySql) sb.Append(" LIMIT 18446744073709551615");
                if (_offset.HasValue) sb.Append(" OFFSET ").Append(_offset.Value);
            }
            if (_forUpdate && _conn.Dialect is SqlDialect.Postgres or SqlDialect.MySql) sb.Append(" FOR UPDATE");
            sb.Append(';');
            return _conn.QueryRows(sb.ToString(), _binds.Concat(_havingBinds).ToList());
        }

        // First and Paginate leave the query's own Limit and Offset as they were, for what it is used for next
        private List<Dictionary<string, object?>> GetPart(int limit, int? offset)
        {
            var (ownLimit, ownOffset) = (_limit, _offset);
            (_limit, _offset) = (limit, offset);
            try { return Get(); }
            finally { (_limit, _offset) = (ownLimit, ownOffset); }
        }

        public Dictionary<string, object?>? First()
        {
            var rows = GetPart(1, _offset);
            return rows.Count > 0 ? rows[0] : null;
        }

        public Dictionary<string, object?>? Find(object id) => Where("id", id).First();

        /// <summary>How many rows Get would give without Limit and Offset: after Join the joined rows, after GroupBy or Having the groups.</summary>
        public long Count()
        {
            LiveHub.TrackTable(_table);
            string sql = $"SELECT COUNT(*) AS cnt{FromSql()};";
            // One row per group; of the selected columns only those with a name of their own, which Having may use:
            // a derived table with two columns of the same name is an error on MySQL and SQL Server
            if (_groups.Count > 0 || _havings.Count > 0)
                sql = $"SELECT COUNT(*) AS cnt FROM (SELECT {string.Join(", ", _aliased.Prepend("1 AS lyn_row"))}{FromSql()}{GroupSql()}) AS lyn_groups;";
            var row = _conn.QueryOne(sql, _binds.Concat(_havingBinds).ToList());
            return row is not null && row.TryGetValue("cnt", out var c) && c is not null ? Convert.ToInt64(c) : 0;
        }

        public bool Exists() => Count() > 0;

        /// <summary>One column's values, in row order.</summary>
        public List<object?> Pluck(string col)
        {
            _selects.Clear();
            _aliased.Clear();
            _selects.Add(_conn.Ident(col));
            return Get().Select(r => r.Values.FirstOrDefault()).ToList();
        }

        /// <summary>Of the rows that Get would give without Limit and Offset, the joined ones too. After GroupBy or Having it throws, as Avg, Min and Max do.</summary>
        public object? Sum(string col) => Scalar("SUM", col);
        public object? Avg(string col) => Scalar("AVG", col);
        public object? Min(string col) => Scalar("MIN", col);
        public object? Max(string col) => Scalar("MAX", col);

        private object? Scalar(string fn, string col)
        {
            string? part = _groups.Count > 0 ? "GroupBy" : _havings.Count > 0 ? "Having" : null;
            if (part is not null)
                throw new InvalidOperationException($"{fn[..1]}{fn[1..].ToLowerInvariant()}() can't follow {part}(), which gives a value for each group: use Select(\"{fn}({col}) AS result\") and Get()");
            LiveHub.TrackTable(_table);
            string sql = $"SELECT {fn}({_conn.Ident(col)}) AS agg{FromSql()};";
            var row = _conn.QueryOne(sql, _binds);
            return row?.GetValueOrDefault("agg");
        }

        /// <summary>
        /// Inserts each row, or updates <paramref name="update"/> columns (default: every column not in
        /// <paramref name="uniqueBy"/>) of the row with the same <paramref name="uniqueBy"/> values, which need a
        /// unique index. ON CONFLICT on SQLite and PostgreSQL, ON DUPLICATE KEY UPDATE on MySQL.
        /// </summary>
        public int Upsert(IEnumerable<Dictionary<string, object?>> rows, string[] uniqueBy, string[]? update = null)
        {
            var list = rows.ToList();
            if (list.Count == 0) return 0;
            if (uniqueBy.Length == 0) throw new ArgumentException("Upsert needs the columns of a unique index (uniqueBy)");
            if (_conn.Dialect == SqlDialect.SqlServer) throw new NotSupportedException("Upsert on SQL Server: use MERGE through Execute()");
            var cols = list[0].Keys.ToList();
            if (list.Any(r => r.Count != cols.Count || cols.Any(c => !r.ContainsKey(c))))
                throw new ArgumentException("Every upserted row needs the same columns");
            var updateCols = (update ?? cols.Where(c => !uniqueBy.Contains(c, StringComparer.Ordinal)).ToArray()).ToList();
            string row = "(" + string.Join(", ", Enumerable.Repeat("?", cols.Count)) + ")";
            var sb = new StringBuilder($"INSERT INTO {_conn.Ident(_table)} ({string.Join(", ", cols.Select(_conn.Ident))}) VALUES ");
            sb.Append(string.Join(", ", Enumerable.Repeat(row, list.Count)));
            if (_conn.Dialect == SqlDialect.MySql)
            {
                // A no-op update keeps "insert or leave alone" when there is nothing to update
                var sets = updateCols.Count > 0 ? updateCols.Select(c => $"{_conn.Ident(c)} = VALUES({_conn.Ident(c)})")
                    : new[] { $"{_conn.Ident(uniqueBy[0])} = {_conn.Ident(uniqueBy[0])}" };
                sb.Append(" ON DUPLICATE KEY UPDATE ").Append(string.Join(", ", sets));
            }
            else
            {
                sb.Append(" ON CONFLICT (").Append(string.Join(", ", uniqueBy.Select(_conn.Ident))).Append(')');
                sb.Append(updateCols.Count == 0 ? " DO NOTHING"
                    : " DO UPDATE SET " + string.Join(", ", updateCols.Select(c => $"{_conn.Ident(c)} = excluded.{_conn.Ident(c)}")));
            }
            sb.Append(';');
            int n = _conn.Execute(sb.ToString(), list.SelectMany(r => cols.Select(c => r[c])).ToList());
            _conn.Notify("table:" + _table, new Dictionary<string, object?> { ["action"] = "upsert" });
            return n;
        }

        public Dictionary<string, object?> Paginate(int page = 1, int perPage = 15)
        {
            int p = Math.Max(1, page);
            int pp = Math.Max(1, perPage);
            long total = Count();
            var items = GetPart(pp, (p - 1) * pp);
            int lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pp));
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["items"] = items,
                ["total"] = total,
                ["page"] = p,
                ["perPage"] = pp,
                ["lastPage"] = lastPage
            };
        }

        public long Insert(Dictionary<string, object?> values)
        {
            if (values.Count == 0) throw new ArgumentException("Insert values cannot be empty");
            var cols = values.Keys.Select(_conn.Ident).ToList();
            var vals = values.Values.ToList();
            string placeholders = string.Join(", ", Enumerable.Repeat("?", vals.Count));
            string sql = $"INSERT INTO {_conn.Ident(_table)} ({string.Join(", ", cols)}) VALUES ({placeholders});";
            long id = _conn.InsertReturningId(sql, vals);
            _conn.Notify("table:" + _table, new Dictionary<string, object?> { ["action"] = "insert", ["id"] = id });
            return id;
        }

        /// <summary>Refuses what an UPDATE or DELETE would leave out of its SQL: it would change every row that the conditions match.</summary>
        private void OnlyWheres(string what)
        {
            string? part = _joins.Count > 0 ? "Join" : _groups.Count > 0 ? "GroupBy" : _havings.Count > 0 ? "Having"
                : _limit.HasValue ? "Limit" : _offset.HasValue ? "Offset" : null;
            if (part is not null)
                throw new InvalidOperationException($"{what}() can't follow {part}(), which it would ignore: read the ids of the rows first, then use WhereIn(\"id\", ids)");
        }

        /// <summary>Changes the rows that the conditions match and says how many. After Join, GroupBy, Having, Limit or Offset it throws.</summary>
        public int Update(Dictionary<string, object?> values)
        {
            OnlyWheres("Update");
            if (values.Count == 0) return 0;
            var sets = new List<string>();
            var allBinds = new List<object?>();
            foreach (var kv in values)
            {
                sets.Add($"{_conn.Ident(kv.Key)} = ?");
                allBinds.Add(kv.Value);
            }
            allBinds.AddRange(_binds);
            string sql = $"UPDATE {_conn.Ident(_table)} SET {string.Join(", ", sets)}{BuildWhereSql()};";
            int n = _conn.Execute(sql, allBinds);
            _conn.Notify("table:" + _table, new Dictionary<string, object?> { ["action"] = "update" });
            if (_trackedId is not null)
                _conn.Notify($"table:{_table}:{_trackedId}", new Dictionary<string, object?> { ["action"] = "update", ["id"] = _trackedId });
            return n;
        }

        /// <summary>Deletes the rows that the conditions match and says how many. After Join, GroupBy, Having, Limit or Offset it throws.</summary>
        public int Delete()
        {
            OnlyWheres("Delete");
            string sql = $"DELETE FROM {_conn.Ident(_table)}{BuildWhereSql()};";
            int n = _conn.Execute(sql, _binds);
            _conn.Notify("table:" + _table, new Dictionary<string, object?> { ["action"] = "delete" });
            if (_trackedId is not null)
                _conn.Notify($"table:{_table}:{_trackedId}", new Dictionary<string, object?> { ["action"] = "delete", ["id"] = _trackedId });
            return n;
        }
    }

    // --- Schema Builder ---

    public static class Schema
    {
        public sealed class TableBuilder
        {
            private readonly SqlDialect _d;
            internal List<string> Definitions { get; } = new();

            public TableBuilder() : this(SqlDialect.Sqlite) { }
            internal TableBuilder(SqlDialect dialect) => _d = dialect;

            private string Q(string name)
            {
                string q = QuoteIdent(name);
                return _d == SqlDialect.MySql ? "`" + q[1..^1] + "`" : q;
            }

            public TableBuilder Id(string name = "id")
            {
                Definitions.Add(Q(name) + _d switch
                {
                    SqlDialect.Postgres => " BIGSERIAL PRIMARY KEY",
                    SqlDialect.MySql => " BIGINT AUTO_INCREMENT PRIMARY KEY",
                    SqlDialect.SqlServer => " BIGINT IDENTITY(1,1) PRIMARY KEY",
                    _ => " INTEGER PRIMARY KEY AUTOINCREMENT",
                });
                return this;
            }
            public TableBuilder String(string name, int length = 255, bool nullable = false, string? defaultVal = null) =>
                AddCol(name, _d == SqlDialect.SqlServer ? $"NVARCHAR({length})" : $"VARCHAR({length})", nullable, defaultVal is null ? null : Conn.QuoteVal(defaultVal));
            public TableBuilder Text(string name, bool nullable = true) => AddCol(name, TextType, nullable, null);
            public TableBuilder Integer(string name, bool nullable = false, int? defaultVal = null) =>
                AddCol(name, _d == SqlDialect.Sqlite ? "INTEGER" : "INT", nullable, defaultVal?.ToString(CultureInfo.InvariantCulture));
            public TableBuilder BigInt(string name, bool nullable = false) => AddCol(name, "BIGINT", nullable, null);
            public TableBuilder Float(string name, bool nullable = false, double? defaultVal = null) =>
                AddCol(name, _d switch { SqlDialect.Postgres => "DOUBLE PRECISION", SqlDialect.MySql => "DOUBLE", SqlDialect.SqlServer => "FLOAT", _ => "REAL" },
                    nullable, defaultVal?.ToString(CultureInfo.InvariantCulture));
            public TableBuilder Boolean(string name, bool defaultVal = false) => _d switch
            {
                SqlDialect.Postgres => AddCol(name, "BOOLEAN", false, defaultVal ? "TRUE" : "FALSE"),
                SqlDialect.MySql => AddCol(name, "TINYINT(1)", false, defaultVal ? "1" : "0"),
                SqlDialect.SqlServer => AddCol(name, "BIT", false, defaultVal ? "1" : "0"),
                _ => AddCol(name, "INTEGER", false, defaultVal ? "1" : "0"),
            };
            public TableBuilder Timestamps()
            {
                Definitions.Add($"{Q("created_at")} {StampType}");
                Definitions.Add($"{Q("updated_at")} {StampType}");
                return this;
            }
            public TableBuilder SoftDeletes() { Definitions.Add($"{Q("deleted_at")} {StampType}"); return this; }
            public TableBuilder Unique(params string[] cols)
            {
                Definitions.Add($"UNIQUE({string.Join(", ", cols.Select(Q))})");
                return this;
            }

            private string TextType => _d == SqlDialect.SqlServer ? "NVARCHAR(MAX)" : "TEXT";
            // ISO-8601 text, as the rest of Lyn writes times; a VARCHAR where TEXT can't be indexed or defaulted
            private string StampType => _d == SqlDialect.Sqlite || _d == SqlDialect.Postgres ? "TEXT" : _d == SqlDialect.SqlServer ? "NVARCHAR(40)" : "VARCHAR(40)";

            private TableBuilder AddCol(string name, string sqlType, bool nullable, string? defSql)
            {
                string s = $"{Q(name)} {sqlType}";
                if (!nullable) s += " NOT NULL";
                if (defSql is not null) s += " DEFAULT " + defSql;
                Definitions.Add(s);
                return this;
            }

            internal string CreateSql(string tableName) => _d == SqlDialect.SqlServer
                ? $"IF OBJECT_ID(N'{QuoteIdent(tableName)[1..^1]}', N'U') IS NULL CREATE TABLE {Q(tableName)} ({string.Join(", ", Definitions)});"
                : $"CREATE TABLE IF NOT EXISTS {Q(tableName)} ({string.Join(", ", Definitions)});";
        }

        public static void Create(string tableName, Action<TableBuilder> define, string connName = "default") =>
            Create(Connection(connName), tableName, define);

        public static void Create(Conn conn, string tableName, Action<TableBuilder> define)
        {
            var tb = new TableBuilder(conn.Dialect);
            define(tb);
            conn.Execute(tb.CreateSql(tableName));
        }

        public static void DropIfExists(string tableName, string connName = "default") =>
            DropIfExists(Connection(connName), tableName);

        public static void DropIfExists(Conn conn, string tableName) =>
            conn.Execute(conn.Dialect == SqlDialect.SqlServer
                ? $"IF OBJECT_ID(N'{QuoteIdent(tableName)[1..^1]}', N'U') IS NOT NULL DROP TABLE {conn.Ident(tableName)};"
                : $"DROP TABLE IF EXISTS {conn.Ident(tableName)};");
    }

    // --- Migrator ---

    /// <summary>
    /// A migration in the app's database/migrations/ (lynfs make:migration writes one): `lynfs migrate` runs every class that
    /// implements it, in the order of their names (M20261218120000_create_notes).
    /// </summary>
    public interface IMigration
    {
        void Up(Conn db);
        void Down(Conn db);
    }

    public sealed class Migrator
    {
        public sealed record Migration(string Name, Action<Conn> Up, Action<Conn>? Down = null);

        private readonly Conn _conn;
        private readonly List<Migration> _migrations = new();

        public Migrator(Conn? conn = null) => _conn = conn ?? Connection();

        public Migrator Add(string name, Action<Conn> up, Action<Conn>? down = null)
        {
            _migrations.Add(new Migration(name, up, down));
            return this;
        }

        /// <summary>
        /// The app's migrations, by name: every module such as M20261218120000_create_notes with the functions up () and down (),
        /// and every class that implements IMigration.
        /// </summary>
        public Migrator AddFrom(LynProject project)
        {
            foreach (var type in project.CompiledTypes()
                .Where(t => typeof(IMigration).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) is not null || UpOf(t) is not null)
                .OrderBy(t => t.Name, StringComparer.Ordinal))
            {
                if (UpOf(type) is { } up)
                {
                    var down = type.GetMethod("down", Type.EmptyTypes);
                    Add(type.Name, _ => Call(up), down is null ? null : _ => Call(down));
                    continue;
                }
                var m = (IMigration)Activator.CreateInstance(type)!;
                Add(type.Name, m.Up, m.Down);
            }
            return this;
        }

        private static System.Reflection.MethodInfo? UpOf(Type t) =>
            t.IsAbstract && t.IsSealed && System.Text.RegularExpressions.Regex.IsMatch(t.Name, @"\AM\d{8,14}_") ? t.GetMethod("up", Type.EmptyTypes) : null;

        private static void Call(System.Reflection.MethodInfo m)
        {
            try { m.Invoke(null, null); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException); }
        }

        private void EnsureTable()
        {
            Schema.Create(_conn, "lyn_migrations", t => t.Id().String("name", 190).String("ran_at", 40).Integer("batch", nullable: true).Unique("name"));
            // Tables made before Lyn C# 0.9 have no batch: what they list is rolled back one at a time
            if (!HasBatches())
                _conn.Execute($"ALTER TABLE {Table} ADD {(_conn.Dialect == SqlDialect.SqlServer ? "" : "COLUMN ")}{_conn.Ident("batch")} INTEGER;");
        }

        private string Table => _conn.Ident("lyn_migrations");

        private bool HasBatches() => _conn.Columns("lyn_migrations").Contains("batch", StringComparer.OrdinalIgnoreCase);

        private sealed record Ran(string Name, string? At, int? Batch);

        /// <summary>What ran, oldest first. Creates nothing.</summary>
        private List<Ran> RanSoFar()
        {
            if (!_conn.TableIsThere("lyn_migrations")) return new List<Ran>();
            string batch = HasBatches() ? ", " + _conn.Ident("batch") : "";
            return _conn.QueryRows($"SELECT {_conn.Ident("name")}, {_conn.Ident("ran_at")}{batch} FROM {Table} ORDER BY {_conn.Ident("id")};")
                .Select(r => new Ran(Convert.ToString(r.GetValueOrDefault("name"), CultureInfo.InvariantCulture) ?? "",
                    Convert.ToString(r.GetValueOrDefault("ran_at"), CultureInfo.InvariantCulture),
                    r.GetValueOrDefault("batch") is { } b and not DBNull ? Convert.ToInt32(b, CultureInfo.InvariantCulture) : null))
                .Where(r => r.Name.Length > 0).Select(r => r with { Name = NowCalled(r.Name) }).ToList();
        }

        /// <summary>Before Lyn C# 0.9, lynfs migrate recorded M20260101_create_notes without its M.</summary>
        private string NowCalled(string recorded) =>
            _migrations.Any(m => m.Name == "M" + recorded) && _migrations.All(m => m.Name != recorded) ? "M" + recorded : recorded;

        private void RenameOldRecords()
        {
            foreach (string name in _conn.QueryRows($"SELECT {_conn.Ident("name")} FROM {Table};").Select(r => Convert.ToString(r.GetValueOrDefault("name"), CultureInfo.InvariantCulture) ?? ""))
                if (NowCalled(name) != name) _conn.Execute($"UPDATE {Table} SET {_conn.Ident("name")} = ? WHERE {_conn.Ident("name")} = ?;", new object?[] { NowCalled(name), name });
        }

        /// <summary>Which migration failed is the first thing to know when several are waiting.</summary>
        private static void Named(string name, Action work)
        {
            try { work(); }
            catch (Exception e) { throw new InvalidOperationException($"{name}: {e.Message}", e); }
        }

        public List<string> Applied() => RanSoFar().Select(r => r.Name).ToList();

        // Two runs at once (the command and Studio): the second one waits for the first at BEGIN and then finds it recorded
        private void InTransaction(Action work) => _conn.Transaction(_ => { work(); return true; }, immediate: _conn.Dialect == SqlDialect.Sqlite && !_conn.IsAdo);

        private bool IsRecorded(string name) =>
            _conn.QueryOne($"SELECT {_conn.Ident("name")} FROM {Table} WHERE {_conn.Ident("name")} = ?;", new object?[] { name }) is not null;

        /// <summary>
        /// Runs each migration that hasn't run, in the order they were added, each in a transaction with its own record:
        /// one that throws leaves nothing behind (except on MySQL, which commits at every CREATE or ALTER) and stops the rest.
        /// </summary>
        public List<string> Up()
        {
            EnsureTable();
            RenameOldRecords();
            var before = RanSoFar();
            var done = new HashSet<string>(before.Select(r => r.Name), StringComparer.Ordinal);
            int batch = (before.Max(r => r.Batch) ?? 0) + 1;
            var ran = new List<string>();
            foreach (var m in _migrations.Where(m => !done.Contains(m.Name)))
            {
                InTransaction(() =>
                {
                    if (IsRecorded(m.Name)) return;
                    Named(m.Name, () => m.Up(_conn));
                    _conn.Execute($"INSERT INTO {Table} ({_conn.Ident("name")}, {_conn.Ident("ran_at")}, {_conn.Ident("batch")}) VALUES (?, ?, ?);",
                        new object?[] { m.Name, DateTime.UtcNow.ToString("O"), batch });
                    ran.Add(m.Name);
                });
            }
            return ran;
        }

        /// <summary>Undoes the last <paramref name="steps"/> migrations, newest first. One whose class is gone is an error: nothing knows how to undo it.</summary>
        public List<string> Down(int steps = 1) => Undo(Applied().AsEnumerable().Reverse().Take(steps).ToList());

        private List<string> Undo(List<string> names)
        {
            var rolled = new List<string>();
            if (names.Count > 0) RenameOldRecords();
            foreach (string name in names)
            {
                var mig = _migrations.FirstOrDefault(m => m.Name == name)
                    ?? throw new InvalidOperationException($"Can't roll back {name}: no class in the migrations folder has this name");
                InTransaction(() =>
                {
                    if (!IsRecorded(name)) return; // rolled back by another one meanwhile
                    Named(name, () => mig.Down?.Invoke(_conn));
                    _conn.Execute($"DELETE FROM {Table} WHERE {_conn.Ident("name")} = ?;", new object?[] { name });
                    rolled.Add(name);
                });
            }
            return rolled;
        }

        /// <summary>Undoes the last batch: everything the last <see cref="Up"/> ran, newest first.</summary>
        public List<string> DownBatch()
        {
            var ran = RanSoFar();
            if (ran.Count == 0) return new List<string>();
            int? last = ran[^1].Batch;
            // The names, not their number: the second of two rollbacks at once must not go on with the batch before
            return Undo(ran.AsEnumerable().Reverse().TakeWhile((r, i) => last is null ? i == 0 : r.Batch == last).Select(r => r.Name).ToList());
        }

        /// <summary>Each migration of the app and each one that ran: migration, status ("ran" or "pending"), batch and ran_at. Creates nothing.</summary>
        public List<Dictionary<string, object?>> History()
        {
            var ran = RanSoFar().ToDictionary(r => r.Name, StringComparer.Ordinal);
            return _migrations.Select(m => m.Name).Union(ran.Keys, StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal)
                .Select(n => new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["migration"] = n,
                    ["status"] = ran.ContainsKey(n) ? "ran" : "pending",
                    ["batch"] = ran.GetValueOrDefault(n)?.Batch,
                    ["ran_at"] = ran.GetValueOrDefault(n)?.At
                }).ToList();
        }

        public List<Dictionary<string, object?>> Status()
        {
            var done = new HashSet<string>(Applied(), StringComparer.Ordinal);
            return _migrations.Select(m => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = m.Name,
                ["status"] = done.Contains(m.Name) ? "applied" : "pending"
            }).ToList();
        }
    }

    // --- ActiveRecord Model ORM (fail-closed mass assignment, hidden, casts, soft deletes, relations & eager loading) ---

    public sealed class Model
    {
        public sealed record RelationSpec(string Kind, Model Target, string ForeignKey, string LocalKey, string? PivotTable = null, string? RelatedKey = null);

        public string TableName { get; }
        public string PrimaryKey { get; set; } = "id";
        public string? LiveChannelName { get; private set; }
        public bool SoftDeletesEnabled { get; private set; }

        private HashSet<string>? _fillable;
        private HashSet<string>? _guarded;
        private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _casts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RelationSpec> _relations = new(StringComparer.Ordinal);
        private readonly string _connName;

        public Model(string tableName, string connName = "default")
        {
            TableName = tableName;
            _connName = connName;
        }

        // Column names compare trimmed and case-folded: SQLite treats IS_ADMIN and is_admin as one column
        public Model Fillable(params string[] cols) { _fillable = new HashSet<string>(cols.Select(NormalizeColumn), StringComparer.Ordinal); _guarded = null; return this; }
        public Model Guarded(params string[] cols) { _guarded = new HashSet<string>(cols.Select(NormalizeColumn), StringComparer.Ordinal); _fillable = null; return this; }
        private static string NormalizeColumn(string c) => (c ?? "").Trim().Trim('"', '`', '[', ']').ToLowerInvariant();
        public Model Hidden(params string[] cols) { foreach (var c in cols) _hidden.Add(c); return this; }
        public Model Cast(string col, string type) { _casts[col] = type.ToLowerInvariant(); return this; }
        public Model SoftDeletes(bool enabled = true) { SoftDeletesEnabled = enabled; return this; }
        public Model LiveChannel(string channel) { LiveChannelName = channel; return this; }

        public Model HasMany(string name, Model target, string foreignKey, string localKey = "id")
        {
            _relations[name] = new RelationSpec("hasMany", target, foreignKey, localKey);
            return this;
        }

        public Model HasOne(string name, Model target, string foreignKey, string localKey = "id")
        {
            _relations[name] = new RelationSpec("hasOne", target, foreignKey, localKey);
            return this;
        }

        public Model BelongsTo(string name, Model target, string foreignKey, string ownerKey = "id")
        {
            _relations[name] = new RelationSpec("belongsTo", target, foreignKey, ownerKey);
            return this;
        }

        private Query BaseQuery()
        {
            var q = Table(TableName, _connName);
            if (SoftDeletesEnabled) q.WhereNull("deleted_at");
            return q;
        }

        private Dictionary<string, object?> FilterMassAssignment(Dictionary<string, object?> input)
        {
            if (_fillable is null && _guarded is null)
                throw new InvalidOperationException($"Model '{TableName}' is closed for mass assignment; call .Fillable(...) or .Guarded(...) first.");
            var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in input)
            {
                string norm = NormalizeColumn(kv.Key);
                if (_fillable is not null && !_fillable.Contains(norm)) continue;
                if (_guarded is not null && _guarded.Contains(norm)) continue;
                outMap[kv.Key] = kv.Value;
            }
            return outMap;
        }

        private Dictionary<string, object?> HydrateRow(Dictionary<string, object?> row)
        {
            var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in row)
            {
                if (_hidden.Contains(kv.Key)) continue;
                object? val = kv.Value;
                if (val is not null && _casts.TryGetValue(kv.Key, out var cast))
                {
                    val = cast switch
                    {
                        "int" => Convert.ToInt32(val, CultureInfo.InvariantCulture),
                        "bool" => val is bool b ? b : Convert.ToInt64(val, CultureInfo.InvariantCulture) != 0,
                        "double" or "float" => Convert.ToDouble(val, CultureInfo.InvariantCulture),
                        "json" => val is string js ? LynJson.Parse(js) : val,
                        _ => val
                    };
                }
                outMap[kv.Key] = val;
            }
            return outMap;
        }

        public List<Dictionary<string, object?>> All(params string[] withRelations)
        {
            var rows = BaseQuery().Get().Select(HydrateRow).ToList();
            if (withRelations.Length > 0) EagerLoad(rows, withRelations);
            return rows;
        }

        public Dictionary<string, object?>? Find(object id, params string[] withRelations)
        {
            var row = BaseQuery().Where(PrimaryKey, id).First();
            if (row is null) return null;
            var hydrated = HydrateRow(row);
            if (withRelations.Length > 0) EagerLoad(new List<Dictionary<string, object?>> { hydrated }, withRelations);
            return hydrated;
        }

        public Dictionary<string, object?> FindOrFail(object id, params string[] withRelations) =>
            Find(id, withRelations) ?? throw new LynErrors.HttpError($"{TableName} #{id} not found", 404);

        public Dictionary<string, object?> Create(Dictionary<string, object?> data)
        {
            var filtered = FilterMassAssignment(data);
            long id = Table(TableName, _connName).Insert(filtered);
            if (!string.IsNullOrEmpty(LiveChannelName))
                Connection(_connName).Notify(LiveChannelName, new Dictionary<string, object?> { ["action"] = "create", ["id"] = id });
            return Find(id) ?? new Dictionary<string, object?>(filtered) { [PrimaryKey] = id };
        }

        public int Update(object id, Dictionary<string, object?> data)
        {
            var filtered = FilterMassAssignment(data);
            int n = BaseQuery().Where(PrimaryKey, id).Update(filtered);
            if (!string.IsNullOrEmpty(LiveChannelName))
                Connection(_connName).Notify(LiveChannelName, new Dictionary<string, object?> { ["action"] = "update", ["id"] = id });
            return n;
        }

        /// <summary>
        /// The columns of <paramref name="current"/> whose value differs from <paramref name="original"/> (a row Find
        /// or All returned, before you changed a copy). Loaded relations and the primary key don't count.
        /// </summary>
        public Dictionary<string, object?> Dirty(Dictionary<string, object?> original, Dictionary<string, object?> current)
        {
            var dirty = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (k, v) in current)
            {
                if (string.Equals(k, PrimaryKey, StringComparison.OrdinalIgnoreCase) || _relations.ContainsKey(k)) continue;
                if (!original.TryGetValue(k, out var before) || !SameValue(before, v)) dirty[k] = v;
            }
            return dirty;
        }

        /// <summary>Whether anything (or <paramref name="column"/>) changed between the two versions of a row.</summary>
        public bool IsDirty(Dictionary<string, object?> original, Dictionary<string, object?> current, string? column = null)
        {
            var dirty = Dirty(original, current);
            return column is null ? dirty.Count > 0 : dirty.ContainsKey(column);
        }

        /// <summary>
        /// Writes only the changed columns of a row read earlier (mass-assignment rules as Update): 0 and no query
        /// when nothing changed, so a save never overwrites columns someone else changed meanwhile.
        /// </summary>
        public int Save(Dictionary<string, object?> original, Dictionary<string, object?> current)
        {
            var dirty = Dirty(original, current);
            if (dirty.Count == 0) return 0;
            object id = original.GetValueOrDefault(PrimaryKey) ?? current.GetValueOrDefault(PrimaryKey)
                ?? throw new ArgumentException($"The row has no '{PrimaryKey}'", nameof(original));
            return Update(id, dirty);
        }

        private static bool SameValue(object? a, object? b)
        {
            if (a is null || b is null) return a is null && b is null;
            if (IsNumber(a) && IsNumber(b))
            {
                try { return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == Convert.ToDecimal(b, CultureInfo.InvariantCulture); }
                catch (OverflowException) { return Convert.ToDouble(a, CultureInfo.InvariantCulture).Equals(Convert.ToDouble(b, CultureInfo.InvariantCulture)); }
            }
            // SQLite gives a boolean column back as 0/1 unless the model casts it
            if (a is bool || b is bool)
                return (a is bool || a is long or int) && (b is bool || b is long or int)
                    && (a is bool ab ? ab : Convert.ToInt64(a, CultureInfo.InvariantCulture) != 0) == (b is bool bb ? bb : Convert.ToInt64(b, CultureInfo.InvariantCulture) != 0);
            if (a is byte[] ba && b is byte[] bb2) return ba.AsSpan().SequenceEqual(bb2);
            return string.Equals(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private static bool IsNumber(object v) => v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

        public int Delete(object id)
        {
            int n = SoftDeletesEnabled
                ? Table(TableName, _connName).Where(PrimaryKey, id).Update(new Dictionary<string, object?> { ["deleted_at"] = DateTime.UtcNow.ToString("O") })
                : Table(TableName, _connName).Where(PrimaryKey, id).Delete();
            if (!string.IsNullOrEmpty(LiveChannelName))
                Connection(_connName).Notify(LiveChannelName, new Dictionary<string, object?> { ["action"] = "delete", ["id"] = id });
            return n;
        }

        private void EagerLoad(List<Dictionary<string, object?>> parents, string[] relationNames)
        {
            if (parents.Count == 0) return;
            foreach (string relName in relationNames)
            {
                if (!_relations.TryGetValue(relName, out var spec)) continue;
                if (spec.Kind is "hasMany" or "hasOne")
                {
                    var ids = parents.Select(p => p.GetValueOrDefault(spec.LocalKey)).Where(v => v is not null).Distinct().ToList();
                    var children = ids.Count == 0
                        ? new List<Dictionary<string, object?>>()
                        : spec.Target.BaseQuery().WhereIn(spec.ForeignKey, ids).Get().Select(spec.Target.HydrateRow).ToList();
                    var grouped = children.GroupBy(c => Convert.ToString(c.GetValueOrDefault(spec.ForeignKey), CultureInfo.InvariantCulture) ?? "")
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
                    foreach (var parent in parents)
                    {
                        string key = Convert.ToString(parent.GetValueOrDefault(spec.LocalKey), CultureInfo.InvariantCulture) ?? "";
                        grouped.TryGetValue(key, out var list);
                        parent[relName] = spec.Kind == "hasOne" ? list?.FirstOrDefault() : (object)(list ?? new List<Dictionary<string, object?>>());
                    }
                }
                else if (spec.Kind == "belongsTo")
                {
                    var fks = parents.Select(p => p.GetValueOrDefault(spec.ForeignKey)).Where(v => v is not null).Distinct().ToList();
                    var targets = fks.Count == 0
                        ? new List<Dictionary<string, object?>>()
                        : spec.Target.BaseQuery().WhereIn(spec.LocalKey, fks).Get().Select(spec.Target.HydrateRow).ToList();
                    var byId = targets.ToDictionary(
                        t => Convert.ToString(t.GetValueOrDefault(spec.LocalKey), CultureInfo.InvariantCulture) ?? "",
                        t => t,
                        StringComparer.Ordinal);
                    foreach (var parent in parents)
                    {
                        string fk = Convert.ToString(parent.GetValueOrDefault(spec.ForeignKey), CultureInfo.InvariantCulture) ?? "";
                        parent[relName] = byId.TryGetValue(fk, out var t) ? t : null;
                    }
                }
            }
        }
    }
}
