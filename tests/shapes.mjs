// The `shapes` blocks of lyn-php's docs/studio-api.md (tests/studio-api.shapes, copied from it): what each Studio and
// Admin action answers, names and types. studio.mjs and admin.mjs compare every 200 answer with them.
//
// `name: type`; `name?` may be missing; `A|B` is one of both; `[T]` is a list; `{<name>: T}` is an object with any
// names; `"text"` is that text.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export function parse(text) {
  const out = {};
  const starts = [...text.matchAll(/^([a-z][\w/-]*) = /gm)];
  starts.forEach((m, i) => {
    const end = i + 1 < starts.length ? starts[i + 1].index : text.length;
    const tokens = text.slice(m.index + m[0].length, end).match(/"[^"]*"|<\w+>|\w+\??|[{}[\]|:,]|\S/g) || [];
    let at = 0;
    const next = () => tokens[at++];
    const peek = () => tokens[at];
    const expect = t => { if (next() !== t) throw new Error(`${m[1]}: ${t} expected at token ${at}`); };
    const union = () => { const u = [one()]; while (peek() === '|') { next(); u.push(one()); } return u; };
    const one = () => {
      const t = next();
      if (t === '[') { const u = union(); expect(']'); return { list: u }; }
      if (t === '{') {
        const fields = {};
        let any = null;
        while (peek() !== '}') {
          const name = next();
          expect(':');
          const u = union();
          if (name.startsWith('<')) any = u;
          else fields[name.replace(/\?$/, '')] = { u, optional: name.endsWith('?') };
          if (peek() === ',') next();
        }
        next();
        return { fields, any };
      }
      if (t === undefined || /^[{}[\]|:,]$/.test(t)) throw new Error(`${m[1]}: a type expected at token ${at}`);
      return { word: t };
    };
    if (out[m[1]]) throw new Error(`${m[1]} is there twice`);
    out[m[1]] = union();
    if (at !== tokens.length) throw new Error(`${m[1]}: left over: ${tokens.slice(at).join(' ')}`);
  });
  return out;
}

const words = {
  string: v => typeof v === 'string', number: v => typeof v === 'number', bool: v => typeof v === 'boolean',
  null: v => v === null, any: () => true, true: v => v === true, false: v => v === false,
};

/** What in `value` doesn't fit `u` (a union), as "where: why"; [] when it fits */
export function problems(value, u, where = '') {
  let best = null;
  for (const s of u) {
    const p = fits(value, s, where);
    if (p.length === 0) return [];
    if (best === null || p.length < best.length) best = p;
  }
  return best;
}

function fits(value, s, where) {
  if (s.word !== undefined) {
    if (s.word.startsWith('"')) return value === s.word.slice(1, -1) ? [] : [`${where}: ${JSON.stringify(value)} isn't ${s.word}`];
    const w = words[s.word];
    if (!w) return [`${where}: the contract's type ${s.word} is unknown`];
    return w(value) ? [] : [`${where}: ${JSON.stringify(value)?.slice(0, 60)} isn't ${s.word}`];
  }
  if (s.list) {
    if (!Array.isArray(value)) return [`${where}: not a list`];
    return value.flatMap((v, i) => i < 50 ? problems(v, s.list, `${where}[]`) : []).filter((p, i, all) => all.indexOf(p) === i);
  }
  // an object; an empty map may be [] (PHP's json_encode([]))
  if (Array.isArray(value) && value.length === 0 && s.any && Object.keys(s.fields).length === 0) return [];
  if (value === null || typeof value !== 'object' || Array.isArray(value)) return [`${where}: not an object`];
  const out = [];
  for (const [name, f] of Object.entries(s.fields)) {
    if (!(name in value)) { if (!f.optional) out.push(`${where}.${name}: missing`); continue; }
    out.push(...problems(value[name], f.u, `${where}.${name}`));
  }
  for (const name of Object.keys(value)) {
    if (name in s.fields) continue;
    if (s.any) out.push(...problems(value[name], s.any, `${where}.${name}`));
    else out.push(`${where}.${name}: not in the contract`);
  }
  return out;
}

export const SHAPES = parse(fs.readFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), 'studio-api.shapes'), 'utf8'));
