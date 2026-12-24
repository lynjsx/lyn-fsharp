/*
 * Lyn runtime module: fsharp. What F#'s library does and JavaScript's doesn't, with F#'s results: whole numbers of 32
 * and 64 bits, decimals, the text of a float, equality and order by content. Compiled browser code calls it as __fs
 * (see src/lynfs/Table.fs).
 *
 * How values are here: a list, array, sequence, set or tuple is an array; a Map an array of [key, value] in the order
 * of its keys; a record an object with its fields; None is null and Some x is x; a union whose cases have no fields is
 * the case's name, any other { case: 'Circle', radius: 2 }; an int64 a number, or its digits as text where a number
 * would round it; a decimal its digits as text.
 */
__lyn.extend('fsharp', ({ global, lyn, php, modules, raw }) => {
  const has = (o, k) => Object.prototype.hasOwnProperty.call(o, k);

  class FsError extends Error {
    constructor(name, message) { super(message === null || message === undefined ? '' : message); this.name = name; }
  }
  const raise = (name, message) => { throw new FsError(name, message); };
  const fail = (message) => raise('Failure', message);
  const argument = (message) => raise('ArgumentException', message);
  const none = () => raise('KeyNotFoundException', 'An index satisfying the predicate was not found in the collection.');
  const empty = () => argument('The input sequence was empty.');

  // --- whole numbers
  const zero = () => raise('DivideByZeroException', 'Attempted to divide by zero.');
  const over = () => raise('OverflowException', 'Arithmetic operation resulted in an overflow.');
  const idiv = (a, b) => (b === 0 ? zero() : a === -2147483648 && b === -1 ? over() : (a / b) | 0);
  const irem = (a, b) => (b === 0 ? zero() : (a % b) | 0);
  const big = (v) => BigInt(v);
  const small = (b) => { const w = BigInt.asIntN(64, b); const n = Number(w); return Number.isSafeInteger(n) ? n : w.toString(); };
  function ln(op, a, b) {
    if (typeof a === 'number' && typeof b === 'number') {
      if (op === '+' || op === '-' || op === '*') {
        const n = op === '+' ? a + b : op === '-' ? a - b : a * b;
        if (Number.isSafeInteger(n)) return n === 0 ? 0 : n;
      } else if (b !== 0) {
        const n = op === '/' ? Math.trunc(a / b) : a % b;
        return n === 0 ? 0 : n;
      }
    }
    const x = big(a);
    const y = big(b);
    if (op === '+') return small(x + y);
    if (op === '-') return small(x - y);
    if (op === '*') return small(x * y);
    if (y === 0n) zero();
    return small(op === '/' ? x / y : x % y);
  }
  const lcmp = (a, b) => {
    if (typeof a === 'number' && typeof b === 'number') return a < b ? -1 : a > b ? 1 : 0;
    const x = big(a);
    const y = big(b);
    return x < y ? -1 : x > y ? 1 : 0;
  };
  const labs = (a) => (lcmp(a, 0) < 0 ? ln('-', 0, a) : a);
  const iabs = (a) => (a === -2147483648 ? raise('OverflowException', 'Negating the minimum value of a twos complement number is invalid.') : Math.abs(a));
  const l2i = (a) => Number(BigInt.asIntN(32, big(a)));
  const d2i = (d) => (Number.isNaN(d) ? 0 : d >= 2147483647 ? 2147483647 : d <= -2147483648 ? -2147483648 : Math.trunc(d) | 0);
  const d2l = (d) => (Number.isNaN(d) ? 0 : d >= 9223372036854775807 ? '9223372036854775807' : d <= -9223372036854775808 ? '-9223372036854775808' : small(BigInt(Math.trunc(d))));
  const num = (v) => (typeof v === 'string' ? Number(v) : v);
  const ipow = (a, n) => { if (n < 0) return idiv(1, ipow(a, -n)); let r = 1; for (let i = 0; i < n && r !== 0 && a !== 1; i++) { r *= a; if (r > 2147483647 || r < -2147483648) raise('OverflowException', 'Arithmetic operation resulted in an overflow.'); } return r; };

  // --- decimals: digits as text, as .NET keeps them (1.10 stays 1.10)
  const cut = (s) => { const neg = s[0] === '-'; const t = neg ? s.slice(1) : s; const i = t.indexOf('.'); const digits = i < 0 ? t : t.slice(0, i) + t.slice(i + 1); return { n: BigInt(digits) * (neg ? -1n : 1n), e: i < 0 ? 0 : t.length - i - 1 }; };
  const ten = (n) => 10n ** BigInt(n);
  const paste = (n, e) => {
    const neg = n < 0n;
    let t = (neg ? -n : n).toString();
    if (e > 0) { t = t.padStart(e + 1, '0'); t = t.slice(0, t.length - e) + '.' + t.slice(t.length - e); }
    return (neg ? '-' : '') + t;
  };
  const LIMIT = (1n << 96n) - 1n;
  const half = (n, d) => { const neg = (n < 0n) !== (d < 0n); const a = n < 0n ? -n : n; const b = d < 0n ? -d : d; let q = a / b; const r = (a % b) * 2n; if (r > b || (r === b && q % 2n === 1n)) q += 1n; return neg ? -q : q; };
  const fit = (n, e) => {
    while ((e > 28 || (n < 0n ? -n : n) > LIMIT) && e > 0) { n = half(n, 10n); e--; }
    if ((n < 0n ? -n : n) > LIMIT) raise('OverflowException', 'Value was either too large or too small for a Decimal.');
    return paste(n, e);
  };
  function dec(op, a, b) {
    const x = cut(a);
    const y = cut(b);
    if (op === '*') return fit(x.n * y.n, x.e + y.e);
    const e = Math.max(x.e, y.e);
    const p = x.n * ten(e - x.e);
    const q = y.n * ten(e - y.e);
    if (op === '+') return fit(p + q, e);
    if (op === '-') return fit(p - q, e);
    if (q === 0n) zero();
    if (op === '%') return fit(p % q, e);
    // As exact as it goes, and no digits more than are needed; never fewer than the difference of the scales
    let s = Math.max(0, x.e - y.e);
    for (; s < 28 && (x.n * ten(s + y.e)) % (y.n * ten(x.e)) !== 0n; s++);
    let r = half(x.n * ten(s + y.e), y.n * ten(x.e));
    while ((r < 0n ? -r : r) > LIMIT && s > 0) { s--; r = half(x.n * ten(s + y.e), y.n * ten(x.e)); }
    return fit(r, s);
  }
  const mcmp = (a, b) => { const x = cut(a); const y = cut(b); const e = Math.max(x.e, y.e); const p = x.n * ten(e - x.e); const q = y.n * ten(e - y.e); return p < q ? -1 : p > q ? 1 : 0; };
  const mneg = (a) => (cut(a).n === 0n ? a : a[0] === '-' ? a.slice(1) : '-' + a);
  const mround = (a, places, away) => {
    const x = cut(a);
    const e = places || 0;
    if (x.e <= e) return a;
    const d = ten(x.e - e);
    let n = half(x.n, d);
    if (away && ((x.n < 0n ? -x.n : x.n) % d) * 2n === d) { const t = x.n / d; n = x.n < 0n ? t - 1n : t + 1n; }
    return paste(n, e);
  };
  const mfloor = (a, up) => { const x = cut(a); const d = ten(x.e); let q = x.n / d; if (x.n % d !== 0n) { if (x.n < 0n && !up) q -= 1n; if (x.n > 0n && up) q += 1n; } return q.toString(); };
  const mtrunc = (a) => { const x = cut(a); return (x.n / ten(x.e)).toString(); };
  const m2l = (a) => { const x = cut(a); return small(x.n / ten(x.e)); };
  const m2i = (a) => { const n = m2l(a); return typeof n === 'number' && n === (n | 0) ? n : raise('OverflowException', 'Value was either too large or too small for an Int32.'); };
  /** A float as the decimal that .NET makes of it: 15 digits. */
  const d2m = (d) => { if (!Number.isFinite(d) || Math.abs(d) >= 7.9228162514264338e28) raise('OverflowException', 'Value was either too large or too small for a Decimal.'); if (d === 0) return '0'; const p = Number(d.toPrecision(15)); const t = plain(p); return t.includes('.') ? t.replace(/\.?0+$/, '') : t; };
  /** The digits of a number without an exponent. */
  const plain = (d) => {
    const [m, e] = d.toExponential().split('e');
    const neg = m[0] === '-';
    const digits = m.replace('-', '').replace('.', '');
    const at = Number(e) + 1;
    const t = at <= 0 ? '0.' + '0'.repeat(-at) + digits : at >= digits.length ? digits + '0'.repeat(at - digits.length) : digits.slice(0, at) + '.' + digits.slice(at);
    return (neg ? '-' : '') + t;
  };

  // --- text of numbers
  /** A float as .NET 11 writes it: 3, 0.1, 1E+17. */
  function d(v) {
    if (typeof v === 'string') return v; // NaN and Infinity, which JSON has as text
    if (Number.isNaN(v)) return 'NaN';
    if (v === Infinity) return 'Infinity';
    if (v === -Infinity) return '-Infinity';
    if (v === 0) return Object.is(v, -0) ? '-0' : '0';
    const [m, e] = v.toExponential().split('e');
    const n = Number(e);
    if (n >= -4 && n < 17) return plain(v);
    return m + 'E' + (n < 0 ? '-' : '+') + String(Math.abs(n)).padStart(2, '0');
  }
  const show = (v) => (v === null || v === undefined ? null : d(v));
  /** The exact digits of a number: what rounding to places needs. */
  const exact = (v) => {
    if (typeof v === 'string') return cut(v);
    if (Number.isInteger(v)) return { n: BigInt(v), e: 0 };
    let e = 0;
    let x = v;
    while (!Number.isInteger(x) && e < 1100) { x *= 2; e++; }
    return { n: BigInt(x) * 5n ** BigInt(e), e };
  };
  /** With so many digits behind the point; half goes away from zero. */
  const fixed = (v, places) => {
    if (typeof v === 'number' && !Number.isFinite(v)) return d(v);
    const x = exact(v);
    let n = x.n < 0n ? -x.n : x.n;
    if (x.e > places) { const t = ten(x.e - places); const r = n % t; n /= t; if (r * 2n >= t) n += 1n; } else n *= ten(places - x.e);
    const t = paste(n, places);
    return (x.n < 0n && n !== 0n ? '-' : typeof v === 'number' && (Object.is(v, -0) || (v < 0)) && n === 0n ? '-' : '') + t;
  };
  const grouped = (t) => { const [a, b] = t.replace('-', '').split('.'); return (t[0] === '-' ? '-' : '') + a.replace(/\B(?=(\d{3})+(?!\d))/g, ',') + (b === undefined ? '' : '.' + b); };
  /** x.ToString("N2") and its like. */
  function format(v, f, kind) {
    if (v === null || v === undefined) return '';
    const m = /^([NnFfDdPpXx])(\d{0,2})$/.exec(f);
    if (m) {
      const c = m[1].toUpperCase();
      const n = m[2] === '' ? -1 : Number(m[2]);
      if (typeof v === 'number' && !Number.isFinite(v)) return d(v);
      const minus = (t) => (/^-[0.,]*$/.test(t) && c !== 'F' ? t.slice(1) : t);
      if (c === 'F') return fixed(v, n < 0 ? 2 : n);
      if (c === 'N') return minus(grouped(fixed(v, n < 0 ? 2 : n)));
      if (c === 'P') { const x = exact(v); return minus(grouped(fixed(paste(x.n * 100n, x.e), n < 0 ? 2 : n))) + ' %'; }
      if (c === 'D' && (kind === 'I' || kind === 'J')) { const t = String(v); return t[0] === '-' ? '-' + t.slice(1).padStart(n, '0') : t.padStart(n, '0'); }
      if (c === 'X' && kind === 'I') { const t = (v >>> 0).toString(16).padStart(n, '0'); return m[1] === 'X' ? t.toUpperCase() : t; }
    }
    const p = /^(#,##0|#,0|#,##|0+)(?:\.(0*)(#*))?$/.exec(f);
    if (!p) throw new FsError('FormatException', 'The browser doesn\'t know the format ' + f);
    const min = (p[2] || '').length;
    let t = fixed(v, min + (p[3] || '').length);
    if (p[3]) { let i = t.length; while (i > t.indexOf('.') + 1 + min && t[i - 1] === '0') i--; if (t[i - 1] === '.') i--; t = t.slice(0, i); }
    if (/^-[0.]*$/.test(t)) t = t.slice(1);
    if (p[1][0] === '#') return p[1] === '#,##' && /^0(\.|$)/.test(t) ? grouped(t).slice(1) : grouped(t);
    const neg = t[0] === '-';
    const [a, b] = (neg ? t.slice(1) : t).split('.');
    return (neg ? '-' : '') + a.padStart(p[1].length, '0') + (b === undefined ? '' : '.' + b);
  }
  /** One part of sprintf: %5.2f, %-8s, %03d. */
  function pad(t, flags, width) {
    if (!width || t.length >= width) return t;
    if (flags.includes('-')) return t.padEnd(width);
    if (flags.includes('0') && /^[-+]?\d/.test(t)) { const sign = /^[-+]/.test(t) ? t[0] : ''; return sign + t.slice(sign.length).padStart(width - sign.length, '0'); }
    return t.padStart(width);
  }
  const signed = (t, flags) => (flags.includes('+') && t[0] !== '-' ? '+' + t : t);
  const round = (x, places, away) => {
    if (!Number.isFinite(x)) return x;
    if (places) {
      // (.NET multiplies, rounds and divides)
      const p = 10 ** places;
      return Math.abs(x) < 1e16 ? round(x * p, 0, away) / p : x;
    }
    const f = Math.floor(x);
    const r = x - f;
    const n = r < 0.5 ? f : r > 0.5 ? f + 1 : away ? (x < 0 ? f : f + 1) : f % 2 === 0 ? f : f + 1;
    return n === 0 && (x < 0 || Object.is(x, -0)) ? -0 : n;
  };

  // --- text
  const isSpace = (c) => /[\s\u0085]/.test(c) && c !== '\ufeff';
  const blank = (s) => { if (s === null || s === undefined) return true; for (const c of s) if (!isSpace(c)) return false; return true; };
  const within = (cs) => (cs === undefined || cs.length === 0 ? isSpace : (c) => cs.includes(c));
  const trimStart = (s, cs) => { const f = within(cs); let i = 0; while (i < s.length && f(s[i])) i++; return s.slice(i); };
  const trimEnd = (s, cs) => { const f = within(cs); let i = s.length; while (i > 0 && f(s[i - 1])) i--; return s.slice(0, i); };
  const outside = () => raise('ArgumentOutOfRangeException', 'Index was out of range. Must be non-negative and less than the size of the collection. (Parameter \'index\')');
  const charAt = (s, i) => (i >= 0 && i < s.length ? s[i] : raise('IndexOutOfRangeException', 'Index was outside the bounds of the array.'));
  const sub = (s, a, n) => {
    if (a < 0 || a > s.length) raise('ArgumentOutOfRangeException', 'startIndex cannot be larger than length of string. (Parameter \'startIndex\')');
    if (n !== undefined && (n < 0 || a + n > s.length)) raise('ArgumentOutOfRangeException', 'Index and length must refer to a location within the string. (Parameter \'length\')');
    return n === undefined ? s.slice(a) : s.slice(a, a + n);
  };
  /** s[a..b]: what is outside is left out. */
  const slice = (s, a, b) => { const from = Math.max(0, a ?? 0); const to = b === null || b === undefined ? s.length : Math.min(s.length, b + 1); return from >= to ? s.slice(0, 0) : s.slice(from, to); };
  const replace = (s, a, b) => (a === '' ? argument('String cannot be of zero length. (Parameter \'oldValue\')') : s.split(a).join(b ?? ''));
  function split(s, by, options, count) {
    let parts = [];
    const list = (Array.isArray(by) ? by : [by]).filter((x) => x !== '');
    let from = 0;
    if (Array.isArray(by) && by.length === 0) { parts = s.split(/[\s\u0085]/); } else {
      for (let i = 0; i < s.length;) {
        const x = count && parts.length >= count - 1 ? undefined : list.find((y) => s.startsWith(y, i));
        if (x === undefined) { i++; continue; }
        parts.push(s.slice(from, i));
        i += x.length;
        from = i;
      }
      parts.push(s.slice(from));
    }
    if (options & 2) parts = parts.map((x) => trimStart(trimEnd(x)));
    return options & 1 ? parts.filter((x) => x !== '') : parts;
  }
  const one = (c, up) => (up.length === 1 ? up : c);
  const upper = (s) => { let r = ''; for (const c of s) r += c.toUpperCase().length === c.length ? c.toUpperCase() : c; return r; };
  const lower = (s) => { let r = ''; for (const c of s) r += c.toLowerCase().length === c.length ? c.toLowerCase() : c; return r; };
  const bad = (s) => raise('FormatException', 'The input string \'' + s + '\' was not in a correct format.');
  const whole = (s) => { const t = trimStart(trimEnd(s ?? '')); return /^[+-]?\d+$/.test(t) ? BigInt(t[0] === '+' ? t.slice(1) : t) : null; };
  const toInt = (s) => { const n = whole(s); if (n === null) bad(s); return n === BigInt.asIntN(32, n) ? Number(n) : raise('OverflowException', 'Value was either too large or too small for an Int32.'); };
  const toLong = (s) => { const n = whole(s); if (n === null) bad(s); return n === BigInt.asIntN(64, n) ? small(n) : raise('OverflowException', 'Value was either too large or too small for an Int64.'); };
  const FLOAT = /^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/;
  const toFloat = (s) => { const t = trimStart(trimEnd(s ?? '')); return FLOAT.test(t) ? Number(t) : /^nan$/i.test(t) ? NaN : /^[+-]?infinity$/i.test(t) ? (t[0] === '-' ? -Infinity : Infinity) : bad(s); };
  const toDecimal = (s) => { const t = trimStart(trimEnd(s ?? '')).replace(/^\+/, ''); if (!/^-?(\d+\.?\d*|\.\d+)$/.test(t)) bad(s); const x = cut(t); return fit(x.n, x.e); };
  const may = (f) => (s) => { try { return f(s); } catch (_) { return null; } };
  const isLetter = (c) => /^\p{L}$/u.test(c);
  const isDigit = (c) => /^\p{Nd}$/u.test(c);

  // --- by content
  function eq(a, b) {
    if (a === b) return true;
    if (a === null || a === undefined || b === null || b === undefined) return (a ?? null) === (b ?? null);
    if (typeof a !== 'object' || typeof b !== 'object') return false;
    if (Array.isArray(a) !== Array.isArray(b)) return false;
    if (Array.isArray(a)) return a.length === b.length && a.every((x, i) => eq(x, b[i]));
    const k = Object.keys(a);
    return k.length === Object.keys(b).length && k.every((x) => has(b, x) && eq(a[x], b[x]));
  }

  // --- order
  const order = (a, b) => (a === b ? 0 : a < b ? -1 : a > b ? 1 : Number.isNaN(a) ? (Number.isNaN(b) ? 0 : -1) : Number.isNaN(b) ? 1 : 0);
  const by = (names) => (a, b) => order(names.indexOf(a), names.indexOf(b));
  const byOption = (c) => (a, b) => { const x = a === null || a === undefined; const y = b === null || b === undefined; return x || y ? (x === y ? 0 : x ? -1 : 1) : c(a, b); };
  const byTuple = (cs) => (a, b) => { for (let i = 0; i < cs.length; i++) { const r = cs[i](a[i], b[i]); if (r !== 0) return r; } return 0; };
  const byFields = (cs) => (a, b) => { for (const [k, c] of cs) { const r = c(a[k], b[k]); if (r !== 0) return r; } return 0; };
  const byList = (c) => (a, b) => { for (let i = 0; i < a.length && i < b.length; i++) { const r = c(a[i], b[i]); if (r !== 0) return r; } return order(a.length, b.length); };
  /** Arrays: the shorter one comes first. */
  const byArray = (c) => (a, b) => (a.length !== b.length ? order(a.length, b.length) : byList(c)(a, b));
  const sorted = (list, c, down) => list.slice().sort(down ? (a, b) => c(b, a) : c);
  const sortedBy = (list, f, c, down) => list.map((x) => [f(x), x]).sort(down ? (a, b) => c(b[0], a[0]) : (a, b) => c(a[0], b[0])).map((x) => x[1]);
  function best(list, f, c, sign) {
    if (list.length === 0) empty();
    let b = list[0];
    let kb = f ? f(b) : b;
    for (let i = 1; i < list.length; i++) { const k = f ? f(list[i]) : list[i]; if (c(k, kb) * sign > 0) { b = list[i]; kb = k; } }
    return b;
  }

  // --- lists
  const index = (list, x) => (x === null || typeof x !== 'object' ? list.indexOf(x) : list.findIndex((y) => eq(x, y)));
  const at = (list, i) => (i >= 0 && i < list.length ? list[i] : raise('IndexOutOfRangeException', 'Index was outside the bounds of the array.'));
  const item = (list, i) => (i >= 0 && i < list.length ? list[i] : argument('The index was outside the range of elements in the list. (Parameter \'n\')'));
  const range = (a, s, b) => { if (s === 0) argument('The step of a range cannot be zero. (Parameter \'step\')'); const out = []; if (s > 0) for (let i = a; i <= b; i += s) out.push(i); else for (let i = a; i >= b; i += s) out.push(i); return out; };
  const chars = (a, b) => range(a.charCodeAt(0), 1, b.charCodeAt(0)).map((c) => String.fromCharCode(c));
  const head = (list) => (list.length ? list[0] : empty());
  const last = (list) => (list.length ? list[list.length - 1] : empty());
  const tail = (list) => (list.length ? list.slice(1) : empty());
  const find = (list, f) => { for (const x of list) if (f(x)) return x; return none(); };
  const tryFind = (list, f) => { for (const x of list) if (f(x)) return x; return null; };
  const findIndex = (list, f) => { const i = list.findIndex((x) => f(x)); return i < 0 ? none() : i; };
  const tryFindIndex = (list, f) => { const i = list.findIndex((x) => f(x)); return i < 0 ? null : i; };
  const findBack = (list, f) => { for (let i = list.length - 1; i >= 0; i--) if (f(list[i])) return list[i]; return null; };
  const pick = (list, f) => { for (const x of list) { const y = f(x); if (y !== null && y !== undefined) return y; } return null; };
  const choose = (list, f) => list.map((x) => f(x)).filter((x) => x !== null && x !== undefined);
  const exactlyOne = (list) => (list.length === 1 ? list[0] : list.length ? argument('The input sequence contains more than one element. (Parameter \'source\')') : empty());
  const take = (list, n, all) => (n > list.length && all ? raise('InvalidOperationException', 'The input sequence has an insufficient number of elements.') : n < 0 ? (all ? argument('The input must be non-negative. (Parameter \'count\')') : []) : list.slice(0, n));
  const skip = (list, n) => (n > list.length ? argument('The input sequence has an insufficient number of elements. (Parameter \'count\')') : list.slice(Math.max(0, n)));
  const takeWhile = (list, f) => { const i = list.findIndex((x) => !f(x)); return i < 0 ? list.slice() : list.slice(0, i); };
  const skipWhile = (list, f) => { const i = list.findIndex((x) => !f(x)); return i < 0 ? [] : list.slice(i); };
  const same = (a, b) => { if (a.length !== b.length) argument('The lists had different lengths.'); };
  const zip = (a, b, f, strict) => { if (strict) same(a, b); const out = []; for (let i = 0; i < a.length && i < b.length; i++) out.push(f ? f(a[i], b[i]) : [a[i], b[i]]); return out; };
  const chunk = (list, n) => { if (n < 1) argument('The input must be positive.'); const out = []; for (let i = 0; i < list.length; i += n) out.push(list.slice(i, i + n)); return out; };
  const windowed = (list, n) => { const out = []; for (let i = 0; i + n <= list.length; i++) out.push(list.slice(i, i + n)); return out; };
  const fold = (list, start, f) => { let a = start; for (const x of list) a = f(a, x); return a; };
  const foldBack = (list, start, f) => { let a = start; for (let i = list.length - 1; i >= 0; i--) a = f(list[i], a); return a; };
  const scan = (list, start, f) => { const out = [start]; for (const x of list) out.push(f(out[out.length - 1], x)); return out; };
  const reduce = (list, f) => (list.length ? fold(list.slice(1), list[0], f) : empty());
  const add = (kind) => (kind === 'J' ? (a, b) => ln('+', a, b) : kind === 'I' ? (a, b) => (a + b) | 0 : kind === 'M' ? (a, b) => dec('+', a, b) : (a, b) => a + b);
  const sum = (list, f, kind) => fold(f ? list.map((x) => f(x)) : list, kind === 'M' ? '0' : kind === 'S' ? '' : 0, add(kind));
  const average = (list, f, kind) => (list.length === 0 ? empty() : kind === 'M' ? dec('/', sum(list, f, kind), String(list.length)) : sum(list, f, kind) / list.length);
  const init = (n, f) => { if (n < 0) argument('The input must be non-negative. (Parameter \'count\')'); const out = []; for (let i = 0; i < n; i++) out.push(f(i)); return out; };
  const collect = (list, f) => { const out = []; for (const x of list) for (const y of f(x)) out.push(y); return out; };
  function distinct(list, f) {
    const seen = new Set();
    const others = [];
    const out = [];
    for (const x of list) {
      const k = f ? f(x) : x;
      if (k === null || typeof k !== 'object') { if (seen.has(k)) continue; seen.add(k); } else { if (index(others, k) >= 0) continue; others.push(k); }
      out.push(x);
    }
    return out;
  }
  function groupBy(list, f) {
    const out = [];
    for (const x of list) { const k = f(x); const g = out.find((y) => eq(y[0], k)); if (g) g[1].push(x); else out.push([k, [x]]); }
    return out;
  }
  const countBy = (list, f) => groupBy(list, f).map((x) => [x[0], x[1].length]);
  const partition = (list, f) => [list.filter((x) => f(x)), list.filter((x) => !f(x))];
  const splitAt = (list, n) => [take(list, n, true), list.slice(n)];
  const except = (list, no) => distinct(list).filter((x) => index(no, x) < 0);
  const updateAt = (list, i, x) => { at(list, i); const l = list.slice(); l[i] = x; return l; };
  const removeAt = (list, i) => { at(list, i); return list.filter((_, j) => j !== i); };
  const insertAt = (list, i, x) => { if (i < 0 || i > list.length) outside(); return list.slice(0, i).concat([x], list.slice(i)); };
  const each = (list, f) => { for (const x of list) f(x); };
  const eachi = (list, f) => { list.forEach((x, i) => f(i, x)); };

  // --- sets and maps, in order
  const set = (list, c) => { const l = sorted(list, c); return l.filter((x, i) => i === 0 || c(l[i - 1], x) !== 0); };
  const mfind = (m, k) => m.findIndex((x) => eq(x[0], k));
  const mtry = (m, k) => { const i = mfind(m, k); return i < 0 ? null : m[i][1]; };
  const mget = (m, k) => { const i = mfind(m, k); return i < 0 ? raise('KeyNotFoundException', 'The given key was not present in the dictionary.') : m[i][1]; };
  const map = (pairs, c) => { const out = []; for (const [k, v] of pairs) { const i = mfind(out, k); if (i < 0) out.push([k, v]); else out[i] = [k, v]; } return out.sort((a, b) => c(a[0], b[0])); };
  const mput = (m, k, v, c) => map(m.concat([[k, v]]), c);
  const mchange = (m, k, f, c) => { const v = f(mtry(m, k)); return v === null || v === undefined ? m.filter((x) => !eq(x[0], k)) : mput(m, k, v, c); };

  // --- records and more
  const some = (x, f) => (x === null || x === undefined ? null : f(x));
  const orElse = (x, f) => (x === null || x === undefined ? f() : x);
  const sure = (x) => (x === null || x === undefined ? argument('The option value was None (Parameter \'option\')') : x);
  /** A map as the object that style={...} and class={...} read. */
  const object = (m) => (Array.isArray(m) ? Object.fromEntries(m.map((x) => [String(x[0]), x[1]])) : m);
  const once = (f) => { let v; let done = false; return () => { if (!done) { v = f(); done = true; } return v; }; };

  // --- HTML that the server made or that is trusted: { $h: '<b>...</b>' }
  const nodes = new WeakMap();
  function node(v) {
    if (v === null || v === undefined || typeof v !== 'object') return v;
    if (Array.isArray(v)) return v.map(node);
    if (!has(v, '$h')) return v;
    const key = raw(v);
    let made = nodes.get(key);
    if (!made) {
      const t = document.createElement('template');
      t.innerHTML = v.$h;
      made = Array.from(t.content.childNodes);
      nodes.set(key, made);
      if (v.$h.includes('data-pe-id')) queueMicrotask(() => lyn.hydrateAll());
    }
    return made;
  }
  const html = (v) => (v === null || v === undefined ? '' : v.$h);

  // --- errors
  const problems = (e) => { const x = e.data; return (x && (x.errors || (x.data && x.data.errors))) || null; };
  const fieldErrors = (e) => {
    const f = problems(e) || {};
    return Object.keys(f).sort().map((k) => [k, String(Array.isArray(f[k]) ? f[k][0] : f[k])]);
  };
  const refuse = (status, message) => { const e = new FsError('HttpError', message); e.status = status; throw e; };

  // --- call(): JSON as F#'s values. A type is "s" text, "i" int, "l" int64, "n" float, "m" decimal, "b" bool,
  // ["?", type] an option, ["a", type] a list, ["p", type] a Map with texts as keys, ["t", types], ["e", cases] or { field: type }
  const convert = (v, t, at) => {
    const no = () => { throw new TypeError('The answer of call() isn\'t what was expected: ' + (at || 'the value') + ' is ' + (v === undefined ? 'missing' : v === null ? 'null' : Array.isArray(v) ? 'a list' : typeof v)); };
    if (t[0] === '?') return v === null || v === undefined ? null : convert(v, t[1], at);
    if (t === 's') return typeof v === 'string' ? v : no();
    if (t === 'i') return Number.isInteger(v) && v === (v | 0) ? v : no();
    if (t === 'l') return Number.isSafeInteger(v) ? v : typeof v === 'string' && /^-?\d+$/.test(v) ? small(BigInt(v)) : no();
    if (t === 'n') return typeof v === 'number' ? v : no();
    if (t === 'm') return typeof v === 'number' ? d2m(v) : typeof v === 'string' && /^-?\d+(\.\d+)?$/.test(v) ? v : no();
    if (t === 'b') return typeof v === 'boolean' ? v : no();
    if (t[0] === 'e') return t[1].includes(v) ? v : no();
    if (v === null || typeof v !== 'object') return no();
    if (t[0] === 'a') return Array.isArray(v) ? v.map((x, i) => convert(x, t[1], (at || '') + '[' + i + ']')) : no();
    if (t[0] === 't') return Array.isArray(v) && v.length === t[1].length ? v.map((x, i) => convert(x, t[1][i], (at || '') + '[' + i + ']')) : no();
    if (t[0] === 'p') return Array.isArray(v) ? no() : Object.keys(v).sort(order).map((k) => [k, convert(v[k], t[1], k)]);
    if (Array.isArray(v)) return no();
    const out = {};
    for (const k of Object.keys(t)) out[k] = convert(v[k], t[k], (at ? at + '.' : '') + k);
    return out;
  };
  const answers = new WeakMap();
  /** An answer as the F# type; None, and a line in the console, when it is something else. */
  const typed = (v, t) => {
    if (v === null || v === undefined) return null;
    const key = typeof v === 'object' ? raw(v) : v;
    if (typeof key === 'object' && answers.has(key)) return answers.get(key);
    let out = null;
    try { out = convert(key, t, ''); } catch (e) { console.error('[Lyn] ' + e.message); }
    if (typeof key === 'object') answers.set(key, out);
    return out;
  };
  /** What send() sends: a Map with texts as its keys is an object there. */
  const outgoing = (v) => (Array.isArray(v) && v.length > 0 && v.every((x) => Array.isArray(x) && x.length === 2 && typeof x[0] === 'string') ? Object.fromEntries(v.map((x) => [x[0], x[1]])) : v);

  // --- the page
  const mounted = (el) => ({ type: 'mount', target: el, currentTarget: el, preventDefault() {}, stopPropagation() {} });
  const form = (e) => {
    const f = e.target && e.target.closest ? e.target.closest('form') : null;
    if (!f) return [];
    const out = [];
    for (const [k, v] of new FormData(f)) if (typeof v === 'string') { const i = mfind(out, k); if (i < 0) out.push([k, v]); else out[i][1] = v; }
    return out.sort((a, b) => order(a[0], b[0]));
  };
  const drag = (e, text) => { if (e.dataTransfer) { e.dataTransfer.setData('text/plain', text); e.dataTransfer.effectAllowed = 'move'; } };
  const dragged = (e) => (e.dataTransfer ? e.dataTransfer.getData('text/plain') : '');
  const go = (path, reload) => {
    const to = new URL(path, window.location.href);
    if (to.origin !== window.location.origin) { console.error('[Lyn] Browser.navigate stays on this site, and doesn\'t go to ' + to.origin); return; }
    if (lyn.navigate && !reload) lyn.navigate(path); else window.location.assign(to.href);
  };
  const focus = (id) => { queueMicrotask(() => { const x = document.getElementById(id); if (x) x.focus(); }); };
  const copyText = (t) => { if (navigator.clipboard) navigator.clipboard.writeText(t).catch(() => {}); };
  const kept = (f) => { try { return f(window.localStorage); } catch (_) { return null; } };
  const encode = (t) => encodeURIComponent(t).replace(/[!'()*]/g, (c) => '%' + c.charCodeAt(0).toString(16).toUpperCase());

  const fs = {
    raise, fail, argument, idiv, irem, ln, lcmp, labs, iabs, l2i, d2i, d2l, num, ipow, dec, mcmp, mneg, mround, mfloor, mtrunc, m2l, m2i, d2m, d, show, fixed, format, pad, signed, round,
    blank, trimStart, trimEnd, trim: (s, cs) => trimStart(trimEnd(s, cs), cs), charAt, sub, slice, replace, split, upper, lower, upChar: (c) => one(c, c.toUpperCase()), lowChar: (c) => one(c, c.toLowerCase()),
    toInt, toLong, toFloat, toDecimal, mayInt: may(toInt), mayLong: may(toLong), mayFloat: may(toFloat), mayDecimal: may(toDecimal), isLetter, isDigit, isSpace,
    bool: (s) => { const t = lower(trimStart(trimEnd(s ?? ''))); return t === 'true' ? true : t === 'false' ? false : raise('FormatException', 'String \'' + s + '\' was not recognized as a valid Boolean.'); },
    eq, order, by, byOption, byTuple, byFields, byList, byArray, sorted, sortedBy, best, index, at, item, range, chars, head, last, tail, find, tryFind, findIndex, tryFindIndex, findBack, pick, choose, exactlyOne,
    take, skip, takeWhile, skipWhile, same, zip, chunk, windowed, fold, foldBack, scan, reduce, sum, average, init, collect, distinct, groupBy, countBy, partition, splitAt, except, updateAt, removeAt, insertAt, each, eachi,
    set, mfind, mtry, mget, map, mput, mchange, some, orElse, sure, object, once, node, html, fieldErrors, refuse, typed, outgoing,
    mounted, form, drag, dragged, go, focus, copyText, encode,
    load: (k) => kept((s) => s.getItem(k)), save: (k, v) => { kept((s) => s.setItem(k, v)); }, forget: (k) => { kept((s) => s.removeItem(k)); }
  };
  global.__fs = fs;
  return fs;
});
