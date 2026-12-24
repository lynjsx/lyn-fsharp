using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Db;

namespace LynServer.Ui;

/// <summary>
/// Writes a page that lists, searches, sorts, creates, edits and deletes the rows of a table: <c>lynfs make:crud</c> and
/// Studio's CRUD generator. The page is an ordinary .lynfs file with its server functions, to change as needed.
/// </summary>
public static class CrudScaffold
{
    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "string", "text", "int", "bigint", "float", "bool", "email" };
    private static readonly HashSet<string> KeptByTheTable = new(StringComparer.OrdinalIgnoreCase) { "id", "created_at", "updated_at", "deleted_at" };
    private const int PerPage = 15, VirtualRows = 500, RowHeight = 42, Window = 22;
    private static readonly object Writing = new();

    /// <summary>One input of the form and one column of the table.</summary>
    public sealed record Field(string Name, string Type, bool Required)
    {
        public string Type { get; } = Type switch { "integer" => "int", "number" => "float", "boolean" => "bool", _ => Types.Contains(Type) ? Type : "string" };
        public string Label => string.Join(' ', Name.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(Upper)) is { Length: > 0 } l ? l : Name;
        internal bool IsText => Type is "string" or "text" or "email";
    }

    /// <summary>What was written. <c>Migration</c> makes the table; null when the table is there, or a migration for it is.</summary>
    public sealed record Result(string Path, string? Migration, string Component, string Table, string Route, string Mode, List<Field> Fields);

    /// <summary>
    /// Reads <c>"title:string, price:float, notes:text:nullable"</c>. A field with an unknown type is a string; a name keeps
    /// only its letters, digits and _; <c>id</c> is the table's own.
    /// </summary>
    public static List<Field> ParseFields(string? spec)
    {
        var fields = new List<Field>();
        foreach (string part in (spec ?? "").Split(','))
        {
            string[] bits = part.Trim().Split(':');
            string name = Regex.Replace(bits[0], "[^A-Za-z0-9_]", "");
            if (name.Length == 0 || char.IsAsciiDigit(name[0]) || KeptByTheTable.Contains(name) || fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            fields.Add(new Field(name, bits.Length > 1 ? bits[1].Trim().ToLowerInvariant() : "string", bits.Length < 3 || !bits[2].Trim().Equals("nullable", StringComparison.OrdinalIgnoreCase)));
        }
        return fields;
    }

    /// <summary>
    /// Writes <c>&lt;pages&gt;/&lt;plural&gt;.lynfs</c> for the model <paramref name="name"/>: "Book" makes the page /books over the
    /// table "books". A table that the database has already is used under its own name: "news_item", or "NewsItem" for it.
    /// For a table that isn't there a migration is written too, to run with <c>lynfs migrate</c>.
    /// </summary>
    /// <param name="project">Checked to build with the page before it is written.</param>
    /// <param name="fields">Null or empty: the table's own columns when it exists, else name and status.</param>
    /// <param name="scrolling">One scrolling list of up to 500 rows instead of a paginated table.</param>
    /// <param name="auth">Only for signed-in visitors ([Auth] on the page and its server functions).</param>
    /// <param name="overwrite">Replaces a page that is there already.</param>
    public static Result Generate(LynProject project, string? name, List<Field>? fields = null, bool scrolling = false, bool auth = false, bool overwrite = false)
    {
        lock (Writing) return Write(project, (name ?? "").Trim(), fields, scrolling, auth, overwrite);
    }

    private static Result Write(LynProject project, string name, List<Field>? fields, bool scrolling, bool auth, bool overwrite)
    {
        var cfg = project.Config;
        string model = Regex.Replace(name[(name.LastIndexOf('.') + 1)..], "[^A-Za-z0-9_]", "");
        if (model.Length == 0 || !char.IsAsciiLetter(model[0])) throw new ArgumentException($"Invalid model name: '{name}'");
        string plural = Plural(Singular(Pascal(model))), table = Snake(plural), key = "number";
        if (ExistingTable(name, model, table, Snake(Singular(plural))) is { } existing) (table, key, plural) = (existing.Name, existing.Key, Pascal(existing.Name));
        else table = Snake(plural);
        string singular = Singular(plural);
        if (singular == plural) singular += "Row"; // a table "news": createNewsRow, next to listNews

        bool there = LynDb.HasConnection() && LynDb.HasTable(table);
        var keptOff = new List<(string Name, bool Needed)>();
        var used = fields is { Count: > 0 } ? fields : there ? ColumnsOf(table, keptOff) : new();
        if (used.Count == 0 && keptOff.Count > 0)
            throw new ArgumentException($"The columns of '{table}' hold secrets or rights by their names ({string.Join(", ", keptOff.Select(c => c.Name))}): name the ones the page shows with --fields");
        if (used.Count == 0) used = new() { new("name", "string", true), new("status", "string", false) };

        string page = table.ToLowerInvariant(), file = SourceFile.Target(Path.Combine(cfg.PagesDir() ?? Path.GetFullPath(cfg.UiDir), page), cfg.Extension), component = plural + "Page";
        string root = cfg.Root;
        bool isNew = !File.Exists(file);
        if (!overwrite && !isNew) throw new ArgumentException($"CRUD page already exists: {Path.GetRelativePath(root, file)} (use force to overwrite it)");
        string? migration = null;
        try
        {
            UiKit.Write(file, Render(singular, plural, table, key, component, used, keptOff, scrolling, auth, cfg.PagesDir() is null ? page : null), overwrite, project);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException($"Can't write {Path.GetRelativePath(root, file)}: {e.Message}", e); }
        if (!there && !HasMigration(cfg, table))
        {
            try { migration = WriteMigration(cfg, "create_" + page, table, used); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (isNew) File.Delete(file); // all or nothing: the next try finds no page in its way
                throw new InvalidOperationException($"Can't write a migration in {Path.GetRelativePath(root, cfg.MigrationsDir)}: {e.Message}", e);
            }
        }
        return new Result(file, migration, component, table, "/" + page, scrolling ? "VirtualList" : "Paginated DataTable", used);
    }

    /// <summary>Writes the migration that makes <paramref name="table"/> with these columns and returns its file.</summary>
    internal static string WriteMigration(LynConfig cfg, string name, string table, List<Field> fields)
    {
        var columns = new StringBuilder();
        foreach (var f in fields)
        {
            string nullable = f.Required ? "" : ", nullable = true";
            columns.Append("\n            .").Append(f.Type switch
            {
                "text" => $"Text(\"{f.Name}\", nullable = {(f.Required ? "false" : "true")})",
                "int" => $"Integer(\"{f.Name}\"{nullable})",
                "bigint" => $"BigInt(\"{f.Name}\"{nullable})",
                "float" => $"Float(\"{f.Name}\"{nullable})",
                "bool" => $"Boolean(\"{f.Name}\")",
                _ => $"String(\"{f.Name}\"{nullable})"
            });
        }
        return MigrationFile(cfg, name, $"\n    Schema.create \"{table}\" (fun t ->\n        t.Id(){columns}\n            .Timestamps())", $"Schema.drop \"{table}\"");
    }

    /// <summary>A new migration in the project's migrations folder, named after the time so that it runs last.</summary>
    internal static string MigrationFile(LynConfig cfg, string name, string up, string down)
    {
        // Later than every migration there, also than one made in the same second
        var at = DateTime.UtcNow;
        foreach (string f in LynConfig.FilesIn(cfg.MigrationsDir, "M*.fs"))
            if (Regex.Match(Path.GetFileName(f), @"\AM(\d{14})_") is { Success: true } m
                && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var last) && last.AddSeconds(1) > at)
                at = last.AddSeconds(1);
        string cls = $"M{at.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}_{name}";
        string file = Path.Combine(cfg.MigrationsDir, cls + ".fs");
        static string Body(string code) => code.StartsWith('\n') ? code : " " + code;
        UiKit.Write(file, $$"""
            /// Run with `lynfs migrate`, undone with `lynfs migrate:rollback`.
            module {{cls}}

            open Lyn

            let up () ={{Body(up)}}

            let down () ={{Body(down)}}

            """, false, null);
        return file;
    }

    /// <summary>Whether a migration of the app makes the table already: it hasn't run yet, or the table was dropped since.</summary>
    private static bool HasMigration(LynConfig cfg, string table)
    {
        var creates = new Regex(@"Schema\s*\.\s*create\s*\(?\s*""" + table + @"""|CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?\W{0,2}" + table + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return cfg.CodeFiles().Any(f => creates.IsMatch(File.ReadAllText(f)));
    }

    /// <summary>
    /// The first of <paramref name="names"/> the database has a table for, spelled as the table is, and what its ids are:
    /// number, uuid or text. Null when it has none of them.
    /// </summary>
    private static (string Name, string Key)? ExistingTable(params string[] names)
    {
        if (!LynDb.HasConnection()) return null;
        var db = LynDb.Connection();
        var tables = db.Tables();
        foreach (string name in names)
        {
            if (tables.FirstOrDefault(t => t.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } t) continue;
            if (!Regex.IsMatch(t, @"\A[A-Za-z][A-Za-z0-9_]*\z")) throw new ArgumentException($"The table '{t}' can't have a generated page: its name needs letters, digits and _ only");
            string type = db.ColumnDetails(t).FirstOrDefault(c => c.Name == "id")?.Type.ToLowerInvariant()
                ?? throw new ArgumentException($"The table '{t}' has no column id, which the generated page finds its rows by");
            return (t, type.Contains("uuid") || type.Contains("uniqueidentifier") ? "uuid" : Regex.IsMatch(type, "char|text|blob|binary") ? "text" : "number");
        }
        return null;
    }

    /// <summary>The columns a page of this table shows and asks for. <paramref name="keptOff"/> gets those it leaves out, and whether a new row needs them.</summary>
    private static List<Field> ColumnsOf(string table, List<(string Name, bool Needed)> keptOff)
    {
        var shown = new List<Field>();
        foreach (var c in LynDb.Connection().ColumnDetails(table))
        {
            if (c.PrimaryKey || KeptByTheTable.Contains(c.Name)) continue;
            bool needed = !c.Nullable && c.Default is null;
            if (IsKeptOff(c.Name)) keptOff.Add((Regex.Replace(c.Name, @"[^\w ]", "_"), needed));
            else if (Regex.IsMatch(c.Name, @"\A[A-Za-z_][A-Za-z0-9_]*\z")) shown.Add(new Field(c.Name, FieldType(c.Type), !c.Nullable)); // (asked for also when it has a default: an empty field would be a NULL)
        }
        return shown;
    }

    private static readonly Regex Rights = new(@"(?:\A|_)(?:salt|otp)(?:_|\z)|\Aroles?\z|\Ais_?(?:admin|staff|superuser)\z|\Aadmin\z|permissions?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether a page made from a table leaves this column out: by its name it holds a secret (a password's hash, a token: the
    /// names Studio masks), or it decides who may do what (role, is_admin), which a form for everybody mustn't change.
    /// </summary>
    private static bool IsKeptOff(string column) => Studio.Profiler.IsSensitiveKey(column) || Rights.IsMatch(column);

    private static string FieldType(string sqlType)
    {
        string t = sqlType.ToLowerInvariant();
        return t.Contains("bool") || t is "tinyint(1)" or "bit" ? "bool"
            : t.Contains("bigint") ? "bigint"
            : t.Contains("int") && !t.Contains("interval") && !t.Contains("point") ? "int"
            : Regex.IsMatch(t, "real|float|double|dec|numeric|money") ? "float" : "string";
    }

    internal static string Plural(string word)
    {
        string w = word.ToLowerInvariant();
        return w.EndsWith('y') && !Regex.IsMatch(w, "[aeiou]y$") ? word[..^1] + "ies" : w.EndsWith('s') ? word : w.EndsWith('x') ? word + "es" : word + "s";
    }

    internal static string Singular(string word)
    {
        string w = word.ToLowerInvariant();
        if (w.EndsWith("ies", StringComparison.Ordinal) && w.Length > 4 && !w.EndsWith("series", StringComparison.Ordinal)) return word[..^3] + "y";
        if (w.EndsWith("xes", StringComparison.Ordinal) || w.EndsWith("sses", StringComparison.Ordinal)) return word[..^2];
        return w.EndsWith('s') && !Regex.IsMatch(w, "(?:ss|us|is|news|series)$") && w.Length > 2 ? word[..^1] : word;
    }

    private static string Upper(string w) => char.ToUpperInvariant(w[0]) + w[1..];

    /// <summary>order_items as OrderItems.</summary>
    internal static string Pascal(string name) => string.Concat(name.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(Upper));

    internal static string Snake(string name) => Regex.Replace(name, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant();

    private static string Rule(Field f) => (f.Required ? "required" : "nullable") + f.Type switch
    {
        "int" or "bigint" => "|integer",
        "float" => "|numeric",
        "email" => "|email",
        "bool" => "|boolean",
        "string" => "|max:255",
        _ => ""
    };

    private static readonly HashSet<string> Words = new(("abstract and as assert base begin class const default delegate do done downcast downto elif else end exception extern false finally fixed for fun function global if in inherit inline interface internal lazy let match member module mutable namespace new not null of open or override private public rec return select sig static struct then to true try type upcast use val void when while with yield"
        + " atomic break checked component constraint constructor continue event external include mixin parallel process protected pure sealed tailcall trait virtual").Split(' '), StringComparer.Ordinal);

    /// <summary>A name as F# writes it: one of its own words stands in ``double backticks``.</summary>
    internal static string Word(string name) => Words.Contains(name) ? $"``{name}``" : name;

    /// <summary>The field's type in a record.</summary>
    internal static string TypeOf(Field f) => f.Type switch { "int" or "bigint" => "int64", "float" => "float", "bool" => "bool", _ => "string" } + (f.Required || f.Type == "bool" ? "" : " option");

    private static string Render(string singular, string plural, string table, string key, string component, List<Field> fields, List<(string Name, bool Needed)> keptOff, bool scrolling, bool auth, string? route)
    {
        // Text columns can be searched on every database; a LIKE on a number is an error on PostgreSQL
        string search = string.Concat(fields.Where(f => f.IsText).Select((f, i) => $".{(i == 0 ? "Where" : "OrWhere")}(\"{f.Name}\", \"LIKE\", like)"));
        string sortable = string.Join("; ", fields.Select(f => f.Name).Prepend("id").Select(n => $"\"{n}\""));
        string note = keptOff.Count == 0 ? "" : $"    // Left out, as they hold secrets or rights: {string.Join(", ", keptOff.Select(c => c.Name + (c.Needed ? " (can't be empty)" : "")))}.\n"
            + (keptOff.Any(c => c.Needed) ? "    // A new row needs a value for what can't be empty: add it to the record below.\n" : "");
        // What the form holds is text; the database gets the column's own kind of value
        string Value(Field f)
        {
            string at = "form." + Word(f.Name);
            string of = f.Type switch { "int" or "bigint" => "int64", "float" => "float", _ => "" };
            return f.Type == "bool" ? at : f.Required ? (of == "" ? $"{at}.Trim()" : $"{of} ({at}.Trim())") : $"given {at}" + (of == "" ? "" : $" |> Option.map {of}");
        }
        string Typed(Field f) => f.Type == "bool" ? $"row.{Word(f.Name)}" : f.Required ? (f.IsText ? $"row.{Word(f.Name)}" : $"string row.{Word(f.Name)}")
            : f.IsText ? $"row.{Word(f.Name)} |> Option.defaultValue \"\"" : $"(match row.{Word(f.Name)} with Some n -> string n | None -> \"\")";
        string Shown(Field f) => f.Type == "bool" ? $"{{if row.{Word(f.Name)} then \"Yes\" else \"No\"}}" : $"{{row.{Word(f.Name)}}}";
        string Lines(IEnumerable<string> of, int indent) => string.Join("\n" + new string(' ', indent), of);
        string Head(string by, string label) => $"<th style=\"padding:10px 14px;text-align:left;cursor:pointer;color:#475569\" onClick={{fun _ -> sort \"{by}\"}}>{label}{{arrow \"{by}\"}}</th>";
        string Input(Field f) => f.Type == "bool"
            ? $"<label style=\"display:flex;align-items:center;gap:6px;font-size:13px;color:#334155\"><input type=\"checkbox\" name=\"{f.Name}\" checked={{form.{Word(f.Name)}}} onChange={{fun e -> form <- {{ form with {Word(f.Name)} = e.``checked`` }}}} />{f.Label}</label>"
            : $"<label style=\"display:flex;flex-direction:column;gap:4px;font-size:12px;color:#334155\"><span>{f.Label}</span><input name=\"{f.Name}\" value={{form.{Word(f.Name)}}} onInput={{fun e -> form <- {{ form with {Word(f.Name)} = e.value }}}} style=\"padding:6px 8px;border:1px solid #cbd5e1;border-radius:6px;font:13px inherit;background:#fff\" /></label>";
        string guard = auth ? "[<Auth>]" : "[<Public>]", idType = key == "number" ? "int64" : "string";
        string row = singular.EndsWith("Row", StringComparison.Ordinal) ? singular : singular + "Row";
        string insert = "Db.insertRow (\"" + table + "\", " + (key == "number" ? "columns form" : key == "uuid" ? "{| columns form with id = Guid.NewGuid() |}" : "{| columns form with id = string (Guid.NewGuid()) |}") + ")";

        return (Page + (scrolling ? VirtualBody : TableBody) + Tail)
            .Replace("@EDIT_AND_DELETE@", EditAndDelete)
            .Replace("@FIELDS@", Lines(fields.Select(f => $"{Word(f.Name)}: {TypeOf(f)}"), 6))
            .Replace("@TEXTS@", Lines(fields.Select(f => $"{Word(f.Name)}: {(f.Type == "bool" ? "bool" : "string")}"), 6))
            .Replace("@EMPTY@", string.Join("; ", fields.Select(f => $"{Word(f.Name)} = {(f.Type == "bool" ? "false" : "\"\"")}")))
            .Replace("@AS_FORM@", string.Join("; ", fields.Select(f => $"{Word(f.Name)} = {Typed(f)}")))
            .Replace("@RULES@", string.Join("\n               ", fields.Where(f => f.Type != "bool").Select(f => $"\"{f.Name}\", form.{Word(f.Name)}, \"{Rule(f)}\"").DefaultIfEmpty("")))
            .Replace("@VALUES@", Lines(fields.Select(f => $"{Word(f.Name)} = {Value(f)}"), 7))
            .Replace("@GIVEN@", fields.Any(f => !f.Required && f.Type != "bool") ? "/// Nothing for a field that was left empty.\nlet private given (text: string) = if text.Trim() = \"\" then None else Some(text.Trim())\n\n" : "")
            .Replace("@MATCHING@", search.Length == 0 ? "let matching (rows: DbQuery) = rows"
                : "let like = \"%\" + search.Trim() + \"%\"\n    let matching (rows: DbQuery) = if search.Trim() = \"\" then rows else rows" + search)
            .Replace("@INSERT@", key == "number" ? $"if {insert} = 0L then fail 422 \"The database didn't take this row\"" : insert + " |> ignore")
            .Replace("@LEFT_OUT@", note).Replace("@SORTABLE@", sortable).Replace("@COLUMN_NAMES@", sortable.Replace("; ", ", "))
            .Replace("@KEY_OF@", key == "uuid" ? "(match Guid.TryParse id with | true, g -> box g | _ -> box Guid.Empty)" : "box id")
            .Replace("@ID@", idType).Replace("@NO_ID@", key == "number" ? "0L" : "\"\"")
            .Replace("@TOP@", scrolling ? "    let top = state 0\n" : "")
            .Replace("@OPEN@", key == "number" ? "" : "open System\n\n")
            .Replace("@GUARD@", guard).Replace("@PAGE_GUARD@", auth ? "[<Auth>]\n" : "").Replace("@ROUTE@", route is null ? "" : $"[<Page \"/{route}\">]\n")
            .Replace("@HEADS@", Lines(fields.Select(f => Head(f.Name, f.Label)).Prepend(Head("id", "ID")), 24))
            .Replace("@CELLS@", Lines(fields.Select(f => $"<td style=\"padding:10px 14px\">{Shown(f)}</td>"), 28))
            .Replace("@TITLES@", Lines(fields.Select(f => $"<div style=\"flex:1\">{f.Label}</div>"), 16))
            .Replace("@BOXES@", Lines(fields.Select(f => $"<div style=\"flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap\">{Shown(f)}</div>"), 28))
            .Replace("@INPUTS@", Lines(fields.Select(Input), 24))
            .Replace("@PER_PAGE@", (scrolling ? VirtualRows : PerPage).ToString(CultureInfo.InvariantCulture))
            .Replace("@ROWS@", RowHeight.ToString(CultureInfo.InvariantCulture)).Replace("@WINDOW@", Window.ToString(CultureInfo.InvariantCulture))
            .Replace("@SPAN@", (fields.Count + 2).ToString(CultureInfo.InvariantCulture))
            .Replace("@PAGE@", component).Replace("@TABLE@", table).Replace("@PLURAL@", plural).Replace("@ROW@", row).Replace("@SINGULAR@", singular);
    }

    private const string Page = """
        @OPEN@/// A row of @TABLE@, as the page shows it.
        type @ROW@ =
            { id: @ID@
              @FIELDS@ }

        /// What the form holds, as it was typed.
        type @SINGULAR@Form =
            { @TEXTS@ }

        type @PLURAL@Found = { items: @ROW@ list; total: int; page: int; lastPage: int }

        @GIVEN@/// Checks what was typed, and makes the columns of it.
        let private columns (form: @SINGULAR@Form) =
            validate [ @RULES@ ]
        @LEFT_OUT@    {| @VALUES@ |}

        let private key (id: @ID@) : obj = @KEY_OF@

        /// One page of @TABLE@: the rows that contain the search text, sorted by one of the columns.
        [<Rpc>]
        @GUARD@
        let list@PLURAL@ (search: string) (sortBy: string) (descending: bool) (page: int) : @PLURAL@Found =
            let by = if List.contains sortBy [ @SORTABLE@ ] then sortBy else "id"
            @MATCHING@
            let total = int ((matching (Db.table "@TABLE@")).Count())
            let lastPage = max 1 ((total + @PER_PAGE@ - 1) / @PER_PAGE@)
            let at = page |> max 1 |> min lastPage
            let rows = (matching (Db.table "@TABLE@")).Select(@COLUMN_NAMES@).OrderBy(by, (if descending then "DESC" else "ASC"))
            { items = Db.read<@ROW@> (rows.Limit(@PER_PAGE@).Offset((at - 1) * @PER_PAGE@).Get()); total = total; page = at; lastPage = lastPage }

        [<Rpc>]
        @GUARD@
        [<RateLimit(60, 60)>]
        let create@SINGULAR@ (form: @SINGULAR@Form) : unit =
            @INSERT@

        [<Rpc>]
        @GUARD@
        [<RateLimit(60, 60)>]
        let update@SINGULAR@ (id: @ID@) (form: @SINGULAR@Form) : unit =
            if not ((Db.table "@TABLE@").Where("id", key id).Exists()) then fail 404 "This row is gone"
            Db.updateRow ("@TABLE@", key id, columns form) |> ignore

        [<Rpc>]
        @GUARD@
        [<RateLimit(60, 60)>]
        let delete@SINGULAR@ (id: @ID@) : unit =
            if Db.deleteRow ("@TABLE@", key id) = 0 then fail 404 "This row is gone, or the database keeps it"

        @ROUTE@@PAGE_GUARD@let @PAGE@ () =
            let empty: @SINGULAR@Form = { @EMPTY@ }
            let first = list@PLURAL@ "" "id" true 1
            let found = state first
            let search = state ""
            let sortBy = state "id"
            let descending = state true
            let form = state empty
            let editing = state @NO_ID@
            let opened = state false
            let error = state ""
        @TOP@    Page.title "@PLURAL@"

            let reload page = found <- list@PLURAL@ search sortBy descending page

            let sort column =
                descending <- sortBy = column && not descending
                sortBy <- column
                reload 1

            let edit (row: @ROW@) =
                form <- { @AS_FORM@ }
                editing <- row.id
                error <- ""
                opened <- true

            let add () =
                form <- empty
                editing <- @NO_ID@
                error <- ""
                opened <- true

            let save () =
                try
                    if editing = @NO_ID@ then create@SINGULAR@ form else update@SINGULAR@ editing form
                    opened <- false
                    error <- ""
                    reload found.page
                with e -> error <- e.Message

            let remove (row: @ROW@) =
                try
                    delete@SINGULAR@ row.id
                    error <- ""
                with e -> error <- e.Message
                reload found.page

            let arrow column = if sortBy <> column then "" elif descending then " ▼" else " ▲"

            <main style="max-width:1040px;margin:32px auto;padding:0 16px;font:14px/1.5 ui-sans-serif,system-ui,sans-serif">
                <section style="border:1px solid #e2e8f0;border-radius:10px;overflow:hidden;background:#fff;color:#0f172a">
                    <div style="display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap;padding:14px 16px;border-bottom:1px solid #e2e8f0;background:#f8fafc">
                        <h1>@PLURAL@</h1>
                        <div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap">
                            <input
                                type="search"
                                value={search}
                                placeholder="Search @PLURAL@..."
                                onInput={fun e ->
                                    search <- e.value
                                    reload 1}
                                style="padding:6px 10px;border:1px solid #cbd5e1;border-radius:6px;font:13px inherit;min-width:200px"
                            />
                            <button class="new" onClick={fun _ -> add ()} style="padding:7px 13px;border:none;border-radius:6px;background:#512bd4;color:#fff;font-weight:600;cursor:pointer">+ New @SINGULAR@</button>
                        </div>
                    </div>

                    {if opened then
                        <form onSubmit={fun _ -> save ()} style="padding:14px 16px;border-bottom:1px solid #e2e8f0;background:#f5f3ff">
                            <strong>{if editing = @NO_ID@ then "New @SINGULAR@" else $"Edit @SINGULAR@ #{editing}"}</strong>
                            <div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:10px;margin:10px 0 12px">
                                @INPUTS@
                            </div>
                            <button style="padding:7px 14px;border:none;border-radius:6px;background:#512bd4;color:#fff;font-weight:600;cursor:pointer">Save</button>
                            {" "}<button type="button" onClick={fun _ -> opened <- false} style="padding:7px 12px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;cursor:pointer">Cancel</button>
                        </form>}
                    {if error <> "" then <p role="alert" style="color:#b91c1c;margin:10px 16px;font-size:13px">{error}</p>}

        """;

    private const string EditAndDelete = """
        <button onClick={fun _ -> edit row} style="padding:4px 9px;border:1px solid #cbd5e1;border-radius:5px;background:#fff;cursor:pointer;margin-right:6px">Edit</button>
                                            <button onClick={fun _ -> remove row} style="padding:4px 9px;border:1px solid #fecdd3;border-radius:5px;background:#fff1f2;color:#be123c;cursor:pointer">Delete</button>
        """;

    private const string TableBody = """
                    <div style="overflow-x:auto">
                        <table style="width:100%;border-collapse:collapse;font-size:13px">
                            <thead>
                                <tr style="background:#f8fafc;border-bottom:1px solid #e2e8f0">
                                    @HEADS@
                                    <th style="padding:10px 14px;text-align:right;color:#475569">Actions</th>
                                </tr>
                            </thead>
                            <tbody>
                                {for row in found.items ->
                                    <tr key={row.id} style="border-bottom:1px solid #f1f5f9">
                                        <td style="padding:10px 14px;color:#64748b">#{row.id}</td>
                                        @CELLS@
                                        <td style="padding:10px 14px;text-align:right;white-space:nowrap">
                                            @EDIT_AND_DELETE@
                                        </td>
                                    </tr>}
                                {if found.items.IsEmpty then <tr><td colspan="@SPAN@" style="padding:24px;text-align:center;color:#64748b">No @PLURAL@ found.</td></tr>}
                            </tbody>
                        </table>
                    </div>

                    <div style="display:flex;align-items:center;justify-content:space-between;padding:10px 16px;border-top:1px solid #e2e8f0;background:#f8fafc;font-size:13px">
                        <span style="color:#64748b">{found.total} total</span>
                        <div style="display:flex;gap:8px;align-items:center">
                            <button disabled={found.page <= 1} onClick={fun _ -> reload (found.page - 1)} style="padding:5px 10px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;cursor:pointer">Prev</button>
                            <span>Page <strong>{found.page}</strong> / {found.lastPage}</span>
                            <button disabled={found.page >= found.lastPage} onClick={fun _ -> reload (found.page + 1)} style="padding:5px 10px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;cursor:pointer">Next</button>
                        </div>
                    </div>

        """;

    private const string VirtualBody = """
                    <div style="display:flex;padding:8px 14px;border-bottom:1px solid #e2e8f0;background:#f8fafc;font-weight:600;color:#475569;font-size:13px">
                        <div style="width:64px">ID</div>
                        @TITLES@
                        <div style="width:150px;text-align:right">{found.total} total</div>
                    </div>
                    <div class="rows" onScroll={fun e -> top <- max 0 (e.target.scrollTop / @ROWS@ - 5)} style="height:420px;overflow-y:auto;position:relative">
                        <div style={$"height:{found.items.Length * @ROWS@}px;position:relative"}>
                            <div style={$"transform:translateY({top * @ROWS@}px)"}>
                                {for row in found.items |> List.skip (min top found.items.Length) |> List.truncate @WINDOW@ ->
                                    <div key={row.id} style="height:@ROWS@px;box-sizing:border-box;display:flex;align-items:center;padding:0 14px;border-bottom:1px solid #f1f5f9;font-size:13px">
                                        <div style="width:64px;color:#64748b">#{row.id}</div>
                                        @BOXES@
                                        <div style="width:150px;text-align:right">
                                            @EDIT_AND_DELETE@
                                        </div>
                                    </div>}
                            </div>
                        </div>
                    </div>

        """;

    private const string Tail = """
                </section>
            </main>

        """;
}
