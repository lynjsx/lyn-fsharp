using System.Diagnostics;
using System.Text;
using LynServer.Http;
using LynServer.Json;
using LynServer.Runtime;

namespace LynServer.Testing;

/// <summary>
/// Fluent headless browser hydration &amp; E2E interaction runner for .lynfs pages.
/// Renders SSR pages via LynApp, hydrates Lyn's real browser runtime (runtime/dist/lyn.js + modules)
/// in Node.js via test/dom_shim.mjs, replays clicks/typing/drag-and-drop/navigation, and asserts live DOM.
/// </summary>
public sealed class BrowserSession
{
    public sealed record Snapshot(string Url, string Title, List<string> Errors, string BodyText);

    private readonly LynApp _app;
    private readonly string _startUri;
    private readonly Dictionary<string, Dictionary<string, object?>> _pages = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, object?>> _steps = new();
    private readonly List<Dictionary<string, object?>> _rpcMocks = new();
    private bool _checkNoErrors = true;

    /// <summary>How long the Node child may run before it is killed and the session fails (default 60s).</summary>
    public int TimeoutSeconds { get; set; } = 60;

    public BrowserSession(LynApp app, string startUri = "/", params string[] extraUris)
    {
        _app = app;
        _startUri = startUri;
        var allUris = new HashSet<string>(StringComparer.Ordinal) { startUri };
        foreach (string u in extraUris) allUris.Add(u);
        foreach (string uri in allUris)
        {
            var res = _app.Handle(new LynRequest("GET", uri));
            _pages[uri] = new Dictionary<string, object?>
            {
                ["status"] = res.Status,
                ["body"] = res.Body()
            };
        }
    }

    public BrowserSession MockRpc(string fnContains, object? result, bool ok = true, string? error = null)
    {
        _rpcMocks.Add(new Dictionary<string, object?> { ["match"] = fnContains, ["result"] = result, ["ok"] = ok, ["error"] = error });
        return this;
    }

    public BrowserSession Click(string selector) { _steps.Add(new Dictionary<string, object?> { ["op"] = "click", ["selector"] = selector }); return this; }
    public BrowserSession ClickText(string text, string tag = "button") { _steps.Add(new Dictionary<string, object?> { ["op"] = "clickText", ["text"] = text, ["tag"] = tag }); return this; }
    public BrowserSession Type(string selector, string value) { _steps.Add(new Dictionary<string, object?> { ["op"] = "type", ["selector"] = selector, ["value"] = value }); return this; }
    public BrowserSession DragAndDrop(string sourceSelector, string targetSelector) { _steps.Add(new Dictionary<string, object?> { ["op"] = "dnd", ["source"] = sourceSelector, ["target"] = targetSelector }); return this; }
    public BrowserSession AssertSee(string text) { _steps.Add(new Dictionary<string, object?> { ["op"] = "assertSee", ["text"] = text }); return this; }
    public BrowserSession AssertTitle(string contains) { _steps.Add(new Dictionary<string, object?> { ["op"] = "assertTitle", ["contains"] = contains }); return this; }
    public BrowserSession AssertNoErrors(bool enabled = true) { _checkNoErrors = enabled; return this; }

