using System.Text;

namespace LynServer.Studio;

/// <summary>
/// Tells which columns the placeholders of a statement belong to: those a value is stored in or compared with. The profiler hides
/// the values of sensitive ones. It reads the statement's words, not its grammar: a value belongs to every column of its
/// expression, on both sides of the = (<c>COALESCE(token, '') = ?</c>), and to all those of a comparison of several
/// (<c>(token, id) = (?, ?)</c>). Where it can't tell, it says so (<see cref="Unknown"/>), and the value is treated as one that could
/// be a secret. (It is lyn-php's reader, with lyn-php's tests.)
/// </summary>
internal sealed class SqlPlaceholders
{
    /// <summary>Stands for a column whose name the statement doesn't tell, as in INSERT INTO users VALUES (?, ?).</summary>
    public const string Unknown = "?";

    /// <summary>Longer statements aren't read (a request must not wait for its profile), nor are those with more brackets in one another.</summary>
    private const int Longest = 200_000, Deepest = 500;
    /// <summary>The longest [name] that is taken for one, and how many columns an expression may have: Unknown stands for the rest.</summary>
    private const int LongestName = 512, Most = 50;
    /// <summary>A longer text isn't looked at for the name of a secret.</summary>
    private const int LongestKey = 200;

    /// <summary>
    /// The columns of each of <paramref name="count"/> values. A statement that has another number of placeholders than values was
    /// misread, or is wrong: nothing is said about any then.
    /// </summary>
    public static List<List<string>> Columns(string sql, int count)
    {
        // Whether \' ends a text depends on the server (it doesn't in MySQL): where both can be, a value has the columns of either
        var one = Read(sql, false);
        if (one?.Count != count) one = null;
        var other = sql.Contains("\\'", StringComparison.Ordinal) ? Read(sql, true) : null;
        if (other?.Count != count) other = null;
        if (one is not null && other is not null) return one.Zip(other, (a, b) => ReferenceEquals(a, b) || a.SequenceEqual(b) ? a : a.Union(b).ToList()).ToList();
        return one ?? other ?? Enumerable.Range(0, count).Select(_ => new List<string> { Unknown }).ToList();
    }

    /// <summary>The columns of each placeholder; null for a statement that is too long, too deep or wrong, or has a text without an end.</summary>
    internal static List<List<string>>? Read(string sql, bool backslash)
    {
        if (sql.Length > Longest || Tokens(sql, backslash) is not { } tokens) return null;
        try { return new SqlPlaceholders(tokens).Read(); }
        catch (TooDeep) { return null; }
    }

    private sealed class TooDeep : Exception { }

    // --- Its words ---

    private enum Kind { Text, Quoted, Word, Placeholder, Rest }

    /// <summary>A word or a sign; Text of a name in quotes is without them, that of a text is "" for a long one.</summary>
    private readonly record struct Token(Kind Kind, string Text);

    private static bool StartsWord(char c) => c == '_' || char.IsAsciiLetter(c) || c >= 0x80;

    private static bool InTag(char c) => c == '_' || char.IsAsciiLetterOrDigit(c);

    private static bool InWord(char c) => StartsWord(c) || char.IsAsciiDigit(c) || c is '$' or '#';

