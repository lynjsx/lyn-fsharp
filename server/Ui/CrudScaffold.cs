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
            string nullable = f.Required ? "" : ", nullable: true";
            columns.Append("\n            .").Append(f.Type switch
            {
                "text" => $"Text(\"{f.Name}\", nullable: {(f.Required ? "false" : "true")})",
                "int" => $"Integer(\"{f.Name}\"{nullable})",
                "bigint" => $"BigInt(\"{f.Name}\"{nullable})",
                "float" => $"Float(\"{f.Name}\"{nullable})",
                "bool" => $"Boolean(\"{f.Name}\")",
                _ => $"String(\"{f.Name}\"{nullable})"
            });
        }
        return MigrationFile(cfg, name, $"=>\n        LynDb.Schema.Create(db, \"{table}\", t => t.Id(){columns}\n            .Timestamps());",
            $"=>\n        LynDb.Schema.DropIfExists(db, \"{table}\");");
    }

    /// <summary>A new migration class in the project's migrations folder, named after the time so that it runs last.</summary>
    internal static string MigrationFile(LynConfig cfg, string name, string up, string down)
    {
        // Later than every migration there, also than one made in the same second
        var at = DateTime.UtcNow;
        foreach (string f in LynConfig.FilesIn(cfg.MigrationsDir, "M*.cs"))
            if (Regex.Match(Path.GetFileName(f), @"\AM(\d{14})_") is { Success: true } m
                && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var last) && last.AddSeconds(1) > at)
                at = last.AddSeconds(1);
        string cls = $"M{at.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}_{name}";
        string file = Path.Combine(cfg.MigrationsDir, cls + ".cs");
        UiKit.Write(file, $$"""
            using LynServer.Db;

            /// <summary>Run with `lynfs migrate`, undone with `lynfs migrate:rollback`.</summary>
            public sealed class {{cls}} : LynDb.IMigration
            {
                public void Up(LynDb.Conn db) {{up}}

                public void Down(LynDb.Conn db) {{down}}
            }

            """, false, null);
        return file;
    }

    /// <summary>Whether a migration of the app makes the table already: it hasn't run yet, or the table was dropped since.</summary>
    private static bool HasMigration(LynConfig cfg, string table)
    {
        var creates = new Regex(@"Schema\s*\.\s*Create\(\s*(?:\w+\s*,\s*)?""" + table + @"""|CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?\W{0,2}" + table + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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

    private static string Render(string singular, string plural, string table, string key, string component, List<Field> fields, List<(string Name, bool Needed)> keptOff, bool scrolling, bool auth, string? route)
    {
        // Text columns can be searched on every database; a LIKE on a number is an error on PostgreSQL
        var searched = fields.Any(f => f.IsText) ? fields.Where(f => f.IsText).ToList() : new();
        string search = string.Concat(searched.Select((f, i) => $".{(i == 0 ? "Where" : "OrWhere")}(\"{f.Name}\", \"LIKE\", like)"));
        string bools = string.Concat(fields.Where(f => f.Type == "bool").Select(f => $"    clean[\"{f.Name}\"] = listOf(\"1\", \"true\").Contains(lower(get(clean, \"{f.Name}\")));\n"));
        string numbers = string.Concat(fields.Where(f => !f.IsText && f.Type != "bool" && !f.Required).Select(f => $"    if (str(get(clean, \"{f.Name}\")) == \"\") clean[\"{f.Name}\"] = null;\n"));
        string columns = string.Join(",\n        ", fields.Select(f => $"dict(\"key\", \"{f.Name}\", \"label\", \"{f.Label}\")"));
        string rules = string.Join(",\n        ", fields.Select(f => $"\"{f.Name}\", \"{Rule(f)}\""));
        string sortable = string.Join(", ", fields.Select(f => f.Name).Prepend("id").Select(n => $"\"{n}\""));
        // The page's own columns: what the browser gets of a row is what the page shows
        string own = $".Select({sortable})";
        string note = keptOff.Count == 0 ? "" : $"    // Left out, as they hold secrets or rights: {string.Join(", ", keptOff.Select(c => c.Name + (c.Needed ? " (can't be empty)" : "")))}.\n"
            + (keptOff.Any(c => c.Needed) ? "    // A new row needs a value for what can't be empty: set it here, as in clean[\"name\"] = value;\n" : "");
        string Reload(string at) => $"var res = list{plural}(search, sortBy, sortDir, {at}, @PER_PAGE@); items = (List<Dict>)get(res, \"items\")!; total = toInt(get(res, \"total\")); page = toInt(get(res, \"page\")); lastPage = toInt(get(res, \"lastPage\"));";
        string Sort(string by) => $"sortDir = eq(sortBy, {by}) && eq(sortDir, \"asc\") ? \"desc\" : \"asc\"; sortBy = {by}; {Reload("1")}";
        string Arrow(string by) => $"{{eq(sortBy, {by}) ? (eq(sortDir, \"asc\") ? \" ▲\" : \" ▼\") : \"\"}}";

        return (Head + (scrolling ? VirtualBody : TableBody) + Tail)
            .Replace("@EDIT_AND_DELETE@", EditAndDelete)
            .Replace("@SORT_ID@", Sort("\"id\"")).Replace("@SORT_KEY@", Sort("str(get(col, \"key\"))"))
            .Replace("@ARROW_ID@", Arrow("\"id\"")).Replace("@ARROW_KEY@", Arrow("str(get(col, \"key\"))"))
            .Replace("@RELOAD_1@", Reload("1")).Replace("@RELOAD@", Reload("page"))
            .Replace("@RELOAD_PREV@", Reload("Math.Max(1, page - 1)")).Replace("@RELOAD_NEXT@", Reload("Math.Min(lastPage, page + 1)"))
            .Replace("@TOP_STATE@", scrolling ? "    int top = state(0);\n" : "")
            .Replace("@KEY@", key switch
            {
                "uuid" => "Guid.TryParse(id, out var guid) ? guid : Guid.Empty",
                "text" => "id",
                _ => "long.TryParse(id, out long number) ? number : 0"
            })
            .Replace("@NEW_ID@", key == "number" ? "" : $"    clean[\"id\"] = {(key == "uuid" ? "Guid.NewGuid()" : "Guid.NewGuid().ToString()")};\n")
            .Replace("@CREATED@", key == "number" ? "long id = LynDb.Table(\"@TABLE@\").Insert(clean);\n    if (id == 0) throw new LynErrors.HttpError(\"The database didn't take this row\", 422);\n    return LynJson.Exact(LynDb.Table(\"@TABLE@\")@OWN@.Find(id));"
                : "LynDb.Table(\"@TABLE@\").Insert(clean);\n    return LynJson.Exact(LynDb.Table(\"@TABLE@\")@OWN@.Find(clean[\"id\"]!)) ?? throw new LynErrors.HttpError(\"The database didn't take this row\", 422);")
            .Replace("@OWN@", own).Replace("@LEFT_OUT@", note)
            .Replace("@AUTH@", auth ? "[Auth]\n" : "").Replace("@ROUTE@", route is null ? "" : $"[Route(\"/{route}\")]\n")
            .Replace("@CLEAN@", numbers + bools)
            .Replace("@SEARCH@", searched.Count == 0 ? "" : $$"""
                    if (trim(search) != "") {
                        string like = "%" + trim(search) + "%";
                        found{{search}};
                        rows{{search}};
                    }

                """)
            .Replace("@SORTABLE@", sortable).Replace("@COLUMNS@", columns).Replace("@RULES@", rules)
            .Replace("@PER_PAGE@", (scrolling ? VirtualRows : PerPage).ToString(CultureInfo.InvariantCulture)).Replace("@MAX_PER_PAGE@", VirtualRows.ToString(CultureInfo.InvariantCulture))
            .Replace("@ROW@", RowHeight.ToString(CultureInfo.InvariantCulture)).Replace("@WINDOW@", Window.ToString(CultureInfo.InvariantCulture))
            .Replace("@SPAN@", (fields.Count + 2).ToString(CultureInfo.InvariantCulture))
            .Replace("@PAGE@", component).Replace("@TABLE@", table).Replace("@PLURAL@", plural).Replace("@SINGULAR@", singular)
            .Replace("@LOWER@", char.ToLowerInvariant(singular[0]) + singular[1..]);
    }

    private const string Head = """
        private Dictionary<string, string> @LOWER@Rules() {
            return stringMap(
                @RULES@
            );
        }

        private Dict @LOWER@Input(Dict input) {
            var clean = validate(input, @LOWER@Rules());
        @CLEAN@    return clean;
        }

        // The id as the table has it: a browser sends text.
        private object @LOWER@Key(string id) {
            return @KEY@;
        }

        // One page of @TABLE@: the rows that contain the search text, sorted by a column of the table. LynJson.Exact: whole
        // numbers that a browser would round are texts there, an id too, and come back as they were.
        @AUTH@public Dict list@PLURAL@(string search = "", string sortBy = "id", string sortDir = "desc", int page = 1, int perPage = @PER_PAGE@) {
            string by = listOf(@SORTABLE@).Contains(sortBy) ? sortBy : "id";
            int size = Math.Max(1, Math.Min(@MAX_PER_PAGE@, perPage));
            var found = LynDb.Table("@TABLE@");
            var rows = LynDb.Table("@TABLE@")@OWN@;
        @SEARCH@    int total = (int)found.Count();
            int lastPage = Math.Max(1, ceilDiv(total, size));
            int at = Math.Max(1, Math.Min(lastPage, page));
            return dict("items", LynJson.Exact(rows.OrderBy(by, eq(lower(sortDir), "asc") ? "ASC" : "DESC").Limit(size).Offset((at - 1) * size).Get()),
                "total", total, "page", at, "lastPage", lastPage);
        }

        @AUTH@[RateLimit(60, 60)]
        public Dict? create@SINGULAR@(Dict input) {
            var clean = @LOWER@Input(input);
        @LEFT_OUT@@NEW_ID@    @CREATED@
        }

        @AUTH@[RateLimit(60, 60)]
        public Dict? update@SINGULAR@(string id, Dict input) {
            int changed = LynDb.Table("@TABLE@").Where("id", @LOWER@Key(id)).Update(@LOWER@Input(input));
            var row = LynDb.Table("@TABLE@")@OWN@.Where("id", @LOWER@Key(id)).First() ?? throw new LynErrors.HttpError("This row is gone", 404);
            if (changed == 0) throw new LynErrors.HttpError("The database didn't take this change", 422);
            return LynJson.Exact(row);
        }

        @AUTH@[RateLimit(60, 60)]
        public bool delete@SINGULAR@(string id) {
            if (LynDb.Table("@TABLE@").Where("id", @LOWER@Key(id)).Delete() == 0) throw new LynErrors.HttpError("This row is gone, or the database keeps it", 404);
            return true;
        }

        @ROUTE@@AUTH@public LynNode @PAGE@() {
            Page.title("@PLURAL@");
            var columns = new List<Dict> {
                @COLUMNS@
            };
            var first = list@PLURAL@();
            var items = state((List<Dict>)get(first, "items")!);
            int total = state(toInt(get(first, "total")));
            int page = state(1);
            int lastPage = state(toInt(get(first, "lastPage")));
            string search = state("");
            string sortBy = state("id");
            string sortDir = state("desc");
            bool showForm = state(false);
            string editingId = state("");
            var draft = state(new Dict());
            string error = state("");
        @TOP_STATE@
            return (
                <main style="max-width:1040px;margin:32px auto;padding:0 16px;font:14px/1.5 ui-sans-serif,system-ui,sans-serif">
                    <section style="border:1px solid #e2e8f0;border-radius:10px;overflow:hidden;background:#fff;color:#0f172a">
                        <div style="display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap;padding:14px 16px;border-bottom:1px solid #e2e8f0;background:#f8fafc">
                            <h1>@PLURAL@</h1>
                            <div style="display:flex;gap:8px;align-items:center;flex-wrap:wrap">
                                <input
                                    type="search"
                                    value={search}
                                    placeholder="Search @PLURAL@..."
                                    onInput={e => { search = e.target.value; @RELOAD_1@ }}
                                    style="padding:6px 10px;border:1px solid #cbd5e1;border-radius:6px;font:13px inherit;min-width:200px"
                                />
                                <button
                                    onClick={() => { editingId = ""; draft = new Dict(); error = ""; showForm = true; }}
                                    style="padding:7px 13px;border:none;border-radius:6px;background:#512bd4;color:#fff;font-weight:600;cursor:pointer"
                                >+ New @SINGULAR@</button>
                            </div>
                        </div>

                        {showForm ? (
                            <div style="padding:14px 16px;border-bottom:1px solid #e2e8f0;background:#f5f3ff">
                                <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:10px">
                                    <strong>{editingId != "" ? "Edit @SINGULAR@ #" + editingId : "New @SINGULAR@"}</strong>
                                    <button aria-label="Close" onClick={() => { showForm = false; error = ""; }} style="background:none;border:none;cursor:pointer;color:#64748b">✕</button>
                                </div>
                                {error != "" ? <p role="alert" style="color:#b91c1c;margin:0 0 8px;font-size:13px">{error}</p> : null}
                                <div style="display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:10px;margin-bottom:12px">
                                    {map(columns, col => (
                                        <label key={get(col, "key")} style="display:flex;flex-direction:column;gap:4px;font-size:12px;color:#334155">
                                            <span>{get(col, "label")}</span>
                                            <input
                                                name={get(col, "key")}
                                                value={str(get(draft, get(col, "key")))}
                                                onInput={e => { draft = withKey(draft, str(get(col, "key")), e.target.value); }}
                                                style="padding:6px 8px;border:1px solid #cbd5e1;border-radius:6px;font:13px inherit;background:#fff"
                                            />
                                        </label>
                                    ))}
                                </div>
                                <div style="display:flex;gap:8px">
                                    <button
                                        onClick={() => {
                                            try {
                                                if (editingId != "") { update@SINGULAR@(editingId, draft); }
                                                else { create@SINGULAR@(draft); }
                                                @RELOAD@
                                                showForm = false;
                                                error = "";
                                            } catch (Exception ex) {
                                                error = ex.Message;
                                            }
                                        }}
                                        style="padding:7px 14px;border:none;border-radius:6px;background:#512bd4;color:#fff;font-weight:600;cursor:pointer"
                                    >Save</button>
                                    <button onClick={() => { showForm = false; error = ""; }} style="padding:7px 12px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;cursor:pointer">Cancel</button>
                                </div>
                            </div>
                        ) : null}
                        {!showForm && error != "" ? <p role="alert" style="color:#b91c1c;margin:10px 16px;font-size:13px">{error}</p> : null}

        """;

    private const string EditAndDelete = """
        <button onClick={() => { editingId = str(get(row, "id")); draft = row; error = ""; showForm = true; }} style="padding:4px 9px;border:1px solid #cbd5e1;border-radius:5px;background:#fff;cursor:pointer;margin-right:6px">Edit</button>
                                                <button onClick={() => { error = ""; try { delete@SINGULAR@(str(get(row, "id"))); } catch (Exception ex) { error = ex.Message; } @RELOAD@ }} style="padding:4px 9px;border:1px solid #fecdd3;border-radius:5px;background:#fff1f2;color:#be123c;cursor:pointer">Delete</button>
        """;

    private const string TableBody = """
                        <div style="overflow-x:auto">
                            <table style="width:100%;border-collapse:collapse;font-size:13px">
                                <thead>
                                    <tr style="background:#f8fafc;border-bottom:1px solid #e2e8f0">
                                        <th onClick={() => { @SORT_ID@ }} style="padding:10px 14px;text-align:left;cursor:pointer;color:#475569">ID@ARROW_ID@</th>
                                        {map(columns, col => (
                                            <th key={get(col, "key")} onClick={() => { @SORT_KEY@ }} style="padding:10px 14px;text-align:left;cursor:pointer;color:#475569">{get(col, "label")}@ARROW_KEY@</th>
                                        ))}
                                        <th style="padding:10px 14px;text-align:right;color:#475569">Actions</th>
                                    </tr>
                                </thead>
                                <tbody>
                                    {size(items) == 0
                                        ? <tr><td colspan={@SPAN@} style="padding:24px;text-align:center;color:#64748b">No @PLURAL@ found.</td></tr>
                                        : map(items, row => (
                                            <tr key={get(row, "id")} style="border-bottom:1px solid #f1f5f9">
                                                <td style="padding:10px 14px;color:#64748b">#{get(row, "id")}</td>
                                                {map(columns, col => (
                                                    <td key={get(col, "key")} style="padding:10px 14px">{str(get(row, get(col, "key")))}</td>
                                                ))}
                                                <td style="padding:10px 14px;text-align:right;white-space:nowrap">
                                                @EDIT_AND_DELETE@
                                                </td>
                                            </tr>
                                        ))}
                                </tbody>
                            </table>
                        </div>

                        <div style="display:flex;align-items:center;justify-content:space-between;padding:10px 16px;border-top:1px solid #e2e8f0;background:#f8fafc;font-size:13px">
                            <span style="color:#64748b">{total} total</span>
                            <div style="display:flex;gap:8px;align-items:center">
                                <button disabled={page <= 1} onClick={() => { @RELOAD_PREV@ }} style="padding:5px 10px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;cursor:pointer">Prev</button>
                                <span>Page <strong>{page}</strong> / {lastPage}</span>
                                <button disabled={page >= lastPage} onClick={() => { @RELOAD_NEXT@ }} style="padding:5px 10px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;cursor:pointer">Next</button>
                            </div>
                        </div>

        """;

    private const string VirtualBody = """
                        <div style="display:flex;padding:8px 14px;border-bottom:1px solid #e2e8f0;background:#f8fafc;font-weight:600;color:#475569;font-size:13px">
                            <div style="width:64px">ID</div>
                            {map(columns, col => (
                                <div key={get(col, "key")} style="flex:1">{get(col, "label")}</div>
                            ))}
                            <div style="width:150px;text-align:right">{total} total</div>
                        </div>
                        <div
                            onScroll={e => { top = toInt(e.target.scrollTop / @ROW@); }}
                            style="height:420px;overflow-y:auto;position:relative"
                        >
                            <div style={"height:" + (size(items) * @ROW@) + "px;position:relative"}>
                                <div style={"transform:translateY(" + (Math.Max(0, top - 5) * @ROW@) + "px)"}>
                                    {map(slice(items, Math.Max(0, top - 5), Math.Max(0, top - 5) + @WINDOW@), row => (
                                        <div key={get(row, "id")} style="height:@ROW@px;box-sizing:border-box;display:flex;align-items:center;padding:0 14px;border-bottom:1px solid #f1f5f9;font-size:13px">
                                            <div style="width:64px;color:#64748b">#{get(row, "id")}</div>
                                            {map(columns, col => (
                                                <div key={get(col, "key")} style="flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">{str(get(row, get(col, "key")))}</div>
                                            ))}
                                            <div style="width:150px;text-align:right">
                                                @EDIT_AND_DELETE@
                                            </div>
                                        </div>
                                    ))}
                                </div>
                            </div>
                        </div>

        """;

    private const string Tail = """
                    </section>
                </main>
            );
        }

        """;
}
