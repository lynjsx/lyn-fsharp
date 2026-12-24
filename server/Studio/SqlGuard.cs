using System.Text.RegularExpressions;
using LynServer.Db;

namespace LynServer.Studio;

/// <summary>
/// Keeps Lyn Studio's SQL Runner read-only unless "Allow write queries" is on: one statement that starts as a read, with
/// no word or function that writes, locks or opens files. <see cref="LynDb.Conn.ReadOnlySelect"/> then runs it where a
/// write fails anyway.
///
/// Databases disagree about where comments and quotes end, and a write hides wherever this class and the server
/// disagree, so spellings that could be read two ways are refused instead of guessed.
/// </summary>
public static class SqlGuard
{
    private static readonly HashSet<string> Writes = Words("INSERT UPDATE DELETE MERGE UPSERT REPLACE CREATE DROP ALTER TRUNCATE RENAME ATTACH DETACH VACUUM REINDEX"
        + " ANALYZE ANALYSE GRANT REVOKE INTO COPY CALL EXEC EXECUTE DO LOCK UNLOCK SET RESET LOAD HANDLER PREPARE DEALLOCATE"
        + " LISTEN NOTIFY CHECKPOINT CLUSTER BEGIN COMMIT ROLLBACK SAVEPOINT RELEASE OUTFILE DUMPFILE UESCAPE SHUTDOWN KILL"
        + " DBCC BACKUP RESTORE DENY RECONFIGURE WAITFOR WRITETEXT UPDATETEXT BULK");

    private static readonly HashSet<string> Reads = Words("SELECT WITH VALUES EXPLAIN SHOW DESCRIBE DESC");

