using System.Text;
using LynServer.Runtime;
using LynServer.Studio;

namespace LynServer.Http;

/// <summary>
/// Rich development error page with .lynfs source-mapped stack frames and highlighted code snippets, for the developer at
/// this computer. It never shows a password that is in the error's message.
/// </summary>
public static class DevErrorPage
{
    /// <summary>What everybody else gets for an error in development. It says nothing about it, only where the developer finds it.</summary>
    internal static string Plain(string refId) => $"""
<!doctype html>
<html lang="en">
<head><meta charset="utf-8" /><title>Lyn error</title></head>
<body>
<h1>Something went wrong</h1>
<p>The details are in the terminal of the development server, and in a browser on the developer's own computer.</p>
<p>Reference: <code>{Esc(refId)}</code></p>
</body>
</html>
""";

    public static string Render(Exception ex, LynRequest req, string refId, string? at = null)
    {
        ex = LynSourceMap.Cause(ex);
        string what = $"{ex.GetType().Name}: {Mask.Secrets(ex.Message)}";
        // Hot reload shows the title over the page: what is wrong, and where
        string title = (at is null ? "" : at + ": ") + what.ReplaceLineEndings(" ");

        var frames = LynSourceMap.MappedFrames(ex);
        var primary = LynSourceMap.Primary(frames);

        string snippetHtml = "";
        if (ex is LynErrors.CompileError ce && File.Exists(ce.File))
        {
            snippetHtml = RenderSnippet(ce.File, ce.Line);
        }
        else if (primary is not null && File.Exists(primary.AbsoluteFile) && primary.Line > 0)
        {
            snippetHtml = RenderSnippet(primary.AbsoluteFile, primary.Line);
        }

        var framesHtml = new StringBuilder();
        foreach (var f in frames)
        {
            string badge = f.IsLynSource ? $"<span class=\"badge lyn\">{Esc(Path.GetExtension(f.File))}</span>" : "<span class=\"badge\">CLR</span>";
            framesHtml.Append($"<div class=\"frame\">{badge} <code>{Esc(f.File)}:{f.Line}</code> <span class=\"muted\">{Esc(f.Method)}</span></div>\n");
        }

        return $$"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>{{Esc(title)}}</title>
<style>
  body { margin:0; font:14px/1.55 ui-sans-serif,system-ui,sans-serif; background:#18181b; color:#f4f4f5; }
  header { background:#7f1d1d; border-bottom:3px solid #ef4444; padding:20px 28px; }
  h1 { margin:0 0 6px; font-size:20px; }
  .meta { color:#fecaca; font-size:13px; font-family:ui-monospace,monospace; }
  main { max-width:980px; margin:24px auto; padding:0 24px; }
  .card { background:#27272a; border:1px solid #3f3f46; border-radius:8px; margin-bottom:20px; overflow:hidden; }
  .card-h { padding:10px 16px; background:#3f3f46; font-size:12px; font-weight:700; text-transform:uppercase; letter-spacing:.05em; color:#d4d4d8; }
  pre { margin:0; padding:14px 16px; overflow:auto; font:13px/1.6 ui-monospace,Menlo,monospace; background:#09090b; }
  .ln { display:inline-block; width:44px; color:#71717a; user-select:none; }
  .hl { display:block; background:rgba(239,68,68,.24); border-left:3px solid #ef4444; margin:0 -16px; padding:0 13px; }
  .frame { padding:8px 16px; border-bottom:1px solid #3f3f46; font-size:13px; }
  .frame:last-child { border-bottom:none; }
  .badge { display:inline-block; padding:1px 6px; border-radius:4px; font-size:11px; font-weight:700; background:#3f3f46; color:#d4d4d8; margin-right:8px; }
  .badge.lyn { background:#512bd4; color:#fff; }
  .muted { color:#a1a1aa; }
</style>
</head>
<body>
<header>
  <h1>{{Esc(what)}}</h1>
  <div class="meta">{{Esc(req.Method)}} {{Esc(req.Path)}} &middot; ref {{Esc(refId)}}</div>
</header>
<main>
  {{(snippetHtml.Length > 0 ? $"<div class=\"card\"><div class=\"card-h\">Source Context</div>{snippetHtml}</div>" : "")}}
  <div class="card"><div class="card-h">Stack Trace (.lynfs Source-Mapped)</div>{{(framesHtml.Length > 0 ? framesHtml.ToString() : $"<pre>{Esc(Mask.Secrets(ex.ToString()))}</pre>")}}</div>
</main>
</body>
</html>
""";
    }

    private static string RenderSnippet(string file, int focusLine)
    {
        try
        {
            string[] lines = File.ReadAllLines(file);
            int start = Math.Max(1, focusLine - 5);
            int end = Math.Min(lines.Length, focusLine + 5);
            var sb = new StringBuilder("<pre>");
            for (int l = start; l <= end; l++)
            {
                string row = $"<span class=\"ln\">{l,4}</span>{Esc(lines[l - 1])}";
                if (l == focusLine) sb.Append("<span class=\"hl\">").Append(row).Append("</span>");
                else sb.Append(row).Append('\n');
            }
            sb.Append("</pre>");
            return sb.ToString();
        }
        catch { return ""; }
    }

    private static string Esc(string? s) => LynProject.EscHtml(s);
}