    /// <summary>Splits a statement; null when a text has no end. <paramref name="backslash"/> says that \ takes the next character of a text along.</summary>
    private static List<Token>? Tokens(string sql, bool backslash)
    {
        var all = new List<Token>();
        int n = sql.Length;
        for (int at = 0, end; at < n; at = end)
        {
            char c = sql[at], next = at + 1 < n ? sql[at + 1] : '\0';
            end = at + 1;
            if (c is ' ' or >= '\t' and <= '\r') continue;
            if (c == '-' && next == '-') end = sql.IndexOf('\n', at) is >= 0 and var line ? line : n;
            else if (c == '/' && next == '*') end = sql.IndexOf("*/", at + 2, StringComparison.Ordinal) is >= 0 and var close ? close + 2 : n;
            else if (c == '\'')
            {
                if (Closing(sql, at, c, backslash) is not (>= 0 and var last)) return null;
                end = last + 1;
                all.Add(new(Kind.Text, end - at <= LongestKey ? sql[at..end] : ""));
            }
            else if (c is '"' or '`')
            {
                if (Closing(sql, at, c, false) is not (>= 0 and var quote)) return null;
                end = quote + 1;
                all.Add(new(Kind.Quoted, sql[(at + 1)..quote].Replace($"{c}{c}", c.ToString(), StringComparison.Ordinal)));
            }
            else if (c == '[' && NameEnd(sql, at) is > 0 and var name)
            {
                end = name + 1;
                all.Add(new(Kind.Quoted, sql[(at + 1)..name]));
            }
            else if (c == '$' && TagEnd(sql, at) is > 0 and var tag)
            {
                // PostgreSQL's $$ text $$ or $tag$ text $tag$
                int last = sql.IndexOf(sql[at..tag], tag, StringComparison.Ordinal);
                if (last < 0) return null;
                end = last + tag - at;
                all.Add(new(Kind.Text, end - at <= LongestKey ? sql[at..end] : ""));
            }
            else if (StartsWord(c))
            {
                while (end < n && InWord(sql[end])) end++;
                all.Add(new(Kind.Word, sql[at..end]));
            }
            else if (c == '?')
            {
                while (end < n && char.IsAsciiDigit(sql[end])) end++; // SQLite's ?2, whose value goes by its number
                all.Add(new(Kind.Placeholder, sql[at..end]));
            }
            else
            {
                if (char.IsAsciiDigit(c)) while (end < n && (InTag(sql[end]) || sql[end] == '.')) end++;
                else if (c == ':' && next == ':') end++;
                else if (c == ':') while (end < n && InTag(sql[end])) end++; // :name, whose value goes by its name
                all.Add(new(Kind.Rest, sql[at..end]));
            }
        }
        return all;
    }

    /// <summary>Where the quote at <paramref name="at"/> is closed, or -1.</summary>
    private static int Closing(string sql, int at, char quote, bool backslash)
    {
        for (int i = at + 1; i < sql.Length; i++)
        {
            if (backslash && sql[i] == '\\') i++;
            else if (sql[i] != quote) continue;
            else if (i + 1 < sql.Length && sql[i + 1] == quote) i++;
            else return i;
        }
        return -1;
    }

    private static readonly System.Buffers.SearchValues<char> NameEnds = System.Buffers.SearchValues.Create("]?:',");

    /// <summary>Where a name of SQL Server's, [name], ends; -1 for an index or a list.</summary>
    private static int NameEnd(string sql, int at)
    {
        int end = sql.AsSpan(at + 1, Math.Min(LongestName + 1, sql.Length - at - 1)).IndexOfAny(NameEnds);
        return end > 0 && sql[at + 1 + end] == ']' ? at + 1 + end : -1;
    }

    /// <summary>What comes after $$ or $tag$, or -1.</summary>
    private static int TagEnd(string sql, int at)
    {
        int i = at + 1;
        while (i < sql.Length && InTag(sql[i])) i++;
        return i < sql.Length && sql[i] == '$' && !(i > at + 1 && char.IsAsciiDigit(sql[at + 1])) ? i + 1 : -1;
    }

    // --- Which of them are columns ---

    /// <summary>What a word does that isn't a column. Any begins another expression anywhere; Query only as a part of a query, not in
    /// EXTRACT(YEAR FROM token); Tables as that, and what follows is where the rows come from.</summary>
    private enum Does { Nothing, Any, Query, Tables }

    private static readonly Dictionary<string, Does> Words = new[]
    {
        (Does.Any, "AND OR WHERE ON HAVING SELECT LIMIT OFFSET FETCH ORDER GROUP PARTITION RETURNING UNION INTERSECT EXCEPT MINUS UPDATE DELETE VALUES WHEN THEN ELSE"),
        (Does.Query, "SET WINDOW"),
        (Does.Tables, "FROM JOIN USING WITH"),
        (Does.Nothing, "LIKE ILIKE IN BETWEEN IS REGEXP RLIKE GLOB MATCH SIMILAR NOT NULL ALL ANY SOME DISTINCT AS TO BINARY TRUE FALSE DEFAULT ESCAPE COLLATE BY FOR ASC DESC ARRAY ROW RECURSIVE END")
    }.SelectMany(g => g.Item2.Split(' ').Select(w => (Word: w, g.Item1))).ToDictionary(w => w.Word, w => w.Item2, StringComparer.Ordinal);

