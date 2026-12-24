/*
 * C#-in-the-browser stdlib for lyn-cs (.lyncs).
 * Parsed by runtime/build.mjs into runtime/dist/cs.json so pages ship ONLY the helpers they call.
 */
(({ php, global }) => {
  function isMap(v) {
    return v !== null && typeof v === 'object' && !Array.isArray(v);
  }
  // As LynBase.str (Convert.ToString(v, InvariantCulture)): True and False, and numbers as .NET writes them
  // A list or map is written as JSON, keys in their order (as LynBase.str; .NET itself would write its type's name)
  function toStr(v) {
    if (v === null || v === undefined) return '';
    if (typeof v === 'boolean') return v ? 'True' : 'False';
    if (typeof v === 'number') return numStr(v);
    if (Array.isArray(v) || (isMap(v) && (Object.getPrototypeOf(v) === Object.prototype || Object.getPrototypeOf(v) === null))) return php.json(v);
    return String(v);
  }
  // A double as .NET writes one: the shortest digits that read back the same (as JS), in exponent form ("1.5E-07",
  // "1E+21") below 0.0001 and past 17 digits. A whole number is written as an int: JSON gives the browser the same
  // number for C#'s 2 and 2.0, and a long is more likely than a double (so 1e17 is "100000000000000000", and -0 "0").
  function numStr(v) {
    if (Number.isNaN(v)) return 'NaN';
    if (v === Infinity) return 'Infinity';
    if (v === -Infinity) return '-Infinity';
    if (Number.isInteger(v) && Math.abs(v) < 1e21) return String(v);
    const parts = v.toExponential().split('e');
    const exp = Number(parts[1]);
    if (exp >= -4 && exp < 17) return String(v);
    return parts[0] + 'E' + (exp < 0 ? '-' : '+') + String(Math.abs(exp)).padStart(2, '0');
  }
  // As LynBase.num: a number as it is (NaN is 0), true 1 and false 0, a decimal string (" 5 ", ".5", "1e3",
  // "-Infinity") its value, anything else 0 (Number() would read "0x10" as 16 and [5] as 5)
  function toNum(v) {
    if (typeof v === 'number') return Number.isNaN(v) ? 0 : v;
    if (typeof v === 'boolean') return v ? 1 : 0;
    if (typeof v !== 'string') return 0;
    const s = v.replace(/^[\t-\r ]+|[\t-\r ]+$/g, '');
    return /^[+-]?(?:(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?|Infinity)$/.test(s) ? Number(s) : 0;
  }
  // |x| to d decimals, as digits ("1234.50"), rounded on x's exact binary value as .NET does (2.675 is
  // 2.67499999..., so 2.67): a tie (0.125) goes away from zero for Math.Round(AwayFromZero), to the even digit
  // for ToString("N2"). JS's own rounding (toFixed, toLocaleString) rounds ties one way only, or the decimal text.
  function fixedDigits(x, d, away) {
    const view = new DataView(new ArrayBuffer(8));
    view.setFloat64(0, Math.abs(x));
    const hi = view.getUint32(0);
    const bits = (hi >>> 20) & 0x7ff;
    let m = (BigInt(hi & 0xfffff) << 32n) | BigInt(view.getUint32(4));
    if (bits) m |= 1n << 52n;
    const e = (bits || 1) - 1075; // |x| = m * 2^e
    let q = m * 10n ** BigInt(d);
    if (e >= 0) q <<= BigInt(e);
    else {
      const div = 1n << BigInt(-e);
      const r2 = (q % div) * 2n;
      q /= div;
      if (r2 > div || (r2 === div && (away || q % 2n === 1n))) q += 1n;
    }
    const digits = q.toString().padStart(d + 1, '0');
    return d === 0 ? digits : digits.slice(0, -d) + '.' + digits.slice(-d);
  }
  // .NET's ordinal string order (by UTF-16 code unit), not the locale's
  function ordinal(a, b) {
    return a < b ? -1 : (a > b ? 1 : 0);
  }
  function lynPermissions() {
    if (Array.isArray(global.__lyn_permissions)) return global.__lyn_permissions;
    if (global.document && typeof global.document.querySelector === 'function') {
      const meta = global.document.querySelector('meta[name="lyn-permissions"]');
      if (meta) {
        try {
          const parsed = JSON.parse(meta.getAttribute('content') || '[]');
          if (Array.isArray(parsed)) return parsed;
        } catch (_) {}
      }
    }
    return [];
  }

  // Not just any value: an element with id="__lynZ" is window.__lynZ until something is assigned there
  function zStore() {
    const z = global.__lynZ;
    if (!z || Object.getPrototypeOf(z) !== Object.prototype) global.__lynZ = {};
    return global.__lynZ;
  }

  const cs = {
    truthy(v) {
      return v !== false && v !== null && v !== undefined && v !== '' && v !== 0 && !Number.isNaN(v);
    },
    str(v) {
      return toStr(v);
    },
    num(v) {
      return toNum(v);
    },
    toInt(v) {
      // (int) of a double, which .NET clamps to the int range
      return Math.min(2147483647, Math.max(-2147483648, Math.trunc(toNum(v))));
    },
    toDouble(v) {
      return toNum(v);
    },
    ceilDiv(a, b) {
      const d = cs.toInt(b);
      return d <= 0 ? 0 : Math.ceil(cs.toInt(a) / d);
    },
    eq(a, b) {
      return a === b || (a != null && b != null && toStr(a) === toStr(b));
    },
    ne(a, b) {
      return !cs.eq(a, b);
    },
    get(obj, key, fallback) {
      if (obj === null || obj === undefined) return fallback === undefined ? null : fallback;
      if (Array.isArray(obj)) {
        const idx = Math.trunc(toNum(key));
        return idx >= 0 && idx < obj.length ? obj[idx] : (fallback === undefined ? null : fallback);
      }
      if (Object.prototype.hasOwnProperty.call(obj, key)) {
        const val = obj[key];
        return val === undefined ? (fallback === undefined ? null : fallback) : val;
      }
      return fallback === undefined ? null : fallback;
    },
    size(v) {
      if (Array.isArray(v)) return v.length;
      if (typeof v === 'string') return v.length;
      if (isMap(v)) return Object.keys(v).length;
      return 0;
    },
    len(v) {
      return cs.size(v);
    },
    isEmpty(v) {
      return cs.size(v) === 0;
    },
    upper(s) {
      return cs.str(s).toUpperCase();
    },
    lower(s) {
      return cs.str(s).toLowerCase();
    },
    trim(s) {
      return cs.str(s).trim();
    },
    contains(haystack, needle) {
      if (Array.isArray(haystack)) return haystack.some((x) => cs.eq(x, needle));
      return cs.str(haystack).includes(cs.str(needle));
    },
    startsWith(s, prefix) {
      return cs.str(s).startsWith(cs.str(prefix));
    },
    endsWith(s, suffix) {
      return cs.str(s).endsWith(cs.str(suffix));
    },
    replace(s, oldVal, newVal) {
      return cs.str(s).split(cs.str(oldVal)).join(cs.str(newVal));
    },
    substring(s, start, length) {
      const str = cs.str(s);
      const a = Math.max(0, Math.trunc(toNum(start)));
      if (length === undefined || length === null) return str.slice(a);
      return str.slice(a, a + Math.max(0, Math.trunc(toNum(length))));
    },
    join(sep, list) {
      return Array.isArray(list) ? list.map(toStr).join(cs.str(sep)) : cs.str(list);
    },
    split(s, sep) {
      const str = cs.str(s);
      const by = cs.str(sep);
      return by === '' ? [str] : str.split(by); // string.Split("") gives the whole string
    },
    map(arr, fn) {
      return Array.isArray(arr) ? arr.map((v, i) => fn(v, i)) : [];
    },
    filter(arr, fn) {
      return Array.isArray(arr) ? arr.filter((v, i) => cs.truthy(fn(v, i))) : [];
    },
    find(arr, fn) {
      return Array.isArray(arr) ? (arr.find((v, i) => cs.truthy(fn(v, i))) ?? null) : null;
    },
    any(arr, fn) {
      if (!Array.isArray(arr)) return false;
      return fn ? arr.some((v, i) => cs.truthy(fn(v, i))) : arr.length > 0;
    },
    all(arr, fn) {
      return Array.isArray(arr) ? arr.every((v, i) => cs.truthy(fn(v, i))) : true;
    },
    count(arr, fn) {
      if (!Array.isArray(arr)) return 0;
      return fn ? arr.filter((v, i) => cs.truthy(fn(v, i))).length : arr.length;
    },
    sort(arr, cmp) {
      if (!Array.isArray(arr)) return [];
      const copy = arr.slice();
      return cmp ? copy.sort(cmp) : copy.sort((a, b) => ordinal(cs.str(a), cs.str(b)));
    },
    reverse(arr) {
      return Array.isArray(arr) ? arr.slice().reverse() : Array.from(cs.str(arr)).reverse().join('');
    },
    concat(arr, item) {
      const base = Array.isArray(arr) ? arr : [];
      return Array.isArray(item) ? base.concat(item) : base.concat([item]);
    },
    keys(m) {
      // In the order they were added, as a Dictionary lists them (a JS object would list "10" and "2" first)
      return isMap(m) ? php.ownKeys(m) : [];
    },
    values(m) {
      return isMap(m) ? php.ownKeys(m).map((k) => m[k]) : [];
    },
    min(...args) {
      const flat = args.length === 1 && Array.isArray(args[0]) ? args[0] : args;
      return flat.length ? Math.min(...flat.map(toNum)) : 0;
    },
    max(...args) {
      const flat = args.length === 1 && Array.isArray(args[0]) ? args[0] : args;
      return flat.length ? Math.max(...flat.map(toNum)) : 0;
    },
    sum(arr, fn) {
      if (!Array.isArray(arr)) return 0;
      let acc = 0;
      for (let i = 0; i < arr.length; i++) acc += toNum(fn ? fn(arr[i], i) : arr[i]);
      return acc;
    },
    abs(v) {
      return Math.abs(toNum(v));
    },
    round(v, digits) {
      const n = toNum(v);
      const d = digits === undefined || digits === null ? 0 : Math.trunc(toNum(digits));
      if (!Number.isFinite(n) || Math.abs(n) >= 1e16 || d < 0 || d > 15) return n;
      // As Math.Round(v, digits, MidpointRounding.AwayFromZero): a half goes away from zero (-2.5 is -3)
      const r = Number(fixedDigits(n, d, true));
      return n < 0 ? -r : r;
    },
    floor(v) {
      return Math.floor(toNum(v));
    },
    ceil(v) {
      return Math.ceil(toNum(v));
    },
    // Math.Round(v) and Math.Round(v, digits): a half goes to the even digit (2.5 is 2), on v's exact binary value
    roundEven(v, digits) {
      const n = toNum(v);
      const d = digits === undefined || digits === null ? 0 : Math.trunc(toNum(digits));
      if (!Number.isFinite(n) || Math.abs(n) >= 1e16 || d < 0 || d > 15) return n;
      const r = Number(fixedDigits(n, d, false));
      return n < 0 ? -r : r;
    },
    // v.ToString("F" + decimals): no grouping, a tie to the even digit as ToString("N") (2.5 is "2")
    formatFixed(v, decimals) {
      const d = Math.min(100, Math.max(0, Math.trunc(toNum(decimals))));
      const n = toNum(v);
      if (!Number.isFinite(n)) return Number.isNaN(n) ? 'NaN' : (n > 0 ? 'Infinity' : '-Infinity');
      return (n < 0 ? '-' : '') + fixedDigits(n, d, false);
    },
    // n.ToString("D" + digits): an integer, zero-padded to digits
    formatInt(v, digits) {
      const n = Math.trunc(toNum(v));
      return (n < 0 ? '-' : '') + String(Math.abs(n)).padStart(Math.trunc(toNum(digits)), '0');
    },
    formatNumber(v, decimals) {
      // As ToString("N" + decimals, InvariantCulture): "1,234.50", a tie to the even digit (2.5 is "2")
      const d = decimals === undefined || decimals === null ? 2 : Math.min(100, Math.max(0, Math.trunc(toNum(decimals))));
      const n = toNum(v);
      if (!Number.isFinite(n)) return n > 0 ? 'Infinity' : '-Infinity';
      const parts = fixedDigits(n, d, false).split('.');
      const whole = parts[0].replace(/\B(?=(\d{3})+$)/g, ',');
      return (n < 0 ? '-' : '') + whole + (parts.length > 1 ? '.' + parts[1] : '');
    },
    range(from, to) {
      const a = Math.trunc(toNum(from));
      const b = Math.trunc(toNum(to));
      const out = [];
      for (let i = a; i <= b; i++) out.push(i);
      return out;
    },
    slice(arr, from, to) {
      if (!Array.isArray(arr)) return [];
      const n = arr.length;
      const a = Math.max(0, Math.min(n, Math.trunc(toNum(from))));
      const b = to === undefined || to === null ? n : Math.max(a, Math.min(n, Math.trunc(toNum(to))));
      return arr.slice(a, b);
    },
    unique(arr) {
      if (!Array.isArray(arr)) return [];
      const out = [];
      for (const item of arr) {
        if (!out.some((x) => cs.eq(x, item))) out.push(item);
      }
      return out;
    },
    flatten(arr) {
      if (!Array.isArray(arr)) return [];
      return arr.reduce((acc, x) => acc.concat(Array.isArray(x) ? x : [x]), []);
    },
    chunk(arr, size) {
      if (!Array.isArray(arr)) return [];
      const sz = Math.max(1, Math.trunc(toNum(size)));
      const out = [];
      for (let i = 0; i < arr.length; i += sz) out.push(arr.slice(i, i + sz));
      return out;
    },
    sortBy(arr, key, desc) {
      if (!Array.isArray(arr)) return [];
      const numeric = (v) => (typeof v === 'number' || (typeof v === 'string' && v.trim() !== '' && !Number.isNaN(Number(v))));
      const sign = desc === true ? -1 : 1;
      return arr.slice().sort((x, y) => {
        const a = x === null || x === undefined ? null : x[key];
        const b = y === null || y === undefined ? null : y[key];
        let c;
        if (numeric(a) && numeric(b)) c = Number(a) - Number(b);
        else {
          c = ordinal(cs.str(a).toLowerCase(), cs.str(b).toLowerCase());
        }
        return sign * (c < 0 ? -1 : (c > 0 ? 1 : 0));
      });
    },
    withKey(m, key, value) {
      // Copied key by key, in order, as own data properties (php.setKey): Object.assign would turn an own
      // "__proto__" key into the copy's prototype. A key already there keeps its place.
      const out = cs.copyMap(m);
      php.setKey(out, cs.str(key), value);
      return out;
    },
    dict(...kv) {
      // dict(k1, v1, k2, v2...) as LynBase.dict: keys are strings (Convert.ToString), in the order given; a key
      // given twice keeps its first place and its last value
      const out = {};
      for (let i = 0; i + 1 < kv.length; i += 2) php.setKey(out, toStr(kv[i]), kv[i + 1]);
      return out;
    },
    copyMap(m) {
      // new Dictionary<K, V>(m): a shallow copy with the keys in m's order
      const out = {};
      if (isMap(m)) for (const k of php.ownKeys(m)) php.setKey(out, k, m[k]);
      return out;
    },
    put(obj, key, value) {
      // obj[key] = value in compiled code: a map keeps its keys in the order they were added (and state's proxy,
      // which this goes through, re-renders)
      const proto = obj !== null && typeof obj === 'object' && !Array.isArray(obj) ? Object.getPrototypeOf(obj) : undefined;
      if (proto === Object.prototype || proto === null) php.setKey(obj, key, value);
      else obj[key] = value; // a list, or a browser object (e.target.dataset[k] = v)
      return value;
    },
    // foreach (var x in v): a list's items, a string's chars (UTF-16 units, as C#'s), a map's entries as
    // { Key, Value } in their order
    each(v) {
      if (Array.isArray(v)) return v.slice();
      if (typeof v === 'string') return v.split('');
      if (v === null || v === undefined) throw new TypeError('foreach over null');
      if (typeof v[Symbol.iterator] === 'function') return Array.from(v);
      if (isMap(v)) return php.ownKeys(v).map((k) => ({ Key: k, Value: v[k] }));
      throw new TypeError('foreach over a value that is no collection');
    },
    // list.Add(x)
    add(list, item) {
      if (Array.isArray(list)) list.push(item);
      else if (list && typeof list.add === 'function') list.add(item);
      else throw new TypeError('Add on a value that is no list');
    },
    // map.ContainsKey(k)
    hasKey(m, key) {
      return isMap(m) && Object.prototype.hasOwnProperty.call(m, toStr(key));
    },
    // list.Remove(x) (the first item equal to x) or map.Remove(key): whether something was removed
    remove(c, x) {
      if (Array.isArray(c)) {
        const i = c.findIndex((v) => cs.eq(v, x));
        if (i >= 0) c.splice(i, 1);
        return i >= 0;
      }
      if (cs.hasKey(c, x)) return php.delKey(c, toStr(x));
      return false;
    },
    clear(c) {
      if (Array.isArray(c)) c.length = 0;
      else if (isMap(c)) for (const k of php.ownKeys(c)) php.delKey(c, k);
    },
    // s.IndexOf(x) (UTF-16 units) or list.IndexOf(x)
    indexOf(c, x) {
      if (typeof c === 'string') return c.indexOf(toStr(x));
      return Array.isArray(c) ? c.findIndex((v) => cs.eq(v, x)) : -1;
    },
    // .ToList() / .ToArray(): a copy
    toList(c) {
      return cs.each(c);
    },
    // new FormatException(message) in browser code: an Error that knows its C# type, for catch (FormatException)
    error(type, message) {
      const err = new Error(message === undefined || message === null ? '' : toStr(message));
      err.name = type;
      return err;
    },
    // Whether a catch (Type) clause takes err: its own type or one it derives from. A failed server call is an
    // HttpError (a 422 a ValidationError), as LynErrors on the server; JavaScript's TypeError (null.x) a NullReferenceException.
    isError(err, type) {
      if (!err) return false;
      let name = err.name === 'LynServerError' ? (err.status === 422 ? 'ValidationError' : 'HttpError') : err.name;
      if (name === 'TypeError') name = 'NullReferenceException';
      const base = { ArgumentNullException: 'ArgumentException', ArgumentOutOfRangeException: 'ArgumentException' };
      for (let n = name; n; n = base[n]) if (n === type) return true;
      return false;
    },
    without(arr, item) {
      return Array.isArray(arr) ? arr.filter((v) => !cs.eq(v, item)) : [];
    },
    fieldErrors(err) {
      const errs = err && err.data && err.data.errors;
      const out = {};
      if (!isMap(errs)) return out;
      for (const k of php.ownKeys(errs)) {
        const v = errs[k];
        php.setKey(out, k, Array.isArray(v) ? (v.length ? v[0] : '') : v);
      }
      return out;
    },
    zIndex(layer, offset) {
      const base = { base: 0, dropdown: 1000, sticky: 1100, overlay: 1200, modal: 1300, popover: 1400, toast: 1500, tooltip: 1600 };
      return (base[cs.str(layer || 'base')] ?? 0) + toNum(offset);
    },
    zIndexNext(layer) {
      const store = zStore();
      const key = cs.str(layer || 'modal');
      const cur = store[key] !== undefined ? store[key] : cs.zIndex(key, 0);
      const next = cur + 1;
      store[key] = next;
      return next;
    },
    zIndexRelease(layer, val) {
      const store = zStore();
      const key = cs.str(layer || 'modal');
      if (store[key] === val) store[key] = Math.max(cs.zIndex(key, 0), val - 1);
      return null;
    },
    is_allowed(permission) {
      const rawKey = cs.str(permission).trim().toLowerCase();
      if (!rawKey) return false;
      const wanted = rawKey.split(/[|,]+/).map((s) => s.trim()).filter(Boolean);
      if (!wanted.length) return false;
      const grants = lynPermissions();
      for (let i = 0; i < wanted.length; i++) {
        const needle = wanted[i];
        for (let j = 0; j < grants.length; j++) {
          const g = cs.str(grants[j]).trim().toLowerCase();
          if (!g) continue;
          if (g === '*' || g === needle) return true;
          if (g.endsWith('.*') && needle.startsWith(g.slice(0, -1))) return true;
          if (g.endsWith(':*') && needle.startsWith(g.slice(0, -1))) return true;
        }
      }
      return false;
    },
    isAllowed(permission) {
      return cs.is_allowed(permission);
    }
  };

  return cs;
});