    /// <summary>Functions that read or write the server's files, change something, wait, or run SQL given as text.</summary>
    private static readonly Regex Functions = new(@"\A(?:LOAD_EXTENSION|LOAD_FILE|READFILE|WRITEFILE|EDIT|FTS3_TOKENIZER|LO_.*|LOWRITE|LOREAD|NEXTVAL|SETVAL|LASTVAL"
        + "|SET_CONFIG|SLEEP|BENCHMARK|XP_.*|SP_.*|OPENROWSET|OPENQUERY|OPENDATASOURCE|DBLINK.*|QUERY_TO_XML.*|CURSOR_TO_XML.*|TABLE_TO_XML.*"
        + "|SCHEMA_TO_XML.*|DATABASE_TO_XML.*|GET_LOCK|RELEASE_LOCK|RELEASE_ALL_LOCKS|MASTER_.*_WAIT|SOURCE_POS_WAIT|SYS_EXEC|SYS_EVAL"
        + "|PG_(?:READ_|LS_|FILE_|SLEEP|ADVISORY_|TRY_ADVISORY_|LOGICAL_|REPLICATION_|CREATE_|DROP_|COPY_|BACKUP_|START_BACKUP|STOP_BACKUP"
        + @"|STAT_RESET|STAT_FILE|WAL_REPLAY_|LOG_|TERMINATE_|CANCEL_|RELOAD_CONF|ROTATE_LOGFILE|SWITCH_WAL|PROMOTE|NOTIFY|EXPORT_SNAPSHOT).*)\z",
        RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>These take a table's or an index's name in parentheses; for the others, parentheses set the value.</summary>
    private static readonly HashSet<string> PragmasOfATable = Words("table_info table_xinfo index_list index_info index_xinfo foreign_key_list"
        + " foreign_key_check integrity_check quick_check");

    private static readonly HashSet<string> Pragmas = Words("database_list collation_list compile_options function_list module_list pragma_list"
        + " table_list user_version schema_version application_id page_count page_size freelist_count encoding"
        + " journal_mode foreign_keys data_version auto_vacuum cache_size synchronous busy_timeout query_only");

    private static readonly Regex Word = new(@"\G[A-Za-z0-9_\u0080-\uffff][A-Za-z0-9_$\u0080-\uffff]*", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DollarQuote = new(@"\G\$(?:[A-Za-z_\u0080-\uffff][A-Za-z0-9_\u0080-\uffff]*)?\$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex OddSpace = new(@"[\p{Z}\u0085]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private enum Kind { Word, Name, String, Mark }

    private sealed record Token(Kind Kind, string Text)
    {
        public bool Is(string mark) => Kind == Kind.Mark && Text == mark;
    }

    private sealed class Refused(string why) : Exception(why);

    private static HashSet<string> Words(string s) => new(s.Split(' '), StringComparer.Ordinal);

    /// <summary>Why <paramref name="sql"/> can't run as a read on this database, or null when it can.</summary>
    public static string? Problem(string sql, LynDb.SqlDialect dialect)
    {
        List<Token> tokens;
        try { tokens = Tokens(sql, dialect, new System.Text.StringBuilder()); }
        catch (Refused r) { return r.Message; }
        while (tokens.Count > 0 && tokens[^1].Is(";")) tokens.RemoveAt(tokens.Count - 1);
        if (tokens.Any(t => t.Is(";"))) return "only one statement at a time";
        string first = tokens.Count > 0 && tokens[0].Kind == Kind.Word ? tokens[0].Text.ToUpperInvariant() : "";
        if (first == "PRAGMA") return PragmaProblem(tokens.Skip(1).ToList());
        if (!Reads.Contains(first)) return "a read starts with SELECT, WITH, VALUES, EXPLAIN, SHOW, DESCRIBE or PRAGMA";
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            string upper = (t.Kind == Kind.Name ? t.Text[1..^1].Trim() : t.Text).ToUpperInvariant();
            bool called = i + 1 < tokens.Count && tokens[i + 1].Is("(");
            if (t.Kind == Kind.Word && i > 0 && (first != "SHOW" || upper == "INTO")) // SHOW CREATE TABLE is a read
            {
                // Servers read 1.0INTO as 1.0 INTO
                bool digit = char.IsAsciiDigit(upper[0]);
                for (int at = 0; at == 0 || (digit && at < upper.Length); at++)
                    if (Writes.Contains(upper[at..]) && !(upper == "REPLACE" && called)) return upper[at..] + " is not for reading"; // replace(a, b, c) reads
            }
            if (t.Kind is Kind.Word or Kind.Name && called && Functions.IsMatch(upper)) return upper + "() does more than read the database";
        }
        return null;
    }

    private static string? PragmaProblem(List<Token> tokens)
    {
        if (tokens.Count > 1 && tokens[1].Is(".")) tokens = tokens.Skip(2).ToList(); // main.
        string name = tokens.Count == 0 ? "" : tokens[0].Text.ToLowerInvariant();
        bool ofTables = PragmasOfATable.Contains(name);
        if (tokens.Count == 0 || tokens[0].Kind != Kind.Word || !(ofTables || Pragmas.Contains(name)))
            return $"PRAGMA {name} is not one of those that only read";
        var rest = tokens.Skip(1).ToList();
        bool ofTable = ofTables && rest.Count == 3 && rest[0].Is("(") && rest[1].Kind != Kind.Mark && rest[2].Is(")");
        return rest.Count == 0 || ofTable ? null : $"PRAGMA {name} would set a value";
    }

    /// <summary>
    /// The SQL as words, quoted names, strings and other marks, without comments; <see cref="Refused"/> when it can't be
    /// told for sure. <paramref name="plain"/> gets the same SQL with a space for each comment, line break or other space
    /// outside quotes.
    /// </summary>
    private static List<Token> Tokens(string sql, LynDb.SqlDialect dialect, System.Text.StringBuilder plain)
    {
        bool mysql = dialect == LynDb.SqlDialect.MySql, postgres = dialect == LynDb.SqlDialect.Postgres, sqlite = dialect == LynDb.SqlDialect.Sqlite;
        if (sql.Contains('\0')) throw new Refused("it contains a NUL byte");
        var tokens = new List<Token>();
        int n = sql.Length;
        for (int i = 0; i < n;)
        {
            char c = sql[i], next = i + 1 < n ? sql[i + 1] : '\0';
            if (" \t\n\r\f\v".Contains(c))
            {
                plain.Append(' ');
                i++;
            }
            else if (c == '-' && next == '-')
            {
                if (mysql && i + 2 < n && !" \t\r\n".Contains(sql[i + 2]))
                    throw new Refused("a -- comment needs a space after the dashes (MySQL reads --1 as arithmetic)");
                int end = sql.IndexOf('\n', i);
                string line = sql[i..(end < 0 ? n : end)];
                if (line.TrimEnd('\r').Contains('\r')) throw new Refused("a comment contains a carriage return");
                plain.Append(' ');
                i += line.Length;
            }
            else if (c == '/' && next == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                string comment = end < 0 ? "" : sql[(i + 2)..(end + 1)];
                if (end < 0 || comment.Contains("/*") || comment.StartsWith('!') || comment.StartsWith('+') || comment.StartsWith("M!", StringComparison.Ordinal))
                    throw new Refused("a comment is nested, not closed, or one that the server runs (/*! */)");
                plain.Append(' ');
                i = end + 2;
            }
            else if (c == '#' && mysql)
            {
                throw new Refused("it has a # comment; use -- instead");
            }
            else if (c == '$' && !mysql && !sqlite && DollarQuote.IsMatch(sql, i))
            {
                throw new Refused("it has a dollar-quoted string");
            }
            else if (c is '\'' or '"' || (c == '`' && !postgres) || (c == '[' && !postgres && !mysql))
            {
                char close = c == '[' ? ']' : c;
                int end = i;
                bool doubled;
                do
                {
                    end = sql.IndexOf(close, end + 1);
                    if (end < 0) throw new Refused("a quote is not closed");
                    doubled = end + 1 < n && sql[end + 1] == close && (close != ']' || !sqlite);
                    if (doubled) end++;
                } while (doubled);
                string text = sql[i..(end + 1)];
                if (!sqlite && c != '[' && text.Contains('\\')) throw new Refused("a backslash inside quotes can be read two ways");
                tokens.Add(new Token(c == '\'' ? Kind.String : Kind.Name, text));
                plain.Append(text);
                i = end + 1;
            }
            else if (Word.Match(sql, i) is { Success: true } m)
            {
                string word = m.Value;
                if (OddSpace.IsMatch(word)) throw new Refused("it has a space outside quotes that is not an ordinary one");
                if (postgres && char.IsAsciiDigit(word[0]) && word.Contains('$')) throw new Refused("it has a dollar-quoted string");
                tokens.Add(new Token(Kind.Word, word));
                plain.Append(word);
                i += word.Length;
            }
            else
            {
                tokens.Add(new Token(Kind.Mark, c.ToString()));
                plain.Append(c);
                i++;
            }
        }
        return tokens;
    }

    /// <summary>db/query's answer for SQL that <see cref="Problem"/> accepted: the first <paramref name="keep"/> rows and the count of all.</summary>
    public static (List<Dictionary<string, object?>> Rows, long Count) Select(LynDb.Conn db, string sql, int keep)
    {
        string one = sql;
        if (!db.IsAdo)
        {
            // The sqlite3 program reads lines: one with only "/" or "go" ends a statement as a semicolon does, so what
            // was checked as one statement could run as several. On a line of its own there is nothing left to end it.
            var plain = new System.Text.StringBuilder();
            Tokens(sql, db.Dialect, plain);
            one = plain.ToString();
        }
        // The text after the last semicolon would be another statement of its own
        one = one.Trim();
        while (one.EndsWith(';')) one = one[..^1].Trim();
        return db.ReadOnlySelect(one, keep);
    }
}
