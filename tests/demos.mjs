// The example apps: every page answers, and what people do in them works.
import { example, sleep, serve, open, ask, rpc, check, same, done } from './lib.mjs';

const only = process.argv.slice(2);
const wanted = name => !only.length || only.includes(name);
const start = async (name, options) => { const s = await serve(example(name), options); s.name = name; return s; };
const pages = async (s, urls) => {
  for (const u of urls) {
    const [url, status] = Array.isArray(u) ? u : [u, 200];
    const p = await open(s, url);
    check(p.status === status && p.errors.length === 0, `${s.name}: ${url}`, `${p.status} ${p.errors.join('\n').slice(0, 600)}`);
    p.close();
  }
};

if (wanted('board')) {
  const s = await start('board');
  await pages(s, ['/']);
  const p = await open(s, '/');
  const titles = () => p.all('.card .title').map(x => x.textContent.trim().slice(2));
  const by = name => p.click(p.all('.toolbar button').find(b => b.textContent === name));
  same(titles(), ['Sign-up form', 'Invoice export', 'Fix the date picker', 'Dark mode'], 'board: the cards');
  await by('Title');
  same(titles(), ['Dark mode', 'Fix the date picker', 'Invoice export', 'Sign-up form'], 'board: by title');
  await by('Points');
  same(titles(), ['Invoice export', 'Dark mode', 'Sign-up form', 'Fix the date picker'], 'board: by points');
  same([p.text('header .pill'), p.text('header .pill.big')], ['3 open', '16 pts left'], 'board: what is left');
  await p.click('.card .row input');
  same([p.text('header .pill'), p.text('header .pill.big')], ['2 open', '8 pts left'], 'board: a card is ticked off');
  await p.click('.toolbar input');
  same(titles(), ['Dark mode', 'Sign-up form'], 'board: done ones are hidden');
  same(p.text('.card .avatar'), 'KJ', 'board: an owner');
  await p.click('.card .avatar-button');
  same(p.text('.card .avatar'), 'AL', 'board: the next one');
  await p.click('.card .title');
  check(/Follow the system setting/.test(p.text('.details')) && /Ada Lovelace/.test(p.text('.owner')), 'board: details', p.text('.card'));
  await p.click('.checklist input');
  same([p.text('.progress'), p.all('.ticked').length], ['1/2', 1], 'board: a step is ticked');
  check(p.find('.add button').disabled, 'board: nothing to add');
  await p.type('.add input', '  Search <b> ');
  await p.submit('.add');
  check(titles().includes('Search <b>') && p.find('.add input').value === '', 'board: a new card', titles());
  while (p.find('.remove')) await p.click('.remove');
  same(p.text('.empty'), 'Everything is done.', 'board: all are gone');
  same(p.errors, [], 'board: no error');
  p.close();
  await s.stop();
}

if (wanted('site')) {
  const s = await start('site');
  await pages(s, ['/', '/about', '/products', '/products?sort=price', '/products/mug', ['/products/nothing', 404], ['/nowhere', 404]]);
  same((await ask(s, '/products/tea')).headers.location, '/products/green-tea', 'site: an address that has moved');
  const names = async u => { const p = await open(s, u); const l = p.all('.products a').map(x => x.textContent); p.close(); return l; };
  same(await names('/products?sort=price'), ['Black tea', 'Green tea', 'Mug', 'Teapot'], 'site: by price');
  same(await names('/products?q=TEA'), ['Black tea', 'Green tea', 'Teapot'], 'site: a search');
  const none = await open(s, '/products?q=%3Cscript%3Ealert(1)%3C/script%3E');
  check(/No products match “<script>/.test(none.text('main')) && !none.all('main script').length, 'site: what was asked for is text');
  none.close();
  const p = await open(s, '/products/teapot');
  const press = t => p.click(p.all('article button').find(b => b.textContent === t));
  await press('+'); await press('+');
  check(/\$34\.00 each, \$102\.00 together/.test(p.text('article')), 'site: the price follows', p.text('article'));
  await press('Add to cart');
  same([p.text('.cart'), p.text('.in-cart')], ['Cart: 3', '3 in your cart'], 'site: the cart in the layout and on the page');
  await p.click(p.all('nav a').find(a => a.textContent === 'Products'));
  await p.until(() => p.find('.products'), 'the list of products');
  await p.click(p.all('nav button')[0]);
  check(p.find('.site.dark') && p.text('.cart') === 'Cart: 3', 'site: the layout keeps its state while pages change');
  same(p.errors, [], 'site: no error');
  p.close();
  await s.stop();
}

