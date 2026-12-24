using System.Text;
using System.Text.RegularExpressions;
using LynServer.Compiler;

namespace LynServer;

public sealed partial class LynProject
{
    // Code that uses the request's context store directly: ComponentContext.Current.ContextStore.Get("key"),
    // ContextStore.Define("key", ...) in the startup class
    private static readonly Regex StoreCallRe = new(
        @"\bContextStore\s*\.\s*(Get|Has|Set|Define)\s*\(\s*(?:key\s*:\s*)?@?""((?:[^""\\]|\\.)*)""",
        RegexOptions.Compiled);
    private static readonly Regex ServerOnlyRe = new(@"\bserverOnly\s*:\s*true\b", RegexOptions.Compiled);

    private sealed record ContextUse(string Key, string Who, string Access, string Origin, string? Default, bool ServerOnly = false)
    {
        public string? Variable { get; init; }
    }

    /// <summary>
    /// The component graph Lyn Studio draws: every component with its props, the components it renders (and the props
    /// it passes them), the pages and layouts, and the contexts each component reads or writes: shared browser state
    /// (<c>context("key", default)</c>) and values of the request's context store used on the server only
    /// (<c>ContextStore.Define(..., serverOnly: true)</c>, <c>ContextStore.Get/Set</c>). Built from the compiler's own
    /// parse of each .lynfs file, so a file that doesn't compile is listed in problems and the rest is still drawn.
    /// </summary>
    public Dictionary<string, object?> Graph()
    {
        var problems = WholeBuildProblems(null).Select(d => new Dictionary<string, object?> { ["file"] = d["file"], ["line"] = d["line"], ["message"] = d["message"] }).ToList();
        // (a project that doesn't compile now is drawn as it last did, with its problems beside it)
        var analysed = _compiledFiles.Select(kv => (Path: kv.Key, Analysis: kv.Value.Analysis)).ToList();

        var defined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, a) in analysed)
            foreach (var cd in a.Components) defined.Add(cd.Name);

        // Pages and layouts, as Rebuild routes them
        var layoutsByDir = LayoutsByDir(analysed);
        var pages = new Dictionary<string, string>(StringComparer.Ordinal);
        var layoutsOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var layouts = new HashSet<string>(layoutsByDir.Values, StringComparer.Ordinal);
        foreach (var (p, a) in analysed)
        {
            foreach (var page in PagesOf(p, a))
            {
                if (pages.ContainsKey(page.Comp)) continue;
                pages[page.Comp] = page.Pattern;
                layoutsOf[page.Comp] = LayoutsForFile(p, layoutsByDir);
            }
        }

        var uses = new List<ContextUse>();
        var components = new List<Dictionary<string, object?>>();
        var componentUses = new Dictionary<string, List<ContextUse>>(StringComparer.Ordinal);
        foreach (var (p, a) in analysed)
        {
            string file = DisplayPath(p);
            foreach (var fn in a.Functions) uses.AddRange(Uses(a, fn.Name));

            foreach (var cd in a.Components)
            {
                var mine = Uses(a, cd.Name);
                uses.AddRange(mine);
                componentUses[cd.Name] = mine;
                var renders = (a.Graph.Renders.GetValueOrDefault(cd.Name) ?? new()).Select(r => new Dictionary<string, object?>
                {
                    ["component"] = defined.Contains(r.Child) ? r.Child : null,
                    ["tag"] = r.Child,
                    ["props"] = r.Props.Distinct(StringComparer.Ordinal).ToList(),
                    ["line"] = r.Line
                }).ToList();

                components.Add(new Dictionary<string, object?>
                {
                    ["id"] = cd.Name,
                    ["name"] = cd.Name,
                    ["file"] = file,
                    ["line"] = cd.Line,
                    ["kind"] = pages.ContainsKey(cd.Name) ? "page" : layouts.Contains(cd.Name) ? "layout" : "component",
                    ["route"] = pages.GetValueOrDefault(cd.Name),
                    ["layouts"] = layoutsOf.GetValueOrDefault(cd.Name) ?? new List<string>(),
                    ["props"] = cd.Params.Select(x => new Dictionary<string, object?>
                    {
                        ["name"] = x.Name,
                        ["type"] = x.Type,
                        ["required"] = x.DefaultExpr is null,
                        ["default"] = x.DefaultExpr
                    }).ToList(),
                    ["renders"] = renders,
                    ["contexts"] = new List<Dictionary<string, object?>>()
                });
            }
        }

        // The startup class (in app/) defines context keys and their defaults for every request
        foreach (string cs in Config.CodeFiles())
        {
            string text;
            try { text = File.ReadAllText(cs, Encoding.UTF8); }
            catch (IOException) { continue; }
            uses.AddRange(StoreUses(text, DisplayPath(cs)));
        }

        // One kind per key: keys kept on the server (serverOnly: true, or only used through the store) are server
        // context, keys a component shares with context() are browser context
        var serverOnly = new HashSet<string>(uses.Where(u => u.ServerOnly).Select(u => u.Key), StringComparer.Ordinal);
        var shared = new HashSet<string>(uses.Where(u => u.Origin == "context").Select(u => u.Key), StringComparer.Ordinal);
        string KindOf(string key) => !serverOnly.Contains(key) && shared.Contains(key) ? "client" : "server";

        var contexts = new SortedDictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var u in uses)
        {
            string kind = KindOf(u.Key);
            string id = kind + ":" + u.Key;
            if (!contexts.TryGetValue(id, out var ctx))
            {
                ctx = new Dictionary<string, object?>
                {
                    ["id"] = id, ["key"] = u.Key, ["kind"] = kind, ["default"] = null,
                    ["readers"] = new List<string>(), ["writers"] = new List<string>()
                };
                contexts[id] = ctx;
            }
            if (u.Default is not null && ctx["default"] is null) ctx["default"] = u.Default;
            // A component that writes a context() also reads it
            if (u.Origin == "context" || u.Access == "read") AddOnce((List<string>)ctx["readers"]!, u.Who);
            if (u.Access == "write") AddOnce((List<string>)ctx["writers"]!, u.Who);
        }

        foreach (var c in components)
        {
            var list = (List<Dictionary<string, object?>>)c["contexts"]!;
            foreach (var u in componentUses[(string)c["id"]!])
            {
                string kind = KindOf(u.Key);
                var entry = new Dictionary<string, object?> { ["id"] = kind + ":" + u.Key, ["key"] = u.Key, ["kind"] = kind, ["access"] = u.Access };
                if (u.Variable is not null) entry["variable"] = u.Variable;
                list.Add(entry);
            }
        }

        components.Sort((x, y) =>
        {
            int byFile = string.CompareOrdinal((string)x["file"]!, (string)y["file"]!);
            return byFile != 0 ? byFile : ((int)x["line"]!).CompareTo((int)y["line"]!);
        });
        return new Dictionary<string, object?>
        {
            ["components"] = components,
            ["contexts"] = contexts.Values.ToList(),
            ["problems"] = problems
        };
    }

    private static void AddOnce(List<string> list, string who)
    {
        if (!list.Contains(who)) list.Add(who);
    }

    /// <summary>What a component or function does with context(), as the compiler saw it.</summary>
    private static List<ContextUse> Uses(Analyzer.Analysis a, string name) =>
        (a.Graph.Stores.GetValueOrDefault(name) ?? new()).Select(u => new ContextUse(u.Key, name, u.How, u.Origin, u.Default) { Variable = u.Variable }).ToList();

    /// <summary>The arguments of the call whose bracket opens the text.</summary>
    private static List<string> SplitArgs(string text)
    {
        var args = new List<string>();
        int depth = 0, from = 1;
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted) { if (c == '\\') i++; else if (c == '"') quoted = false; continue; }
            if (c == '"') quoted = true;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') { if (--depth == 0) { args.Add(text[from..i]); break; } }
            else if (c == ',' && depth == 1) { args.Add(text[from..i]); from = i + 1; }
        }
        return args;
    }

    /// <summary>The direct uses of the request's context store in code, with a literal key.</summary>
    private static IEnumerable<ContextUse> StoreUses(string code, string who)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in StoreCallRe.Matches(code))
        {
            string method = m.Groups[1].Value;
            string key = Regex.Unescape(m.Groups[2].Value);
            string access = method is "Get" or "Has" ? "read" : "write";
            string? def = null;
            bool serverOnly = false;
            if (method == "Define")
            {
                int open = code.IndexOf('(', m.Index);
                var args = SplitArgs(code[open..]);
                for (int i = 1; i < args.Count; i++)
                {
                    string arg = args[i].Trim();
                    if (arg.StartsWith("defaultValue", StringComparison.Ordinal) && arg.IndexOf(':') is int c and > 0)
                        def = arg[(c + 1)..].Trim();
                    else if (i == 1 && !Regex.IsMatch(arg, @"^[A-Za-z_]\w*\s*:")) def = arg;
                }
                serverOnly = args.Skip(1).Any(x => ServerOnlyRe.IsMatch(x));
            }
            if (seen.Add(key + "|" + access + "|" + serverOnly))
                yield return new ContextUse(key, who, access, "store", def, serverOnly);
        }
    }
}