    /// <summary>The words between INSERT and the table.</summary>
    private static readonly HashSet<string> BeforeTable = "OR REPLACE IGNORE ROLLBACK ABORT FAIL LOW_PRIORITY HIGH_PRIORITY DELAYED INTO".Split(' ').ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The columns of a row's values by their number; or, with <see cref="Later"/>, the place where these will be told.</summary>
    private sealed record Row(Dictionary<int, string> Names, int Later = -1)
    {
        public static readonly Row Unknown = new(new Dictionary<int, string>());

        public string Column(int item) => Later >= 0 ? $"\0{Later} {item}" : Names.GetValueOrDefault(item, SqlPlaceholders.Unknown);
    }

    /// <summary>
    /// An expression that holds a placeholder or a bracket. Names: its columns, and which bracket in it they are from (0: none, they are
    /// its own; -1: several). In: the expression its bracket is a part of, or -1. Bracket: that bracket's number. Sees: whether it takes
    /// over all that this one is about, or only the columns from other brackets.
    /// </summary>
    private sealed record Expression(OrderedDictionary<string, int> Names, int In, int Bracket, bool SeesAll);

    /// <summary>An expression put aside: the columns and placeholders it had, and its number.</summary>
    private sealed record Aside(OrderedDictionary<string, int> Names, List<int> Places, int At)
    {
        public static readonly Aside Empty = new(new(), new(), -1);
    }

    /// <summary>An open bracket (the statement itself is the first), and the expression in it that is read now.</summary>
    private sealed class Bracket(string opened, int number)
    {
        /// <summary>What opened it: "(", "[", "CASE", "VALUES", or "" for the statement.</summary>
        public readonly string Is = opened;
        public readonly int Number = number;
        /// <summary>The expression it is a part of, or -1.</summary>
        public int In = -1;
        /// <summary>The word before a query's tables (FROM, USING ...), when it is one of them; and for what is read now.</summary>
        public string? Source, Tables;
        /// <summary>Whether it is a query, whose commas end an expression.</summary>
        public bool Query;
        /// <summary>The columns whose values it stands for.</summary>
        public readonly OrderedDictionary<string, int> Given = new();
        /// <summary>The columns that the SELECT in it is stored in, and those of the row that is read now, with the number of the value that comes.</summary>
        public Row? Into, List;
        public int Item;
        /// <summary>The expression that the WHENs of CASE a WHEN ... are compared with; null for CASE WHEN.</summary>
        public Aside? Kept;

        public OrderedDictionary<string, int> Names = new();
        public List<int> Places = new();
        /// <summary>The number of this expression, if it has one, or -1.</summary>
        public int At = -1;
        /// <summary>Whether the next AND is BETWEEN's, whether the columns of this expression are among <see cref="Given"/>, and whether a SELECT can follow.</summary>
        public bool Between, Gives, Fresh;

        public Aside Put()
        {
            var aside = new Aside(Names, Places, At);
            (Names, Places, At) = (new(), new(), -1);
            return aside;
        }

        public void Take(Aside aside) => (Names, Places, At) = (aside.Names, aside.Places, aside.At);
    }

    private readonly List<Token> _tokens;
    /// <summary>The expression each placeholder is in.</summary>
    private readonly List<int> _places = new();
    private readonly List<Expression?> _expressions = new();
    /// <summary>The expressions that are alike: a statement may have 65,535 placeholders.</summary>
    private readonly Dictionary<string, int> _alike = new(StringComparer.Ordinal);
    private readonly List<Bracket> _open = new();
    private int _brackets;
    /// <summary>The number of each placeholder's value (from 1), the highest of them, and whether the statement says any itself.</summary>
    private readonly List<int> _numbers = new();
    private int _highest;
    private bool _numbered;
    /// <summary>Whether something is where it can't be: a bracket or a CASE without its beginning or its end, or a query's word in a CASE.</summary>
    private bool _broken;
    /// <summary>The columns that another name stands for: SELECT token AS t.</summary>
    private readonly Dictionary<string, OrderedDictionary<string, int>> _aliases = new(StringComparer.Ordinal);
    /// <summary>The columns that are told after the rows: (VALUES (?, ?)) AS source (id, token).</summary>
    private readonly List<Dictionary<int, string>> _later = new();