    public Snapshot Run(string? domShimPath = null)
    {
        string distDir = BrowserRuntime.ResolveDistDir()
            ?? throw new InvalidOperationException("BrowserSession requires runtime/dist directory");
        string shim = domShimPath ?? Path.GetFullPath(Path.Combine(distDir, "..", "..", "test", "dom_shim.mjs"));
        if (!File.Exists(shim))
            throw new FileNotFoundException($"DOM shim not found at {shim}");

        string tmpDir = Directory.CreateTempSubdirectory("lynfs_bsess_").FullName;
        try
        {
            string cfgFile = Path.Combine(tmpDir, "cfg.json");
            string scriptFile = Path.Combine(tmpDir, "run.mjs");
            File.WriteAllText(cfgFile, LynJson.Stringify(new Dictionary<string, object?>
            {
                ["shim"] = shim,
                ["distDir"] = distDir,
                ["startUri"] = _startUri,
                ["pages"] = _pages,
                ["steps"] = _steps,
                ["rpcMocks"] = _rpcMocks,
                ["checkNoErrors"] = _checkNoErrors
            }), new UTF8Encoding(false));

            File.WriteAllText(scriptFile, """
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const cfg = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
const { createDom, loadScriptsFromHtml } = await import(pathToFileURL(cfg.shim).href);

const errors = [];
const origErr = console.error;
console.error = (...a) => errors.push(a.join(' '));

const page = cfg.pages[cfg.startUri];
const dom = createDom(page.body, 'http://127.0.0.1' + cfg.startUri);
dom.window.fetch = async (url, opts) => {
  const s = String(url);
  if (s === '/_lyn/rpc') {
    const body = JSON.parse((opts && opts.body) || '{}');
    const fn = String(body.fn || '');
    for (const m of cfg.rpcMocks) {
      if (fn.includes(m.match)) {
        return { ok: m.ok, status: m.ok ? 200 : 400, headers: { get: () => 'application/json' }, text: async () => JSON.stringify(m.ok ? { ok: true, result: m.result } : { ok: false, error: m.error || 'RPC error' }) };
      }
    }
    return { ok: true, status: 200, headers: { get: () => 'application/json' }, text: async () => JSON.stringify({ ok: true, result: null }) };
  }
  return { ok: true, status: 200, headers: { get: () => 'application/json' }, text: async () => '{}' };
};

loadScriptsFromHtml(dom, page.body, cfg.distDir);
const settle = () => new Promise(r => setTimeout(r, 25));
await settle();

for (const step of cfg.steps) {
  if (step.op === 'click') {
    const el = dom.document.querySelector(step.selector);
    if (!el) throw new Error('click: not found ' + step.selector);
    el.dispatchEvent({ type: 'click', target: el });
    await settle();
  } else if (step.op === 'clickText') {
    const els = dom.document.querySelectorAll(step.tag || 'button');
    const hit = els.find(e => e.textContent.trim() === step.text) || els.find(e => e.textContent.includes(step.text));
    if (!hit) throw new Error('clickText: not found ' + step.text);
    hit.dispatchEvent({ type: 'click', target: hit });
    await settle();
  } else if (step.op === 'type') {
    const el = dom.document.querySelector(step.selector);
    if (!el) throw new Error('type: not found ' + step.selector);
    el.value = step.value;
    el.setAttribute('value', step.value);
    el.dispatchEvent({ type: 'input', target: el });
    await settle();
  } else if (step.op === 'dnd') {
    const src = dom.document.querySelector(step.source);
    const dst = dom.document.querySelector(step.target);
    if (!src || !dst) throw new Error('dnd: source/target missing');
    const store = {};
    const dt = { setData: (k, v) => { store[k] = String(v); }, getData: (k) => store[k] || '' };
    src.dispatchEvent({ type: 'dragstart', target: src, dataTransfer: dt });
    dst.dispatchEvent({ type: 'dragover', target: dst, dataTransfer: dt, preventDefault() {} });
    dst.dispatchEvent({ type: 'drop', target: dst, dataTransfer: dt, preventDefault() {} });
    src.dispatchEvent({ type: 'dragend', target: src, dataTransfer: dt });
    await settle();
  } else if (step.op === 'assertSee') {
    if (!dom.document.body.textContent.includes(step.text)) throw new Error('assertSee failed: ' + step.text);
  } else if (step.op === 'assertTitle') {
    if (!String(dom.document.title || '').includes(step.contains)) throw new Error('assertTitle failed: ' + dom.document.title);
  }
}

if (cfg.checkNoErrors && errors.length > 0) throw new Error('Browser runtime errors: ' + errors.join('; '));
// Exits once the answer is written: a pipe takes 64 KB at a time, and process.exit() right after a bigger write cuts it
process.stdout.write(JSON.stringify({ url: dom.window.location.href, title: dom.document.title || '', errors, bodyText: dom.document.body.textContent }) + '\n', () => process.exit(0));
""", new UTF8Encoding(false));

            var psi = new ProcessStartInfo("node");
            psi.ArgumentList.Add(scriptFile);
            psi.ArgumentList.Add(cfgFile);
            // Reads both streams while waiting, with a hard limit: a Node child that keeps running (a live poll
            // or timer left open) is killed with its process tree instead of hanging the caller forever
            var run = LynServer.Util.ChildProcess.Run(psi, null, TimeSpan.FromSeconds(TimeoutSeconds));
            string stdout = run.Stdout;
            string stderr = run.Stderr;
            if (run.ExitCode != 0)
                throw new InvalidOperationException($"BrowserSession failed: {(stderr + "\n" + stdout).Trim()}");

            var parsed = LynJson.ParseObject(stdout.Trim());
            var errs = (parsed.GetValueOrDefault("errors") as List<object?> ?? new List<object?>()).Select(x => x?.ToString() ?? "").ToList();
            return new Snapshot(
                parsed.GetValueOrDefault("url")?.ToString() ?? "",
                parsed.GetValueOrDefault("title")?.ToString() ?? "",
                errs,
                parsed.GetValueOrDefault("bodyText")?.ToString() ?? "");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { /* ignore */ }
        }
    }
}
