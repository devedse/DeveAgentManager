const playwright = (await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright') as typeof import('playwright'));
import assert from 'node:assert/strict';

// What is left of subscription logins (docs/login-usage.md): the Usage page, a login's details, the top bar, the bell,
// an agent's toolbar, New agent and the Continue with menu, which must not get longer by it.
const engine = process.env.DAM_TEST_BROWSER ?? 'chromium';
const browser = await playwright[engine].launch();
const base = process.env.DAM_TEST_URL ?? 'http://127.0.0.1:5099';
const shots = process.env.DAM_TEST_SHOTS;
const now = new Date('2026-12-21T21:40:00Z');
const at = (text: string) => new Date(text + '+01:00').toISOString();
const id = (n: number) => `00000000-0000-0000-0000-0000000000${n}`;
const login = (n, harnessId, name, agentCount, short, week, extra = {}) => ({ accountId: id(n), harnessId, name, username: 'alice', isDefault: false, access: 'Manage', plan: null, extra: null,
    short: short && { minutes: 300, usedPercent: short[0], resetsAt: short[1] }, week: week && { minutes: 10080, usedPercent: week[0], resetsAt: week[1] },
    readAt: new Date(now.getTime() - 120000).toISOString(), problem: null, agentCount, runsOutAt: null, blockedUntil: null, runsOutSoon: false, canExceed: false, alert: false, ...extra });
const usage = [
    login(11, 'claude', 'Max', 2, [42, at('2026-12-22T00:50')], [61, at('2026-12-24T09:00')], { isDefault: true }),
    login(12, 'claude', 'Team', 1, [12, at('2026-12-22T02:10')], [23, at('2026-12-27T18:00')]),
    login(13, 'codex', 'Plus', 2, [0, null], [90, at('2026-12-26T23:33')], { plan: 'Plus', extra: '2 saved resets', runsOutAt: at('2026-12-22T04:00'), runsOutSoon: true, alert: true }),
    login(14, 'codex', 'Pro', 2, [100, at('2026-12-21T23:55')], [44, at('2026-12-25T14:00')], { plan: 'Pro', blockedUntil: at('2026-12-21T23:55') }),
    login(15, 'grok', 'Personal', 1, null, [13, at('2026-12-23T22:10')], { plan: 'SuperGrok', readAt: new Date(now.getTime() - 5 * 3600000).toISOString() }),
    login(16, 'grok', 'New', 0, null, null, { readAt: null, problem: 'Grok refused to show this login\'s usage (403).' }),
];
const share = (n, agent, name, percent, session = null, agentName = null) => ({ accountId: id(n), agentId: agent && id(agent), sessionId: session && id(session), name, agentName, percent });
const history = { agents: [share(13, 21, 'billing', 52), share(13, 22, 'api-gateway', 38), share(11, 23, 'web-shop', 38), share(14, 24, 'mobile-app', 27), share(11, null, 'Other agents', 23)],
    weeks: [{ accountId: id(11), weeks: [72, 88, 64, 91, 79] }, { accountId: id(13), weeks: [100, 100, 83, 100, 97] }, { accountId: id(14), weeks: [47, 66] }] };
const points = [[1, 4], [3, 11], [5, 15], [19, 22], [21, 28], [23, 31], [25, 38], [27, 46], [30, 55], [33, 61], [36, 74], [40, 82], [44, 90]]
    .map(([hours, usedPercent]) => ({ at: new Date(Date.parse(at('2026-12-19T23:33')) + hours * 3600000).toISOString(), usedPercent }));
const detail = { login: usage[2], points, shortWindows: [['2026-12-20T04:33', 95], ['2026-12-20T23:00', 100], ['2026-12-21T04:00', 100], ['2026-12-21T09:00', 96], ['2026-12-21T15:10', 86]]
    .map(([end, usedPercent]) => ({ minutes: 300, usedPercent, resetsAt: at(end as string) })),
    conversations: [share(13, 21, 'Rework invoice export', 36, 31, 'billing'), share(13, 22, 'Review pull requests', 26, 32, 'api-gateway'), share(13, 21, 'Fix flaky tests', 16, 33, 'billing'), share(13, null, 'Other conversations', 12)], totalPercent: 90 };
// A saved reset was used on Sunday evening: the week still ends on Saturday.
const restartedAt = at('2026-12-20T18:33');
const restarted = { ...detail, login: { ...usage[2], week: { ...usage[2].week, usedPercent: 52, restartedAt }, runsOutAt: at('2026-12-23T00:30'), extra: null }, totalPercent: 136,
    points: [...points.slice(0, 3).map((p, i) => ({ ...p, usedPercent: [21, 55, 84][i] })), { at: restartedAt, usedPercent: 0 }, ...points.slice(5).map(p => ({ ...p, usedPercent: Math.round((p.usedPercent - 28) * .84) }))] };
const errors: string[] = [];
let listed: unknown[] = usage, detailed: unknown = detail, slow = 0, failing = false;
const posts: { path: string; body: any }[] = [];
try {
    const context = await browser.newContext({ viewport: { width: 1440, height: 1000 }, timezoneId: 'Europe/Amsterdam' });
    context.setDefaultTimeout(15000);
    const page = await context.newPage();
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => { if (message.type() === 'error' && message.text().includes('Unhandled exception')) errors.push(message.text()); });
    await page.goto(base + '/login');
    await page.locator('input[name="username"]').fill('admin');
    await page.locator('input[name="password"]').fill(process.env.DAM_TEST_PASSWORD ?? 'preview-test-only');
    await Promise.all([page.waitForURL(base + '/'), page.locator('button[type="submit"]').click()]);
    const info = await (await context.request.get(base + '/api/info')).json();
    const me = await (await context.request.get(base + '/api/me')).json();
    const time = now.toISOString();
    const agent = (n, name, harnessId, account) => ({ id: id(n), runnerId: id(10), ownerId: me.id, ownerName: 'Test user', access: 'Owner', runnerName: 'runner-01', runnerState: 'Ready', runnerHarnessIds: ['claude', 'codex', 'grok', 'pi'],
        runnerToolIds: [], name, harnessId, workingDirectory: '/work/' + name, state: 'Running', accountId: account.accountId, accountName: account.name, accountUsername: 'alice', runningAccountId: account.accountId, runningAccountName: account.name,
        runningAccountUsername: 'alice', loginOwnerId: me.id, loginOwnerName: 'Test user', createdAt: time, updatedAt: time, canUseRunner: true,
        activity: { status: name === 'billing' ? 'Working' : 'Ready', reason: '', since: time } });
    const agents = [agent(21, 'billing', 'codex', usage[2]), agent(22, 'api-gateway', 'codex', usage[2]), agent(23, 'web-shop', 'claude', usage[0]), agent(24, 'mobile-app', 'codex', usage[3])];
    const accounts = usage.map(l => ({ id: l.accountId, harnessId: l.harnessId, name: l.name, kind: 'Subscription', createdById: me.id, createdByUsername: 'alice', isDefault: l.isDefault, enabled: true, access: 'Manage', createdAt: time, updatedAt: time }));
    const runner = { id: id(10), name: 'runner-01', ownerId: me.id, ownerName: 'Test user', access: 'Owner', providerId: 'existing', kind: 'Headless', state: 'Ready', host: 'runner.test', cores: 4, memoryMb: 8192, diskGb: 64,
        agents: [], harnessIds: ['claude', 'codex', 'grok'], toolIds: [], createdAt: time, updatedAt: time };
    await context.route('**/api/**', async route => {
        const path = new URL(route.request().url()).pathname;
        if (path === '/api/me' || path.startsWith('/api/me/') || path === '/api/build' || path === '/api/diagnostics/cpu') return route.continue();
        if (route.request().method() === 'POST') {
            posts.push({ path, body: route.request().postDataJSON() });
            if (path === `/api/usage/${id(13)}/dismiss`) listed = usage.map(l => ({ ...l, alert: false }));
            return path.includes(id(22)) ? route.fulfill({ status: 400, json: { detail: 'The login is not available to its owner.' } }) : route.fulfill({ status: 204 });
        }
        if (path.startsWith('/api/usage') && failing) return route.fulfill({ status: 500, json: { detail: 'The usage could not be read.' } });
        if (path.startsWith('/api/usage') && slow) await new Promise(resolve => setTimeout(resolve, slow));
        if (path.endsWith('/icon')) return route.fulfill({ status: 404 });
        const one = agents.find(a => path === `/api/agents/${a.id}`);
        return route.fulfill({ json: path === '/api/info' ? info : path === '/api/usage' ? listed : path === '/api/usage/history' ? history : path === `/api/usage/${id(13)}` ? detailed
            : path === '/api/agents' ? agents : path === '/api/accounts' ? accounts : path === '/api/runners' ? [runner] : one ?? (path.endsWith('/tasks') ? { revision: 0, updatedAt: null, tasks: [] }
            : path.endsWith('/limit/automatic') ? { enabled: false, sent: 0 } : path.endsWith('/limit') || path.endsWith('/session') ? null : []) });
    });
    await context.routeWebSocket('**/ws/terminal?**', ws => ws.send(JSON.stringify({ type: 'ready', tty: '/dev/pts/99' })));
    await page.clock.setFixedTime(now);
    const open = async (path: string, width = 1440, height = 1000, theme = 'dark') => {
        await page.setViewportSize({ width, height });
        await page.evaluate(value => localStorage.setItem('dam-theme', value), theme).catch(() => { });
        await page.goto(base + path);
        await page.evaluate(value => document.documentElement.dataset.theme = value, theme);
        errors.length = 0;
    };
    const shot = async (name: string) => { if (shots) { await page.waitForTimeout(500); await page.screenshot({ path: `${shots}/${name}.png` }); } };
    const fits = async (what: string) => assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${what} fits its width`);

    // Loading and failing never look like "nothing connected".
    slow = 1500;
    await open('/usage');
    await page.locator('.page .loading-placeholder').waitFor();
    assert.equal(await page.getByText('No subscription logins yet').count(), 0);
    slow = 0; failing = true;
    await open('/usage');
    await page.locator('.page .loading-error').getByText('The usage could not be read.').waitFor();
    failing = false;
    await page.locator('.page .loading-error').getByRole('button', { name: 'Retry' }).click();

    const row = (name: string) => page.locator('.lu-row').filter({ has: page.locator('.lu-name', { hasText: new RegExp(`^${name}$`) }) });
    await row('Max').waitFor();
    assert.deepEqual(await page.locator('.lu-row .lu-name').allInnerTexts(), usage.map(l => l.name));
    assert.match(await page.locator('.lu-callout').innerText(), /Plus runs out around 04:00|Plus runs out around Tue 04:00/);
    assert.match(await page.locator('.lu-callout').innerText(), /Its 2 agents would wait until Sat 23:33\./);
    assert.equal(await page.locator('.lu-callout button').count(), 0, 'the other Codex login is waiting, so there is nothing to switch to');
    assert.deepEqual(await row('Plus').locator('.lu-lane-label').allInnerTexts(), ['Runs out Tue 04:00', 'Back Sat 23:33']);
    assert.deepEqual(await row('Team').locator('.lu-lane-label').allInnerTexts(), ['Resets Sun 18:00']);
    assert.match((await row('Pro').locator('.lu-lane-label').allInnerTexts())[0], /^Waiting until 23:55, then 2 agents can continue$/);
    assert.match(await row('New').innerText(), /Grok refused to show this login's usage \(403\)/);
    assert.match(await row('Personal').innerText(), /read 5h ago/);
    assert.equal(await row('Plus').locator('.lu-seg-warn').count(), 1);
    assert.equal(await page.locator('.lu-share').count(), 5);
    const pace = (marks: Element[]) => marks.map(mark => mark.getAttribute('title'));
    assert.deepEqual(await row('Max').locator('.lu-meter u').evaluateAll(pace), ['An even pace would be at 57% now', 'An even pace would be at 65% now'], '5 hours and week');
    assert.equal(await row('Plus').locator('.lu-meter u').count(), 1, 'no pace for a 5-hour window that has not started');
    assert.equal(await page.locator('.lu-week-full').count(), 3);
    const inside = () => page.evaluate(() => [...document.querySelectorAll('.lu-lane')].flatMap(lane => { const box = lane.getBoundingClientRect(); const labels = [...lane.querySelectorAll('.lu-lane-label')].map(l => l.getBoundingClientRect()).filter(r => r.width);
        return [...labels.filter(l => l.left < box.left - 1 || l.right > box.right + 1).map(() => 'outside'), ...labels.flatMap((l, i) => labels.slice(i + 1).filter(m => l.left < m.right && m.left < l.right).map(() => 'overlap'))]; }));
    await shot('usage-dark');
    for (const width of [1440, 1100, 960, 761]) {
        await page.setViewportSize({ width, height: 1000 });
        for (const period of ['12 hours', '7 days']) {
            await page.getByRole('button', { name: period, exact: true }).click();
            await page.waitForTimeout(100);
            assert.deepEqual(await inside(), [], `labels at ${width}px, ${period}`);
        }
        await fits(`the Usage page at ${width}px`);
    }
    await page.setViewportSize({ width: 1440, height: 1000 });
    await page.getByRole('button', { name: '12 hours', exact: true }).click();
    assert.deepEqual(await row('Max').locator('.lu-lane-label').allInnerTexts(), ['5-hour reset Tue 00:50']);
    await shot('usage-12-hours');
    await page.getByRole('button', { name: '7 days', exact: true }).click();

    // A login's details.
    await row('Plus').click();
    const dialog = page.getByRole('dialog');
    await dialog.locator('.lu-line').waitFor({ state: 'attached' });
    assert.match(await dialog.locator('.lu-story').innerText(), /^90% of the week is used after 1d 23h\. At this pace it runs out around Tue 04:00; it resets Sat 23:33\. What is left is less than one full 5-hour window\. Also available: 2 saved resets\.$/);
    assert.equal(await dialog.locator('.lu-window').count(), 5);
    assert.equal(await dialog.locator('.lu-window.lu-full').count(), 2);
    assert.equal(await dialog.getByRole('link', { name: 'Rework invoice export' }).getAttribute('href'), `sessions/${id(31)}`);
    assert.equal(await dialog.locator('.lu-chart-reset').count(), 0);
    await shot('details-dark');
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'detached' });

    // After an early reset the line comes down, ends at what is used now, and the pace starts over.
    detailed = restarted;
    for (const [width, height] of [[1440, 1000], [390, 844]]) {
        await page.setViewportSize({ width, height });
        await row('Plus').click();
        await dialog.locator('.lu-line').waitFor({ state: 'attached' });
        assert.match(await dialog.locator('.lu-story').innerText(), /^52% of the week is used in the 1d 4h since it was reset early \(Sun 18:33\)\. At this pace it runs out around Wed 00:30; it resets Sat 23:33\. What is left is about 2 full 5-hour windows\.$/);
        const heights = [...(await dialog.locator('.lu-line').getAttribute('d')).matchAll(/V([\d.]+)/g)].map(match => Number(match[1]));
        assert.ok(heights.includes(16) && heights.indexOf(100) > heights.indexOf(16), 'the line drops to nothing used');
        assert.equal(heights.at(-1), 48, 'the line ends where the dot is');
        assert.equal((await dialog.locator('.lu-even').getAttribute('d')).match(/M/g).length, 2, 'an even pace starts over');
        assert.equal(await dialog.locator('.lu-chart-reset').innerText(), 'Reset early');
        await shot(`details-early-reset-${width}`);
        await page.keyboard.press('Escape');
        await dialog.waitFor({ state: 'detached' });
    }
    detailed = detail;
    await page.setViewportSize({ width: 1440, height: 1000 });

    // The bell: dismissing hides it until the next week.
    await page.getByLabel('Agents needing attention: 1').click();
    await page.locator('.attention-row').getByText('Around Tue 04:00 at this pace. It resets Sat 23:33.').waitFor();
    await shot('bell');
    await page.getByRole('button', { name: 'Dismiss Plus notification' }).click();
    await page.getByText('Nothing needs attention').waitFor();
    assert.ok(posts.some(p => p.path === `/api/usage/${id(13)}/dismiss`));
    await page.keyboard.press('Escape');

    // The top bar.
    await open('/agents');
    await page.getByLabel('Usage of your subscriptions').click();
    const glance = page.locator('.lu-glance');
    await glance.getByText('Runs out Tue 04:00, back Sat 23:33').waitFor();
    await glance.getByText('Waiting until 23:55').waitFor();
    await shot('glance');
    await glance.getByRole('link', { name: 'Open Usage' }).click();
    await page.waitForURL(base + '/usage');

    // Switching the agents of a login that runs out, now that another one has room.
    listed = usage.map(l => l.name === 'Pro' ? { ...l, blockedUntil: null, short: { ...l.short, usedPercent: 20 } } : l);
    await open('/usage');
    await page.getByRole('button', { name: 'Switch its agents…' }).click();
    await dialog.getByText('Working now').waitFor();
    assert.equal(await dialog.getByRole('radio').count(), 1, 'only other Codex logins');
    await shot('switch-agents');
    await dialog.getByRole('button', { name: 'Switch 2 agents' }).click();
    await dialog.getByText('Switched', { exact: true }).waitFor();
    await dialog.getByText('The login is not available to its owner.').waitFor();
    assert.deepEqual(posts.filter(p => p.path.endsWith('/switch')).map(p => p.body), [{ harnessId: 'codex', accountId: id(14) }, { harnessId: 'codex', accountId: id(14) }]);
    await dialog.getByRole('button', { name: 'Switch 1 agent' }).waitFor();
    await dialog.getByRole('button', { name: 'Close', exact: true }).last().click();
    listed = usage;

    // An agent's toolbar.
    await open(`/agents/${id(23)}`);
    const chip = page.locator('.lu-chip');
    await chip.waitFor();
    assert.equal((await chip.innerText()).replace(/\s+/g, ' '), '5h42% Week61%');
    await chip.click();
    await page.locator('.lu-chip-panel').getByText('resets Thu 09:00').waitFor();
    assert.equal(await page.locator('.lu-chip-panel .lu-meter u').count(), 2, 'even pace for 5 hours and week');
    await shot('chip');
    await page.locator('.lu-chip-panel').getByRole('button', { name: 'Switch login…' }).click();
    const menu = page.locator('.switch-menu:visible');
    await menu.locator('.switch-usage').first().waitFor();
    await shot('continue-with');
    assert.match(await menu.getByRole('button', { name: /alice · Max/ }).innerText(), /\(your default\)\s+\(now\)[\s\S]*61%/);
    assert.match(await menu.getByRole('button', { name: /alice · Plus/ }).innerText(), /90%[\s\S]*back Sat 23:33/);
    assert.match(await menu.getByRole('button', { name: /alice · Pro/ }).innerText(), /44%[\s\S]*back 23:55/);
    assert.equal(await menu.getByRole('button', { name: /alice · Team/ }).locator('.switch-usage-back').count(), 0, 'no time while there is room');
    await page.keyboard.press('Escape');

    // The menu is as long as it was without usage.
    const heights = async (width: number) => {
        await open(`/agents/${id(23)}`, width, 900);
        await page.locator('.switch-chip').click();
        await menu.getByRole('button', { name: /alice · Personal/ }).first().waitFor();
        if (listed.length) await menu.locator('.switch-usage').first().waitFor();
        await page.waitForTimeout(300);
        const box = await menu.boundingBox();
        assert.ok(box.x >= 0 && box.x + box.width <= width + 1, `the menu fits ${width}px`);
        if (listed.length && width === 390) await shot('continue-with-phone');
        return menu.locator('.switch-option').evaluateAll(rows => rows.map(r => Math.round(r.getBoundingClientRect().height)));
    };
    accounts[0].name = 'Personal'; // As long as real names get.
    for (const width of [1440, 390, 360, 320]) {
        listed = [];
        const before = await heights(width);
        listed = usage;
        assert.deepEqual(await heights(width), before, `rows of the Continue with menu at ${width}px`);
    }
    accounts[0].name = 'Max';

    // New agent.
    await open('/agents');
    await page.getByRole('button', { name: /New agent/ }).first().click();
    const picker = dialog.locator('.lu-picker');
    await picker.getByText('Lasts until Sun 18:00').waitFor();
    assert.match(await picker.locator('.lu-pick', { hasText: 'Team' }).innerText(), /Most room/);
    assert.equal(await picker.getByRole('radio').first().isChecked(), true, 'the default login stays selected');
    await picker.getByRole('radio').first().focus();
    await page.keyboard.press('ArrowDown');
    assert.equal(await picker.getByRole('radio').nth(1).isChecked(), true);
    await shot('new-agent');

    // Light, and phones.
    await open('/usage', 1440, 1000, 'light');
    await row('Max').waitFor();
    await shot('usage-light');
    await row('Plus').click();
    await dialog.locator('.lu-line').waitFor({ state: 'attached' });
    await shot('details-light');
    for (const width of [390, 320]) {
        await open('/usage', width, 844);
        await row('Plus').getByText('Runs out Tue 04:00, back Sat 23:33').waitFor();
        await fits(`the Usage page at ${width}px`);
        if (width === 390) await shot('usage-phone');
        assert.equal(await page.locator('.lu-gauge').isVisible(), false, 'phones have the page in the menu');
        await row('Plus').click();
        await dialog.locator('.lu-line').waitFor({ state: 'attached' });
        await fits(`the details at ${width}px`);
        assert.ok(await dialog.locator('.lu-chart-x span').evaluateAll(days => days.map(d => d.getBoundingClientRect()).every((box, i, all) => i === 0 || all[i - 1].right <= box.left)), `the days under the chart don't overlap at ${width}px`);
        if (width === 390) await shot('details-phone');
    }

    listed = [];
    await open('/usage');
    await page.getByText('No subscription logins yet').waitFor();
    assert.equal(await page.locator('.lu-gauge').count(), 0);
    assert.deepEqual(errors, []);
    console.log('Login usage: page, details, switching, bell, top bar, toolbar, menus and phones passed');
} catch (error) {
    if (shots) await browser.contexts()[0]?.pages()[0]?.screenshot({ path: `${shots}/failed.png` }).catch(() => { });
    if (errors.length) console.error('The Portal reported:', errors.join('\n').slice(0, 3000));
    throw error;
} finally {
    await browser.close();
}