    private SqlPlaceholders(List<Token> tokens) => _tokens = tokens;

    private Bracket Top => _open[^1];

    /// <summary>Null when it isn't the statement it looked like.</summary>
    private List<List<string>>? Read()
    {
        Push("");
        for (int i = 0; i < _tokens.Count; i++) i = Next(i);
        if (_broken || _open.Count > 1 || _highest > Longest) return null;
        EndOfExpression();
        return Result();
    }

    /// <summary>Whether token <paramref name="i"/> is this word or sign (not in quotes).</summary>
    private bool Is(int i, string text) =>
        i >= 0 && i < _tokens.Count && _tokens[i].Kind is not (Kind.Quoted or Kind.Text) && _tokens[i].Text.Equals(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads token <paramref name="i"/> and returns the last one that was read with it.</summary>
    private int Next(int i)
    {
        var top = Top;
        var t = _tokens[i];
        switch (t.Kind)
        {
            case Kind.Placeholder:
                top.Places.Add(_places.Count);
                _places.Add(-1);
                int number = t.Text.Length == 1 ? _highest + 1 : int.TryParse(t.Text.AsSpan(1), out int said) && said is > 0 and <= Longest ? said : Longest + 1;
                _numbers.Add(number);
                _numbered |= t.Text.Length > 1;
                _highest = Math.Max(_highest, number);
                return i;
            case Kind.Quoted or Kind.Word: return Word(i, t.Text.ToUpperInvariant(), t.Kind == Kind.Quoted);
            case Kind.Text:
                // The key of a secret in JSON: data->>'token' = ?, json_set(data, '$.token', ?)
                if (Profiler.IsSensitiveKey(t.Text)) Add(top.Names, t.Text, 0);
                return i;
        }
        switch (t.Text)
        {
            case "(" or "[": Push(t.Text); break;
            case ")":
                _broken |= _open.Count == 1;
                Pop();
                break;
            case "]" when top.Is == "[": Pop(); break;
            case "," when top.Query:
                EndOfExpression();
                top.Item++;
                break;
            case ";":
                _broken |= _open.Count > 1;
                Clause("");
                top.Into = null;
                break;
            case "*" when new[] { ".", ",", "SELECT", "DISTINCT", "ALL" }.Any(before => Is(i - 1, before)):
                if (top.List is not null) top.List = Row.Unknown; // SELECT u.*, ?: how many columns come before it isn't known
                else if (_open.Count > 1) Add(top.Names, Unknown, 0); // (SELECT * FROM t) = ?
                break;
        }
        return i;
    }

    private int Word(int i, string word, bool quoted)
    {
        var top = Top;
        Does? does = !quoted && Words.TryGetValue(word, out var d) ? d : null;
        if (!quoted && word is "INSERT" or "REPLACE") return Insert(i);
        if (!quoted && word == "VALUES" && (Is(i + 1, "(") || Is(i + 1, "ROW"))) return Values(i);
        if (!quoted && word == "CASE")
        {
            Push("CASE");
            Top.Kept = Is(i + 1, "WHEN") ? null : Aside.Empty; // CASE a WHEN ...: what a is compared with is one expression with it
        }
        else if (!quoted && word == "END" && top.Is == "CASE") Pop();
        else if (does is null or Does.Nothing)
        {
            top.Between |= does is not null && word == "BETWEEN";
            // (a name before a bracket is a function's, one before a dot a table's, one after :: a type's)
            if (does is null && !Is(i + 1, "(") && !Is(i + 1, ".") && !Is(i - 1, "::"))
            {
                if (top.Query && top.Tables is null && top.Names.Count > 0 && Is(i - 1, "AS"))
                {
                    if (!_aliases.TryGetValue(word, out var stands)) _aliases[word] = stands = new();
                    foreach (string name in top.Names.Keys) Add(stands, name, 0);
                }
                // (TABLE t) = ? compares with columns that aren't said, as (SELECT * FROM t) does
                Add(top.Names, !quoted && word == "TABLE" && top.Fresh && _open.Count > 1 ? Unknown : _tokens[i].Text, 0);
                top.Fresh = false;
            }
            else if (does is null && Is(i + 1, "(") && Profiler.IsSensitiveKey(_tokens[i].Text)) Add(top.Names, _tokens[i].Text, 0); // set_password(?, ?)
        }
        else if (word == "AND" && top.Between) top.Between = false; // BETWEEN ? AND ?
        else if (top.Is == "CASE" && word is "WHEN" or "THEN" or "ELSE") When(word);
        else if (word is "AND" or "OR") EndOfExpression();
        else if (word == "WITH" && top.Fresh
            || (does == Does.Any || top.Query) && !(word is "FROM" or "ON" && Is(i - 1, "DISTINCT")) && (word != "WITH" || top.Names.Count == 0 && top.Places.Count == 0)) Clause(word);
        return i;
    }

    /// <summary>What begins with one of a query's words.</summary>
    private void Clause(string word)
    {
        EndOfExpression();
        var top = Top;
        _broken |= top.Is == "CASE";
        top.Query |= word is "SELECT" or "WITH" or "UPDATE" or "DELETE" or "VALUES";
        top.Gives = word is "SELECT" or "VALUES" || !top.Query;
        top.List = word == "SELECT" ? top.Into : null;
        top.Item = 0;
        top.Tables = Words.GetValueOrDefault(word) == Does.Tables ? word : null;
        top.Fresh = word is "UNION" or "INTERSECT" or "EXCEPT" or "MINUS";
    }

    /// <summary>CASE [a] WHEN ... THEN ... ELSE ...: its value is one after THEN or ELSE, the others are only looked at.</summary>
    private void When(string word)
    {
        var top = Top;
        if (word == "WHEN" && top.Kept is { } kept && kept != Aside.Empty)
        {
            EndOfExpression();
            top.Take(kept);
            top.Kept = Aside.Empty;
        }
        else if (word != "WHEN" && top.Kept is not null && !top.Gives) top.Kept = top.Put();
        else if (word != "WHEN" || top.Kept is null) EndOfExpression();
        top.Gives = word != "WHEN";
    }

    private static void Add(OrderedDictionary<string, int> names, string name, int bracket)
    {
        if (!names.ContainsKey(name) && names.Count >= Most) name = Unknown;
        names[name] = !names.TryGetValue(name, out int from) || from == bracket ? bracket : -1;
    }

    private void Push(string opened, Row? list = null)
    {
        if (_open.Count > Deepest) throw new TooDeep();
        var b = new Bracket(opened, ++_brackets) { List = list, Query = opened.Length == 0 || list is not null, Gives = opened is "(" or "[", Fresh = opened == "(" };
        if (_open.Count > 0)
        {
            var top = Top;
            if (top.At < 0)
            {
                top.At = _expressions.Count;
                _expressions.Add(null);
            }
            b.In = top.At;
            b.Source = top.Tables ?? (top.Query && list is null ? null : top.Source);
            b.Into = opened == "(" && top.Fresh ? top.Into : null;
        }
        _open.Add(b);
    }

    private void Pop()
    {
        if (_open.Count == 1) return;
        EndOfExpression();
        var closed = Top;
        if (closed.Kept is { } kept && kept != Aside.Empty)
        {
            closed.Take(kept);
            closed.Gives = false;
            EndOfExpression();
        }
        _open.RemoveAt(_open.Count - 1);
        foreach (string name in closed.Given.Keys) Add(Top.Names, name, closed.Number); // LOWER(token) = ?
        Top.Fresh = false;
    }

    private void EndOfExpression()
    {
        var top = Top;
        if (top.Gives) foreach (string name in top.Names.Keys) Add(top.Given, name, 0);
        if (top.Places.Count > 0 || top.At >= 0)
        {
            var names = top.Names;
            if (top.Tables is not null && top.At >= 0) names[Unknown] = 0; // FROM unnest(?, ?) AS new (id, t)
            // A value of a query that is one of the tables of another: where that puts it isn't followed. MERGE's USING calls its
            // values what the table does
            bool table = top.Source is not null && top.Query, value = table && (top.List is not null || top.Gives);
            if (value && (top.Source != "USING" || names.Count == 0 && top.List is null)) names = Before(Unknown, names);
            if (top.List is not null) names = Before(top.List.Column(top.Item), names);
            var e = new Expression(names, table && !value ? -1 : top.In, top.Given.Count == 0 && top.Is != "CASE" ? 0 : top.Number, !value);
            if (top.At >= 0) _expressions[top.At] = e;
            else
            {
                string key = new StringBuilder().Append(e.In).Append(' ').Append(e.Bracket).Append(' ').Append(e.SeesAll).Append('\0').AppendJoin('\0', names.Keys).ToString();
                if (!_alike.TryGetValue(key, out top.At))
                {
                    _alike[key] = top.At = _expressions.Count;
                    _expressions.Add(e);
                }
            }
            foreach (int place in top.Places) _places[place] = top.At;
        }
        top.Put();
        top.Between = top.Fresh = false;
    }

    private static OrderedDictionary<string, int> Before(string first, OrderedDictionary<string, int> names)
    {
        var all = new OrderedDictionary<string, int> { [first] = 0 };
        foreach (var (name, from) in names) all.TryAdd(name, from);
        return all;
    }

    private List<List<string>> Result()
    {
        var around = new List<OrderedDictionary<string, int>>();
        var columns = new List<List<string>>();
        var alike = new Dictionary<(int, int, bool), OrderedDictionary<string, int>>();
        foreach (var e in _expressions)
        {
            var outside = new OrderedDictionary<string, int>();
            if (e!.In >= 0) // (what a bracket is in has a lower number, so it is known by now)
            {
                var outer = _expressions[e.In]!.Names;
                var key = (e.In, outer.Values.Contains(e.Bracket) ? e.Bracket : 0, e.SeesAll);
                if (!alike.TryGetValue(key, out outside)) alike[key] = outside = Around(around[e.In], outer, key.Item2, e.SeesAll);
            }
            around.Add(outside);
            columns.Add(AlsoCalled(outside.Keys.Concat(e.Names.Keys).Select(Told)));
        }
        if (!_numbered) return _places.Select(place => columns[place]).ToList();
        // One for each number, which can stand in several places, or in none
        var numbered = new OrderedDictionary<string, int>?[_highest];
        for (int i = 0; i < _places.Count; i++)
            foreach (string name in columns[_places[i]]) (numbered[_numbers[i] - 1] ??= new())[name] = 0;
        var used = _numbers.ToHashSet();
        return numbered.Select((names, i) => names?.Keys.ToList() ?? (used.Contains(i + 1) ? new() : new List<string> { Unknown })).ToList();
    }

    /// <summary>The names, and those of the columns they stand for: SELECT token AS t ... WHERE t = ?</summary>
    private List<string> AlsoCalled(IEnumerable<string> names)
    {
        var all = new OrderedDictionary<string, int>();
        foreach (string name in names) all[name] = 0;
        if (_aliases.Count > 0)
            for (int i = 0; i < all.Count; i++)
                if (_aliases.TryGetValue(all.GetAt(i).Key.ToUpperInvariant(), out var stands))
                    foreach (string name in stands.Keys)
                    {
                        if (all.ContainsKey(name)) continue;
                        Add(all, name, 0);
                        if (all.Count >= Most && all.ContainsKey(Unknown)) return all.Keys.ToList(); // (any more would say the same)
                    }
        return all.Keys.ToList();
    }

    /// <summary>The columns that an expression has from those around it: without what they have from its own bracket. In
    /// (a = ? OR token = ?) the first value isn't the token.</summary>
    private static OrderedDictionary<string, int> Around(OrderedDictionary<string, int> around, OrderedDictionary<string, int> names, int bracket, bool all)
    {
        var found = new OrderedDictionary<string, int>(around);
        foreach (var (name, from) in names) if ((bracket == 0 || from != bracket) && (all || from != 0)) Add(found, name, 0);
        return found;
    }

    /// <summary>A column's name, also of one that came after the rows.</summary>
    private string Told(string name)
    {
        if (name.Length == 0 || name[0] != '\0') return name;
        int space = name.IndexOf(' ');
        return _later[int.Parse(name[1..space])].GetValueOrDefault(int.Parse(name[(space + 1)..]), Unknown);
    }

    /// <summary>INSERT [OR ...|IGNORE] INTO table [AS alias] [(columns)], then VALUES (...), (...), or SELECT ..., or SET column = ...</summary>
    private int Insert(int at)
    {
        int i = at + 1;
        Dictionary<int, string>? columns;
        // Either MERGE's INSERT (columns) VALUES (...), or the function INSERT(...) or REPLACE(...)
        if (Is(i, "(")) return Names(ref i, out columns) && Is(i, "VALUES") ? Rows(i + 1, new(columns)) : at;
        while (i < _tokens.Count && _tokens[i].Kind == Kind.Word && BeforeTable.Contains(_tokens[i].Text)) i++;
        for (i++; Is(i, "."); i += 2) { } // schema.table
        if (Is(i, "AS")) i += 2;
        var into = Names(ref i, out columns) ? new Row(columns) : Row.Unknown;
        var top = Top;
        top.Query = true;
        (top.Source, top.In) = (null, -1); // (WITH x AS (INSERT ...): the values are stored, whatever x is used for)
        // What may come first: OUTPUT (SQL Server), OVERRIDING ... VALUE (PostgreSQL)
        while (i < _tokens.Count && !Is(i, "VALUES") && !Is(i + 1, "(") && !Is(i, "SELECT") && !Is(i, "SET") && !Is(i, "WITH") && !Is(i, "(")) i++;
        if (Is(i, "VALUES") || Is(i, "VALUE")) return Rows(i + 1, into); // (MySQL has both)
        Clause("");
        top.Fresh = true;
        top.Into = into;
        return i - 1;
    }

    /// <summary>Rows of values from token <paramref name="i"/> on. Returns the last token.</summary>
    private int Rows(int i, Row columns)
    {
        Clause("VALUES");
        int depth = _open.Count;
        while (true)
        {
            if (Is(i, "ROW")) i++;
            if (!Is(i, "(")) return i - 1;
            Push("VALUES", columns);
            for (i++; i < _tokens.Count && !(Is(i, ")") && _open.Count == depth + 1); i++) i = Next(i);
            _broken |= i >= _tokens.Count;
            Pop();
            if (!Is(i + 1, ",")) return i;
            i += 2;
        }
    }

    /// <summary>VALUES that aren't an INSERT's: (VALUES (?, ?)) AS source (id, token), and MySQL's VALUES(column).</summary>
    private int Values(int i)
    {
        if (Is(i + 3, ")") && _tokens[i + 2].Kind != Kind.Placeholder) return i;
        if (Top.Into is { } into) return Rows(i + 1, into);
        int number = _later.Count;
        _later.Add(new());
        int end = Rows(i + 1, new(_later[number], number)), at = end + 1;
        if (!Is(at, ")")) return end;
        at += Is(at + 1, "AS") ? 3 : 2;
        if (!Names(ref at, out var names)) return end;
        _later[number] = names;
        Pop();
        return at - 1;
    }

    /// <summary>The names in the bracket at token <paramref name="i"/>, which moves behind it; false when there is no list of names.</summary>
    private bool Names(ref int i, out Dictionary<int, string> names)
    {
        names = new();
        if (!Is(i, "(")) return false;
        int at = i + 1;
        for (int item = 0; at < _tokens.Count && !Is(at, ")"); at++)
        {
            if (_tokens[at].Kind is Kind.Word or Kind.Quoted && names.TryAdd(item, _tokens[at].Text)) continue;
            if (!Is(at, ",")) return false;
            item++;
        }
        i = at + 1;
        return true;
    }
}