const PRODUCTION = { APP_ENV: 'production', APP_KEY: 'a-key-that-only-this-test-knows-', DEMO_PASSWORD: 'only-for-this-test' };
/** Calls a server function and looks at the status. */
const called = async (s, fn, args, status, what, cookie) => {
  const r = await rpc(s, fn, args, { cookie });
  check(r.status === status, `${s.name}: ${what}`, `${fn}: ${r.status} ${r.text.slice(0, 300)}`);
  return r;
};

/** The panels that the example gives Lyn Admin: they answer somebody who may, nobody else, and tell no secrets */
async function panels(s, count, account) {
  const A = '/_lyn/admin/api/', headers = { 'X-Lyn-Admin': '1', 'Content-Type': 'application/json' };
  const post = (what, body, cookie) => ask(s, A + what, { method: 'POST', headers, body: JSON.stringify(body), cookie });
  const cookie = (await (account ? post('login', account) : post('dev-login', { id: 1 }))).cookie;
  const { json } = await ask(s, A + 'schema', { headers, cookie });
  const own = (json?.items || []).filter(p => p.discovery === 'attribute' && !['form', 'action'].includes(p.type));
  check(own.length >= count, `${s.name}: ${count} panels in Lyn Admin`, JSON.stringify(json?.items?.map(p => [p.title, p.type, p.discovery])));
  for (const p of own) {
    const r = await post('invoke', { id: p.id, args: {} }, cookie);
    check(r.status === 200 && r.json?.ok !== false && !/pbkdf2|password":"[^"*]/.test(r.text), `${s.name}: the panel ${p.title}`, `${r.status} ${r.text.slice(0, 300)}`);
    same((await post('invoke', { id: p.id, args: {} }, 'none=1')).status, 401, `${s.name}: the panel ${p.title} for nobody`);
  }
}

if (wanted('kanban')) {
  let s = await start('kanban');
  await pages(s, ['/', '/?project=API', ['/?project=NONE', 404], '/sprints', '/team', '/insights', '/jobs', '/login', ['/nowhere', 404]]);
  const jar = {};
  const p = await open(s, '/', { jar });
  const cards = () => p.all('.task-card').length, all = cards();
  const column = n => p.all('.kanban-col')[n];
  const titles = n => [...column(n).querySelectorAll('.card-title')].map(x => x.textContent);
  check(all === 15, 'kanban: the cards', all);
  await p.click('.kanban-col [title="Quick-add task"]');
  await p.type('.quick-input', 'A task from the test');
  await p.submit('.quick-form');
  await p.until(() => cards() === all + 1, 'one card more');
  same([titles(0).at(-1), p.find('.quick-form')], ['A task from the test', null], 'kanban: at the end of its column');
  // Dragging: a card from the first column in front of the second card of the next one
  const drag = async (card, to) => {
    const data = { setData: () => {}, getData: () => '', effectAllowed: '', dropEffect: '' };
    const send = async (el, type) => { const e = new p.window.Event(type, { bubbles: true, cancelable: true }); e.dataTransfer = data; el.dispatchEvent(e); await sleep(10); };
    await send(card, 'dragstart');
    await send(to(), 'dragover');
    await send(to(), 'drop');
  };
  const moved = titles(0)[0], [first, second] = titles(1);
  await drag(column(0).querySelector('.task-card'), () => column(1).querySelectorAll('.task-card')[1]);
  await p.until(() => titles(1).length === 4, 'the card is in the next column');
  same(titles(1).slice(0, 3), [first, moved, second], 'kanban: between the two cards');
  await p.click(p.all('.chip').find(x => x.textContent === 'urgent'));
  same(cards(), 2, 'kanban: only the urgent ones');
  await p.click('.chip');
  await p.type('.search-input', 'sfl-104');
  same(cards(), 1, 'kanban: a search');
  await p.click('.task-card');
  await p.until(() => p.find('.drawer-panel'), 'the drawer of a card');
  await p.click('.load-comments');
  await p.until(() => p.find('.comment-card'), 'the comments');
  await p.type('.inline-form input', 'A line <b>of</b> the test');
  await p.submit('.inline-form');
  await p.until(() => p.all('.comment-card').length === 2, 'one comment more');
  same(p.all('.comment-card p')[1].textContent, 'A line <b>of</b> the test', 'kanban: a comment is text');
  await p.type('.drawer-panel .field input', 'Another title');
  await p.click('.drawer-panel .save');
  await p.until(() => !p.find('.drawer-panel'), 'saved and closed');
  same(p.text('.task-card .card-title'), 'Another title', 'kanban: the new title');
  same(p.errors, [], 'kanban: no error');
  p.close();

  const n = await open(s, '/insights', { jar });
  // The component that every language's Kanban has: a server function, and an if that follows its answer
  const press = t => n.click(n.all('button').find(b => b.textContent.trim() === t));
  await press('More');
  await press('Check the size');
  await n.until(() => n.text('main').includes('Fits in one sprint') && !n.text('main').includes('Task size:'), 'the answer in place of the form');
  await press('Change');
  for (let i = 0; i < 6; i++) await press('More');
  await press('Check the size');
  await n.until(() => n.text('main').includes('Split this task'), 'another answer for 8 points');
  await press('Export tasks');
  await n.until(() => n.find('a[href^="/api/exports/"]'), 'the export');
  const file = await ask(s, n.find('a[href^="/api/exports/"]').getAttribute('href'));
  check(/^code,title,status/.test(file.text) && /attachment; filename="SFL.csv"/.test(file.headers['content-disposition']), 'kanban: the file of the export', file.text.slice(0, 200));
  same(n.errors, [], 'kanban: insights');
  n.close();

  const t = await open(s, '/team', { jar });
  await t.submit('.new-person');
  await t.until(() => t.all('.new-person .text-danger').length === 3, 'what is missing, at its field');
  t.close();
  const sp = await open(s, '/sprints', { jar });
  await sp.click(sp.all('.sprint button').find(b => b.textContent === 'Start'));
  await sp.until(() => /Finish the sprint/.test(sp.text('.toast')), 'one sprint at a time');
  await sp.click(sp.all('.sprint button').find(b => b.textContent === 'Finish'));
  await sp.until(() => sp.all('.pill-finished').length === 2, 'the sprint is finished');
  sp.close();
  await panels(s, 4);
  await s.stop();

  s = await start('kanban', { env: PRODUCTION });
  for (const u of ['/', '/team', '/insights', '/sprints', '/jobs']) same((await ask(s, u, { headers: { accept: 'text/html' } })).status, 302, `kanban: ${u} asks for a sign-in in production`);
  for (const u of ['/api/board', '/api/tasks', '/api/export.csv', '/api/exports/1', '/api/admin/users']) same((await ask(s, u)).status, 401, `kanban: ${u} without a sign-in`);
  await called(s, 'switchUser', [1], 403, 'nobody signs in without a password in production');
  const known = await rpc(s, 'signInUser', ['maya@sprintflow.io', 'demo1234']);
  check(known.status === 401 && !known.cookie, 'kanban: the password that everybody knows is none in production', known.text);
  await called(s, 'comments', [1], 401, 'the comments without a sign-in');
  const maya = await called(s, 'signInUser', ['maya@sprintflow.io', PRODUCTION.DEMO_PASSWORD], 200, 'DEMO_PASSWORD is');
  const lucas = await called(s, 'signInUser', ['lucas@sprintflow.io', PRODUCTION.DEMO_PASSWORD], 200, 'a member');
  same((await ask(s, '/api/admin/users', { cookie: lucas.cookie })).status, 403, 'kanban: the list of accounts isn\'t for a member');
  const users = await ask(s, '/api/admin/users', { cookie: maya.cookie });
  check(users.status === 200 && !/password|pbkdf2/.test(users.text), 'kanban: for an admin, without the passwords', users.text.slice(0, 200));
  await called(s, 'addPerson', ['Eve', 'eve@example.com', 'admin', 'x'], 403, 'a member makes no accounts', lucas.cookie);
  await called(s, 'deleteTask', [1], 401, 'nor a guest deletes a task');
  await called(s, 'deleteTask', [1], 403, 'nor a member', lucas.cookie);
  await called(s, 'moveTask', [1, 6, 0], 404, 'a task stays in its project', lucas.cookie);
  await s.stop();
}

if (wanted('roster')) {
  let s = await start('roster');
  await pages(s, ['/', '/?week=2026-01-07', '/?week=nonsense', '/requests', '/staff', '/login', ['/nowhere', 404]]);
  const jar = {};
  const p = await open(s, '/', { jar });
  const row = name => p.all('.roster-table tbody tr').find(r => r.querySelector('strong')?.textContent === name);
  const cells = name => [...row(name).querySelectorAll('.shift-cell')];
  const count = (name, day) => cells(name)[day].querySelectorAll('.shift-pill').length;
  const kpi = () => p.all('.kpi-val').map(e => e.textContent);
  same(p.all('.roster-table tbody tr').length, 9, 'roster: everybody and the open shifts');
  const before = kpi();
  check(before.length === 4 && before[1] === '3' && /^\$\d+\.\d\d$/.test(before[3]), 'roster: the numbers', before);
  const drag = async (card, to) => {
    const send = async (el, type) => { const e = new p.window.Event(type, { bubbles: true, cancelable: true }); e.dataTransfer = { setData() {}, getData: () => '' }; el.dispatchEvent(e); await sleep(10); };
    await send(card, 'dragstart'); await send(to(), 'dragover'); await send(to(), 'drop'); await p.idle(30);
  };
  // Hana's shift on Monday goes to Ben, and back into the open ones
  same([count('Hana Sato', 0), count('Ben Carter', 0)], [1, 0], 'roster: Hana works on Monday');
  await drag(cells('Hana Sato')[0].querySelector('.shift-pill'), () => cells('Ben Carter')[0]);
  await p.until(() => count('Ben Carter', 0) === 1, 'the shift is Ben\'s');
  same([count('Hana Sato', 0), /^Moved/.test(p.text('.toast'))], [0, true], 'roster: and not Hana\'s any more');
  // Elena works on Monday already, so this one is refused
  await drag(cells('Sofia Reyes')[0].querySelector('.shift-pill'), () => cells('Elena Petrova')[0]);
  await p.until(() => /works 07:00-15:30/.test(p.text('.toast')), 'two shifts at once are refused');
  same(count('Sofia Reyes', 0), 1, 'roster: and nothing moved');
  // The window of a new shift: what is asked for after each change
  await p.click('.new');
  const field = async (name, value) => { await p.type(`[name=${name}]`, value); await p.idle(30); };
  await field('employee', '4');
  await field('day', p.all('[name=day] option')[5].value);
  await p.until(() => /has this day off/.test(p.text('.compliance-box')), 'a day off');
  check(p.find('.modal-foot .btn-primary').disabled, 'roster: it can\'t be saved');
  await field('employee', '0');
  await p.until(() => !p.find('.modal-foot .btn-primary').disabled, 'an open shift can');
  await field('finish', '20:15');
  same(p.text('.compliance-box strong'), '11.7 h', 'roster: the paid time follows');
  await p.submit('.modal-card form');
  await p.until(() => !p.find('.modal-card'), 'the window closes');
  await p.until(() => kpi()[1] === '4', 'an open shift more');
  // A job gives the open shifts to people, and the page hears of it
  await p.click('.fill');
  await p.until(() => +kpi()[1] < 4, 'the job is done and the page follows');
  const drafts = +/\d+/.exec(p.text('.publish'))[0];
  check(drafts > 0, 'roster: drafts', drafts);
  await p.click('.publish');
  await p.until(() => p.find('.publish').disabled, 'nothing left to publish');
  await p.type('.search-input', 'hana');
  same(p.all('.roster-table tbody tr').length, 2, 'roster: a search');
  await p.click(p.all('.seg-btn')[1]);
  same(p.all('.cov-card').length, 7, 'roster: the coverage');
  same(p.errors, [], 'roster: no errors');
  p.close();
  const r = await open(s, '/requests', { jar });
  same(r.all('.req-card').length, 2, 'roster: two requests wait');
  await r.click('.req-card .btn-primary');
  await r.until(() => r.all('.req-card').length === 1, 'one is decided');
  await r.type('[name=reason]', 'A wedding');
  await r.submit('form.off');
  await r.until(() => r.all('.req-card').length === 2, 'and a new one asked for');
  same(r.all('.req-card').filter(c => c.querySelector('button')).length, 1, 'roster: nobody decides about their own');
  r.close();
  const st = await open(s, '/staff', { jar });
  await st.click(st.all('.dept-card')[2]);
  same([st.all('.staff-card').length, st.all('.rate').length], [2, 2], 'roster: the staff of a department');
  st.close();
  await panels(s, 2);
  await s.stop();

  s = await start('roster', { env: PRODUCTION });
  for (const u of ['/', '/staff', '/requests']) same((await ask(s, u, { headers: { accept: 'text/html' } })).status, 302, `roster: ${u} asks for a sign-in in production`);
  same((await ask(s, '/api/roster')).status, 401, 'roster: the roster without a sign-in');
  await called(s, 'switchUser', [1], 403, 'nobody signs in without a password in production');
  const signIn = name => called(s, 'signInUser', [`${name}@shiftgrid.io`, PRODUCTION.DEMO_PASSWORD], 200, name);
  const sofia = await signIn('sofia'), tom = await signIn('tom'), marcus = await signIn('marcus');
  const week = JSON.parse((await ask(s, '/api/roster', { cookie: sofia.cookie })).text);
  same([week.cost, week.shifts.filter(x => x.status === 'draft').length], [null, 0], 'roster: staff see neither pay nor drafts');
  check(!/62\.00|"rate":\d/.test((await ask(s, '/staff', { cookie: sofia.cookie })).text) && (await ask(s, '/staff', { cookie: marcus.cookie })).text.includes('62.00'), 'roster: a colleague\'s pay isn\'t in the page');
  const open1 = week.shifts.find(x => x.employee === null);
  await called(s, 'moveShift', [open1.id, 5, open1.day], 403, 'staff don\'t plan', sofia.cookie);
  await called(s, 'decide', ['off', 1, true], 403, 'nor decide', sofia.cookie);
  await called(s, 'askForSwap', [week.shifts.find(x => x.employee === 7).id, 4, 'x'], 403, 'nor give away somebody else\'s shift', sofia.cookie);
  const both = await Promise.all([rpc(s, 'claimShift', [open1.id], { cookie: sofia.cookie }), rpc(s, 'claimShift', [open1.id], { cookie: tom.cookie })]);
  same(both.map(x => x.status).sort(), [200, 409], 'roster: an open shift goes to one of two');
  await s.stop();
}

if (wanted('forum')) {
  let s = await start('forum');
  await pages(s, ['/', '/?category=help', '/?page=99', '/?category=nonsense&page=x', '/threads/2', '/login', ['/threads/999', 404], ['/nowhere', 404]]);
  const jar = {}, other = {};
  const list = await open(s, '/?q=REMINDERS');
  same(list.all('.threads .title').map(a => a.textContent), ['A reading list for our book club'], 'forum: the search looks into the posts');
  list.close();
  const percent = await open(s, '/?q=%25');
  same(percent.all('.threads .title').length, 0, 'forum: % is a sign like others');
  percent.close();
  const guest = await open(s, '/threads/3');
  check(!guest.find('form.reply') && guest.all('.like').every(b => b.disabled) && !guest.find('.hide, .solve, .lock'), 'forum: a guest reads');
  guest.close();
  const signIn = async (cookies, name) => {
    const p = await open(s, '/login', { jar: cookies });
    await p.click(p.all('.accounts button').find(b => b.textContent.startsWith(name)));
    p.close();
  };
  await signIn(jar, 'Nora'); await signIn(other, 'Milo');
  // Nora asks, Milo reads along
  const n = await open(s, '/new', { jar });
  same(n.all('select option').map(o => o.value), ['help', 'show'], 'forum: news is for moderators');
  check(n.find('.new .button').disabled, 'forum: an empty thread can\'t be posted');
  await n.type('[name=title]', 'Can <b> be in a title?');
  await n.type('[name=body]', 'First part\n\n<i>Second</i> part');
  await n.submit('form.new');
  await n.until(() => /threads\/4$/.test(n.window.location.href) && n.find('.post'), 'the new thread');
  same([n.text('h1').trim(), n.all('.post .text').map(e => e.textContent)], ['Can <b> be in a title?', ['First part', '<i>Second</i> part']], 'forum: what was written is text');
  n.close();
  const nora = await open(s, '/threads/4', { jar }), milo = await open(s, '/threads/4', { jar: other });
  await milo.type('[name=body]', 'Yes, it can');
  same(milo.text('.left'), '4989 characters left', 'forum: characters left');
  await milo.submit('form.reply');
  await milo.until(() => milo.all('.post').length === 2, 'the reply');
  same(milo.find('textarea').value, '', 'forum: the field is empty again');
  await nora.until(() => nora.all('.post').length === 2, 'the other page hears of it');
  await nora.click(nora.all('.like')[1]);
  await nora.until(() => /1/.test(nora.all('.like')[1].textContent), 'a like');
  await nora.click('.solve');
  await milo.until(() => milo.find('.post.answer') && /1/.test(milo.all('.like')[1].textContent), 'the answer and the like, on the other page');
  await milo.click(milo.all('.hide')[1]);
  await nora.until(() => nora.find('.gone'), 'the post is taken away');
  check(!/Yes, it can/.test(nora.text('.thread')) && !nora.find('.post.answer') && /Yes, it can/.test(milo.text('.thread')), 'forum: only moderators read it now');
  await milo.click('.lock');
  await nora.until(() => nora.find('.closed') && !nora.find('form.reply'), 'the thread is closed');
  same([...nora.errors, ...milo.errors], [], 'forum: no errors');
  nora.close(); milo.close();
  check(!(await ask(s, '/threads/4')).text.includes('Yes, it can') && !(await rpc(s, 'thread', [4])).text.includes('Yes, it can'), 'forum: a hidden text isn\'t in the page nor in an answer');
  await panels(s, 2);
  await s.stop();

  s = await start('forum', { env: PRODUCTION });
  same((await ask(s, '/new', { headers: { accept: 'text/html' } })).status, 302, 'forum: writing asks for a sign-in');
  await called(s, 'switchUser', [1], 403, 'nobody signs in without a password in production');
  await called(s, 'reply', [2, 'x'], 401, 'a guest doesn\'t write');
  const nora2 = await called(s, 'signInUser', ['nora@commons.example', PRODUCTION.DEMO_PASSWORD], 200, 'Nora');
  const c = nora2.cookie;
  await called(s, 'hide', [1, true], 403, 'members don\'t hide posts', c);
  await called(s, 'lock', [1, false], 403, 'nor open a thread', c);
  await called(s, 'reply', [1, 'x'], 409, 'nor write in a closed one', c);
  await called(s, 'reply', [2, '  '], 422, 'nor nothing', c);
  await called(s, 'startThread', ['news', 'A title', 'x'], 403, 'nor news', c);
  await called(s, 'solve', [6], 403, 'nor choose somebody else\'s answer', c);
  await called(s, 'like', [2], 422, 'nor like what is theirs', c);
  await called(s, 'signUp', ['Eve', 'nora@commons.example', 'long enough 1'], 409, 'one account for an address');
  const eve = await called(s, 'signUp', ['Eve', 'eve@commons.example', 'long enough 1'], 200, 'a new account');
  await called(s, 'reply', [2, 'Thank you'], 200, 'which may write', eve.cookie);
  await called(s, 'hide', [1, true], 403, 'and is a member only', eve.cookie);
  await s.stop();
}

if (wanted('coop')) {
  let s = await start('coop');
  await pages(s, ['/login', ['/nowhere', 404]]);
  const jars = {};
  for (const name of ['Tessa', 'Bram', 'Lena']) {
    const p = await open(s, '/login', { jar: jars[name] = {} });
    await p.click(p.all('.accounts button').find(b => b.textContent.startsWith(name)));
    p.close();
  }
  const lena = await open(s, '/', { jar: jars.Lena }), tessa = await open(s, '/desk', { jar: jars.Tessa }), bram = await open(s, '/loans', { jar: jars.Bram });
  const has = () => [lena.text('.savings b'), lena.text('.due b')];
  same([has(), lena.text('.total')], [['$750.00', '$0.00'], 'Together $750.00'], 'coop: Lena\'s book');
  same([lena, tessa, bram].map(p => p.all('.top nav a').map(x => x.textContent)), [['My book'], ['My book', 'Desk'], ['My book', 'Loans']], 'coop: the menu has what one may open');
  // An amount is read the same way while typing and on the server
  for (const [typed, rate] of [['1,000.10', '12 times $83.35, without interest'], ['0.01', '12 times $0.01, without interest'], ['7.5', '12 times $0.63, without interest'], ['1.234', null], ['-5', null], ['1e3', null], ['0', null], ['5.x', null], ['', null]]) {
    await lena.type('[name=amount]', typed);
    same([lena.find('.rate')?.textContent ?? null, lena.find('form .button').disabled], [rate, true], `coop: the amount "${typed}"`);
  }
  await lena.type('[name=amount]', '1,000.10');
  await lena.type('[name=months]', '10');
  await lena.type('[name=purpose]', 'A <bike>');
  await lena.submit('form');
  await lena.until(() => /A <bike>: waiting/.test(lena.text('.loans')), 'the loan waits');
  await bram.until(() => bram.all('.loan').length === 2, 'the board hears of it');
  same(bram.text('.loan p'), 'A new boiler. 12 times $125.00.', 'coop: a loan');
  await bram.click(bram.all('.yes')[1]);
  await lena.until(() => has()[1] === '$1,000.10', 'and Lena of the answer');
  same(lena.all('.lines tbody tr').length, 3, 'coop: a line in the book');
  await lena.click(lena.all('.tabs button')[2]);
  same([lena.all('.lines tbody tr').length, lena.text('.total')], [1, 'Together -$1,000.10'], 'coop: only the loan');
  await tessa.type('[name=member]', '3');
  await tessa.type('[name=kind]', 'back');
  await tessa.type('[name=amount]', '2000');
  await tessa.submit('form');
  await tessa.until(() => /owes only \$1,000\.10/.test(tessa.text('.alert')), 'nobody pays back more than they owe');
  await tessa.type('[name=amount]', '400.10');
  same(tessa.text('form .button'), 'Write down $400.10', 'coop: the button says how much');
  await tessa.submit('form');
  await lena.until(() => has()[1] === '$600.00', 'the member\'s page follows');
  same([...lena.errors, ...tessa.errors, ...bram.errors], [], 'coop: no errors');
  for (const p of [lena, tessa, bram]) p.close();
  await panels(s, 1, { email: 'tessa@harbor.example', password: 'demo1234' });
  await s.stop();

  s = await start('coop', { env: PRODUCTION });
  for (const u of ['/', '/desk', '/loans']) same((await ask(s, u, { headers: { accept: 'text/html' } })).status, 302, `coop: ${u} asks for a sign-in in production`);
  await called(s, 'myBook', [], 401, 'no book without a sign-in');
  await called(s, 'switchUser', [1], 403, 'nobody signs in without a password in production');
  const signIn = async name => (await called(s, 'signInUser', [`${name}@harbor.example`, PRODUCTION.DEMO_PASSWORD], 200, name)).cookie;
  const omar = await signIn('omar'), treasurer = await signIn('tessa'), board = await signIn('bram');
  await called(s, 'record', [4, 'PaidIn', '100'], 403, 'a member doesn\'t write in the book', omar);
  await called(s, 'record', [4, 'PaidBack', '100'], 403, 'nor pays back without money', omar);
  await called(s, 'record', [1, 'PaidIn', '100'], 403, 'the treasurer doesn\'t write in their own', treasurer);
  await called(s, 'record', [4, 'PaidOut', '-100'], 422, 'no amount below zero', treasurer);
  await called(s, 'record', [4, 'PaidOut', '1000.01'], 409, 'nor more than there is', treasurer);
  await called(s, 'decide', [1, true], 403, 'the treasurer doesn\'t decide', treasurer);
  await called(s, 'decide', [1, true], 403, 'nor does who asked', omar);
  await called(s, 'waitingLoans', [], 403, 'nor do members see the loans of others', omar);
  await called(s, 'askForLoan', ['10', 12, 'More'], 409, 'one loan at a time', omar);
  await called(s, 'askForLoan', ['10', 12, 'A desk'], 200, 'the board may ask too', board);
  await called(s, 'decide', [2, true], 403, 'but not decide about it', board);
  const twice = await Promise.all([1, 2].map(() => rpc(s, 'decide', [1, true], { cookie: board })));
  same(twice.map(x => x.status).sort(), [200, 409], 'coop: a loan is paid once');
  const out = await Promise.all([1, 2, 3].map(() => rpc(s, 'record', [4, 'PaidOut', '600'], { cookie: treasurer })));
  same(out.map(x => x.status).sort(), [200, 409, 409], 'coop: savings are paid out once');
  same((({ savings, due }) => [savings, due])((await rpc(s, 'myBook', [], { cookie: omar })).json.result), [40000, 150000], 'coop: the book is right');
  await s.stop();
}

// A public demo: DEMO_LOGIN=on shows the accounts and their password in production too, and only then
if (wanted('kanban') || wanted('open')) {
  const env = { ...PRODUCTION, DEMO_LOGIN: 'on' };
  const s = await start('kanban', { env });
  const p = await open(s, '/login');
  check(p.all('.demo-btn').length === 6 && p.find('[type=password]').value === env.DEMO_PASSWORD, 'kanban: a public demo shows its accounts', p.find('[type=password]')?.value);
  p.close();
  const taken = await called(s, 'switchUser', [1], 200, 'one press takes an account of a public demo');
  same((await ask(s, '/', { cookie: taken.cookie })).status, 200, 'kanban: and it is signed in');
  same((await ask(s, '/', { headers: { accept: 'text/html' } })).status, 302, 'kanban: nobody is signed in unasked');
  await s.stop();
  const closed = await start('kanban', { env: PRODUCTION });
  const q = await open(closed, '/login');
  check(q.all('.demo-btn').length === 0 && q.find('[type=password]').value === '' && !q.html.includes(PRODUCTION.DEMO_PASSWORD), 'kanban: without DEMO_LOGIN the page shows neither');
  q.close();
  await closed.stop();
}
done('demos');
