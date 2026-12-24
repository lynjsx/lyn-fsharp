// What the server ruled out stays on the server: a condition that reads no state is decided there, and what only the
// other side needs is nowhere in the page. Each case is drawn for a guest and for an admin, and the whole answer is
// searched. In jsdom each case then goes through the states and must show what the server shows for them.
//   node tests/secrets.mjs [case ...]
import { app, ask, check, done, open, same, serve } from './lib.mjs';

const NEXT = '<button onClick={fun _ -> n <- if n = 2 then 0 else n + 1}>next</button>';
const OUT = `<div>{n}<b>{v}</b>${NEXT}</div>`, NO = `<p>no${NEXT}</p>`, YES = `<p>{secret}${NEXT}</p>`;
const M = 'let m = state ""';
/** [declarations, markup]. Each must show the secret to an admin for some n */
const CASES = {
  root: ['', `if not admin then <p>denied</p>\n    else <div>{if n > 0 then ${YES} else ${NO}}</div>`],
  rootState: ['', `if n > 0 && admin then ${YES} else <div>no${NEXT}</div>`],
  rootBoth: ['', `if n = 0 then ${NO}\n    elif not admin then ${NO}\n    else <div>{secret}${NEXT}</div>`],
  rootMatch: ['', `match role, n with\n    | "admin", 1 -> ${YES}\n    | _ -> ${NO}`],
  value: ['let v = if admin then secret else "no"', OUT],
  valueNot: ['let v = if not (not admin) then secret else "no"', OUT],
  valueState: ['let v = if admin && n > 0 then secret else "no"', OUT],
  valueStateBack: ['let v = if n > 0 && admin then secret else "no"', OUT],
  valueElse: ['let v = if not admin || n = 0 then "no" else secret', OUT],
  and: ['', `<div>{if admin && n > 0 then ${YES} else ${NO}}</div>`],
  andBack: ['', `<div>{if n > 0 && admin then ${YES} else ${NO}}</div>`],
  brackets: ['', `<div>{if ((n > 0) && ((admin))) then ${YES} else ${NO}}</div>`],
  or: ['', `<div>{if not admin || n = 0 then ${NO} else ${YES}}</div>`],
  orBack: ['', `<div>{if n = 0 || not admin then ${NO} else ${YES}}</div>`],
  not: ['', `<div>{if not (not admin || n = 0) then ${YES} else ${NO}}</div>`],
  nested: ['', `<div>{if admin then <>{if n > 0 then <b>{secret}</b>}</>}${NEXT}</div>`],
  nestedBack: ['', `<div>{if n > 0 then <>{if admin then <b>{secret}</b>}</>}${NEXT}</div>`],
  elifs: ['', `<div>{if not admin then "no" elif n > 0 then secret else "no"}${NEXT}</div>`],
  elifsBack: ['', `<div>{if n = 0 then "no" elif admin then secret else "no"}${NEXT}</div>`],
  match: ['', `<div>{match role with "admin" -> (if n > 0 then secret else "no") | _ -> "no"}${NEXT}</div>`],
  matchBack: ['', `<div>{if n > 0 then (match role with "admin" -> secret | _ -> "no") else "no"}${NEXT}</div>`],
  matchWhen: ['', `<div>{match n with x when x > 0 && admin -> secret | _ -> "no"}${NEXT}</div>`],
  matchPair: ['', `<div>{match role, n with "admin", 1 -> secret | _ -> "no"}${NEXT}</div>`],
  matchPairNot: ['', `<div>{match role, n with "", _ -> "no" | _, 0 -> "no" | _ -> secret}${NEXT}</div>`],
  inText: ['', `<div>{string n + " " + (if admin && n > 0 then secret else "no")}${NEXT}</div>`],
  optional: ['', `<div>{if n > 0 then (secretFor admin |> Option.defaultValue "no") else "no"}${NEXT}</div>`],
  attribute: ['', `<div><b title={if admin && n > 0 then secret else "no"}>x</b>${NEXT}</div>`],
  attributeBack: ['', `<div>{if n > 0 && admin then <b title={secret}>x</b>}${NEXT}</div>`],
  always: ['', `<div>{if admin then <b>{secret}{n}</b>}${NEXT}</div>`],
  handler: [M, `<div>{n}{m}{if admin then <u onClick={fun _ -> m <- secret}>s</u>}${NEXT}</div>`],
  handlerIf: [M, `<div>{n}{m}<u onClick={fun _ -> if admin then m <- secret}>s</u>${NEXT}</div>`],
  handlerElse: [M, `<div>{n}{m}<u onClick={fun _ -> if not admin || n = 0 then m <- "no" else m <- secret}>s</u>${NEXT}</div>`],
  handlerMatch: [M, `<div>{n}{m}<u onClick={fun _ -> match role with "admin" -> m <- secret | _ -> m <- "no"}>s</u>${NEXT}</div>`],
  handlerRow: [M, `<div>{n}{m}{if n >= 0 && admin then <p>{for x in [ 1; 2 ] -> <u key={x} onClick={fun _ -> m <- secret + string x}>t</u>}</p>}${NEXT}</div>`],
  handlerFun: [`${M}\n    let show () = if admin then m <- secret`, `<div>{n}{m}<u onClick={show}>s</u>${NEXT}</div>`],
  local: ['let show = admin && n > 0', `<div>{if show then ${YES} else ${NO}}</div>`],
  localNot: ['let hide = not admin || n = 0', `<div>{if not hide then ${YES} else ${NO}}</div>`],
  localOfLocal: ['let a = admin && n > 0\n    let b = not a\n    let c = not b\n    let v = if c then secret else "no"', OUT],
  chosen: ['', `<div>{if (if admin then n > 0 else false) then ${YES} else ${NO}}</div>`],
  isTrue: ['let show = admin && n > 0\n    let v = if show = true then secret else "no"', OUT],
  role: ['', `<div>{if role = "admin" && n > 0 then secret else "no"}${NEXT}</div>`],
  user: ['', `<div>{match user with Some u -> $"{n} {u.name}" | None -> $"{n} no"}${NEXT}</div>`],
  userIf: ['', `<div>{if user.IsSome then <p>{n}{user.Value.name}</p> else <p>{n}no</p>}${NEXT}</div>`],
  letIn: ['', `<div>{\n        let mine = if admin then secret else "no"\n        if n > 0 then <b>{mine}</b>}${NEXT}</div>`],
  record: ['', `<div>{n}{if n > 0 then <b>{person.name}</b>}{if admin then secret else "no"}${NEXT}</div>`],
  list: ['', `<div>{if n > 0 then (people |> List.map (fun p -> <b>{p.name}</b>)) else []}{if admin then secret else "no"}${NEXT}</div>`],
  rows: ['', `<div>{for p in people do if n > 0 && p.name = "ok" then <b>{p.name}</b>}{if admin then secret else "no"}${NEXT}</div>`],
  child: ['', `<div>{if n > 0 then <Show text={if admin then secret else "no"} />}${NEXT}</div>`],
  childIf: ['', `<div>{if n > 0 && admin then <Show text={secret} />}${NEXT}</div>`],
  childState: ['', `<div>{n}{if admin then <Show text={secret} n={n} />}${NEXT}</div>`],
  permission: ['', `<div><b permission="see">{secret}{n}</b>${NEXT}</div>`],
  permissionIf: ['', `<div>{if n > 0 then <b permission="none|see">{secret}</b>}${NEXT}</div>`],
  permissionChild: ['', `<div><Show permission="see" text={secret} n={n} />${NEXT}</div>`],
  permissionChildIf: ['', `<div>{if n > 0 then <Show permission="see" text={secret} />}${NEXT}</div>`],
  permissionLet: ['let see = isAllowed "see"', `<div>{if see && n > 0 then ${YES} else ${NO}}</div>`],
  childServer: ['', `<div>{if n > 0 then <Mine admin={admin} />}${NEXT}</div>`],
};
const PAGE = (name, [lets, markup]) => `
[<Page "/${name}">]
let Case_${name} () =
    let role = Page.query "role"
    let admin = (role = "admin")
    let secret = "hush-" + "joined"
    let user = if admin then Some { name = "hush-joined"; note = "x" } else None
    let person = { name = "ok"; note = "hush-never" }
    let people = [ person ]
    let n = state (match Page.query "n" with "" -> 0 | s -> int s)
    ${lets}
    ${markup}
`;
const only = process.argv.slice(2);
const names = Object.keys(CASES).filter(n => !only.length || only.includes(n));
const s = await serve(app('secrets', {
  'app/AppSetup.fs': 'module AppSetup\n\nopen Lyn\n\nlet configure (app: LynApp) =\n    Permissions.resolve (fun () -> if Page.query "role" = "admin" then [ "see" ] else [])\n',
  'ui/pages/cases.lynfs': `
type Person = { name: string; note: string }
let secretFor admin = if admin then Some "hush-joined" else None
let Show (text: string) (n: int option) = <i>{text}{defaultArg n 0}</i>
let Mine (admin: bool) =
    let s = secretFor admin
    <i>{defaultArg s "no"}</i>
${names.map(n => PAGE(n, CASES[n])).join('')}`,
}));
const shown = p => p.bare(p.find('[data-pe-id]') || p.find('body > *'));
await Promise.all(names.map(async name => {
  for (const n of [0, 1, 2]) {
    const g = await ask(s, `/${name}?n=${n}`);
    check(g.status === 200 && !g.text.includes('hush'), `${name}: nothing for a guest (n = ${n})`, g.status + ' ' + (g.text.match(/.{0,120}hush.{0,60}/s)?.[0] || g.text.match(/<title>.*/)?.[0]));
  }
  for (const role of ['', 'admin']) {
    const p = await open(s, `/${name}?role=${role}&n=0`);
    let seen = false;
    for (const n of [0, 1, 2, 0]) {
      const want = await open(s, `/${name}?role=${role}&n=${n}`);
      const u = p.find('u'); // (what its handler did before is still there)
      if (!u) same(shown(p), shown(want), `${name}: ${role || 'guest'}, n = ${n}`);
      if (u) { await p.click(u); if (/hush-joined/.test(p.find('body > *').textContent)) seen = true; if (want.find('u')) await want.click('u'); same(shown(p), shown(want), `${name}: ${role || 'guest'}, handler, n = ${n}`); }
      if (/hush-joined/.test(shown(p))) seen = true;
      want.close();
      if (p.find('button')) await p.click('button');
    }
    same(p.errors, [], `${name}: no errors for ${role || 'a guest'}`);
    check(!p.html.includes('hush-never'), `${name}: a field that nothing shows isn't in the page`);
    check(seen === (role === 'admin'), `${name}: ${role ? 'an admin sees it' : 'a guest never sees it'}`);
    p.close();
  }
}));
await s.stop();
done(`secrets (${names.length} cases)`);
