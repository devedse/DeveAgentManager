const playwright = (await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright') as typeof import('playwright'));
import assert from 'node:assert/strict';

// The Storage page (docs/storage.md): disks and what fills them, the filters with their sliders, selecting and deleting,
// a slow and a failing Manager or Runner, both themes and phones. The Sessions page's order by size.
const engine = process.env.DAM_TEST_BROWSER ?? 'chromium';
const browser = await playwright[engine].launch();
const base = process.env.DAM_TEST_URL ?? 'http://127.0.0.1:5099';
const shots = process.env.DAM_TEST_SHOTS;
const now = new Date('2026-12-28T10:00:00Z');
const guid = (n: number) => `00000000-0000-0000-0000-${n.toString(16).padStart(12, '0')}`;
const hex = (n: number) => guid(n).replaceAll('-', '');
const KiB = 1024, MiB = KiB * KiB, GiB = MiB * KiB;
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFElEQVR4nGNkSPnPwMDAxMDAwMAAAAxpATtNbbE/AAAAAElFTkSuQmCC', 'base64');
const daysAgo = (days: number) => new Date(now.getTime() - days * 86400000 - 3600000).toISOString();
const projects = [['mobile-app', 1], ['game-prototype', 2], ['web-shop', 3], ['api-gateway', 4]].map(([name, n]) => ({ id: hex(n as number), name, deleted: false }));
const gone = { id: 'deleted:old-landing-page', name: 'old-landing-page', deleted: true }, unknown = { id: 'unknown', name: 'Unknown project', deleted: false };
let next = 100;
const file = (name: string, note: string, bytes: number, days: number, projectId = projects[0].id) => {
    const id = next++, createdAt = daysAgo(days);
    return { key: `file:${hex(50)}:${hex(id)}`, kind: 'File', name, note, bytes, createdAt, projectId, image: null, file: { id: guid(id), sessionId: guid(50), fileName: name, caption: note, bytes, sha256: 'ab'.repeat(32), createdAt } };
};
const image = (name: string, bytes: number, days: number, projectId = projects[2].id) => {
    const id = next++, createdAt = daysAgo(days);
    return { key: `image:${hex(50)}:${hex(id)}`, kind: 'Image', name, note: 'Screenshot shared by the agent', bytes, createdAt, projectId, file: null, image: { id: guid(id), sessionId: guid(50), fileName: name, caption: '', contentType: 'image/png', bytes, createdAt } };
};
const upload = (runner: number, stamp: string, suffix: string, bytes: number, days: number, projectId: string) => ({ key: `upload:${hex(runner)}:${stamp}-0000000a${suffix}`, kind: 'Upload', name: suffix.startsWith('/') ? suffix.slice(1) : stamp + suffix,
    note: projectId === 'unknown' ? 'No conversation mentions this file' : 'You sent this to the agent', bytes, createdAt: daysAgo(days), projectId, file: null, image: null });
const managerItems = [
    ...Array.from({ length: 30 }, (_, i) => file(`game-prototype-windows-${60 - i}.zip`, `Windows build ${60 - i}. Unpack it and start the game`, (110 + i * 2) * MiB, i * 4, projects[1].id)),
    ...Array.from({ length: 12 }, (_, i) => file(`mobile-app-1.0.${80 - i}.apk`, `Android build ${80 - i}, ready to install`, (42 + i) * MiB, i * 9)),
    file('web-shop-report.pdf', 'Test results of the last run', 3 * MiB, 12, projects[2].id), file('landing.zip', 'The last version', 60 * MiB, 120, gone.id), file('LICENSE', '', 900, 3, projects[2].id),
    ...Array.from({ length: 60 }, (_, i) => image('Checkout on a phone.png', (90 + i * 31) * KiB, i * 2.5, projects[2 + i % 2].id))];
const runnerItems = [
    ...Array.from({ length: 1400 }, (_, i) => upload(10, `20261${200 + i % 28}-10${(i % 60).toString().padStart(2, '0')}00`, i % 4 ? '.jpg' : '.png', (200 + (i * 37) % 8000) * KiB, (i * 13) % 160, i % 5 ? projects[i % 4].id : 'unknown')).map((u, i) => ({ ...u, key: u.key.replace('0000000a', (i + 1).toString(16).padStart(8, '0')) })),
    upload(10, '20261220-101010', '/server.log', 8 * MiB, 8, projects[3].id)];
const place = (totalBytes: number, freeBytes: number, conversationBytes: number, items: any[], finding = false) => ({ totalBytes, freeBytes, conversationBytes, items, finding, projects: [...projects, gone, unknown] });
const errors: string[] = [];
let slow = 0, slowRunner = 0, failing = false, runnerFailing = false, finding = false, failedKey = '';
const deletes: string[][] = [];
try {
    const context = await browser.newContext({ viewport: { width: 1440, height: 1000 }, timezoneId: 'Europe/Amsterdam', hasTouch: false });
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
    const session = (n: number, title: string, project: number, days: number, bytes: number) => ({ id: guid(n), title, harnessId: 'claude', projectId: guid(project), workspaceName: projects[project - 1].name, runnerName: 'runner-01', workingDirectory: '/work/' + projects[project - 1].name,
        messageCount: 12, createdAt: daysAgo(days), updatedAt: daysAgo(days), lastSyncedAt: time, ownerId: me.id, ownerName: 'Test user', access: 'Owner', sourceSize: bytes / 2, savedSize: bytes, totalSize: bytes });
    const sessions = [session(61, 'Fix the menu', 3, 0, 4 * MiB), session(62, 'Add payments', 3, 2, 30 * MiB), session(63, 'New levels', 2, 5, 1.5 * GiB)];
    await context.route('**/api/**', async route => {
        const url = new URL(route.request().url()), path = url.pathname;
        if (path === '/api/me' || path.startsWith('/api/me/') || path === '/api/build' || path === '/api/diagnostics/cpu') return route.continue();
        if (path === '/api/storage/delete') {
            const keys: string[] = route.request().postDataJSON().keys;
            deletes.push(keys);
            const all = [...managerItems, ...runnerItems], deleted = keys.filter(k => k !== failedKey);
            return route.fulfill({ json: { deleted, bytes: all.filter(i => deleted.includes(i.key)).reduce((sum, i) => sum + i.bytes, 0), failed: keys.filter(k => k === failedKey).map(key => ({ key, message: 'The Runner could not be reached.' })) } });
        }
        if (path === '/api/storage') {
            if (failing) return route.fulfill({ status: 500, json: { detail: 'The storage could not be read.' } });
            if (slow) await new Promise(resolve => setTimeout(resolve, slow));
            return route.fulfill({ json: { manager: place(64 * GiB, 26 * GiB, 9 * GiB, managerItems), runners: [{ id: guid(10), name: 'runner-01', state: 'Ready', totalBytes: 296 * GiB, freeBytes: 34 * GiB }, { id: guid(11), name: 'runner-02', state: 'Stopped', totalBytes: 160 * GiB, freeBytes: 89 * GiB }] } });
        }
        if (path === '/api/storage/finding') return route.fulfill({ json: { running: finding, percent: 40 } });
        if (path === `/api/storage/runners/${guid(10)}`) {
            if (slowRunner) await new Promise(resolve => setTimeout(resolve, slowRunner));
            return runnerFailing ? route.fulfill({ status: 400, json: { detail: 'The Runner did not answer.' } }) : route.fulfill({ json: place(296 * GiB, 33 * GiB, 11 * GiB, runnerItems, finding) });
        }
        if (path.endsWith('/image') || path.includes('/images/')) return url.searchParams.get('name')?.includes('00000001.') ? route.fulfill({ status: 404 }) : route.fulfill({ body: png, contentType: 'image/png' });
        return route.fulfill({ json: path === '/api/info' ? info : path === '/api/sessions' ? sessions : path.endsWith('/preview') ? { text: 'hello' } : [] });
    });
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
    const disk = (name: string) => page.locator('.st-disk').filter({ has: page.locator('.st-disk-pick b', { hasText: name }) });
    const all = page.locator('.st-all');
    const chip = (name: string) => page.locator('.st-chip', { hasText: name });
    const slider = (name: string) => page.getByRole('slider', { name, exact: true });
    const heading = async (pattern: RegExp) => { await all.getByText(pattern).waitFor(); };
    // The page also loads again by itself once its live connection is up, which can take the button away first.
    const retry = async (button: ReturnType<typeof disk>, repaired: () => void) => { await button.click({ trial: true }); repaired(); await button.click({ timeout: 3000 }).catch(() => { }); };
    // Playwright's click checks what is on top: the whole row is its checkbox.
    const rows = page.locator('.st-row');

    // Loading and failing never look empty; a slow Runner leaves the rest usable.
    slow = 1500; slowRunner = 2500;
    await open('/storage');
    await page.locator('.page .loading-placeholder').waitFor();
    assert.equal(await page.getByText('Nothing to clean up').count(), 0);
    await disk('runner-01').getByText('Loading your uploads').waitFor();
    assert.ok(await disk('runner-01').locator('.st-disk-pick').isDisabled());
    assert.match(await disk('runner-01').innerText(), /34 of 296 GiB free, almost full/, 'the last measurement shows meanwhile');
    await heading(/Select all 105 items/);
    await heading(/Select all 1,506 items/);
    slow = slowRunner = 0; failing = true;
    await open('/storage');
    await page.locator('.page .loading-error').getByText('The storage could not be read.').waitFor();
    runnerFailing = true;
    await retry(page.locator('.page .loading-error').getByRole('button', { name: 'Retry' }), () => failing = false);
    await disk('runner-01').getByText("Couldn't list its uploads.").waitFor();
    await retry(disk('runner-01').getByRole('button', { name: 'Retry' }), () => runnerFailing = false);
    await heading(/Select all 1,506 items/);

    // Disks: how full, with what, and the largest first below.
    assert.match(await disk('Manager').innerText(), /26 of 64 GiB free/);
    assert.match(await disk('runner-02').innerText(), /89 of 160 GiB free\s+Stopped: its uploads can't be listed now/);
    assert.deepEqual(await disk('Manager').locator('.st-disk-bar .st-bar i').evaluateAll(parts => parts.map(part => part.className)), ['st-conversations', 'st-files', 'st-images', 'st-rest']);
    assert.deepEqual(await disk('runner-01').locator('.st-disk-bar .st-bar i').evaluateAll(parts => parts.map(part => part.className)), ['st-conversations', 'st-uploads', 'st-rest']);
    assert.equal(await rows.count(), 40);
    assert.match(await rows.first().innerText(), /game-prototype-windows-31\.zip/);
    await shot('storage-dark');
    await disk('Manager').locator('.st-disk-bar').hover();
    const tip = page.locator('.st-breakdown-tip.mud-popover-open');
    await tip.waitFor();
    assert.match(await tip.innerText(), /Manager: what fills the 64 GiB\s+38 GiB used\s+59%\s+9 GiB Conversations\s+14%/);
    assert.match(await tip.innerText(), /Shared files\s+\d+%[\s\S]*Shared images\s+<1%[\s\S]*Everything else\s+\d+%[\s\S]*26 GiB free\s+41%/);
    await shot('storage-breakdown');
    await page.mouse.move(5, 5);
    await tip.waitFor({ state: 'hidden' });
    await disk('runner-01').locator('.st-disk-bar').focus();
    await tip.getByText('Your uploads').waitFor();
    await page.keyboard.press('Escape');
    await tip.waitFor({ state: 'hidden' });

    // Filters: any number of each; every filter's own numbers leave it out.
    await disk('Manager').click({ position: { x: 300, y: 66 } });
    await heading(/Select all 105 items/);
    assert.match(await disk('runner-01').locator('.st-disk-note').innerText(), /GiB in the list below/);
    await chip('Shared files').click();
    await chip('Shared images').click();
    await heading(/Select all 105 items/);
    await chip('Shared images').click();
    await heading(/Select all 45 items/);
    await page.locator('.st-drop-button', { hasText: 'All projects' }).click();
    const options = page.locator('.st-option');
    assert.match(await options.first().innerText(), /game-prototype\s+4.1 GiB/, 'the largest project first');
    assert.match(await options.filter({ hasText: 'old-landing-page' }).innerText(), /deleted/);
    await options.filter({ hasText: 'mobile-app' }).click();
    await options.filter({ hasText: 'web-shop' }).click();
    await heading(/Select all 14 items/);
    await shot('storage-projects');
    await page.keyboard.press('Escape');
    assert.equal(await page.locator('.st-pop').count(), 0);
    assert.equal(await page.locator('.st-drop-button').first().innerText(), '2 projects');
    await page.locator('.st-drop-button', { hasText: 'All types' }).click();
    assert.deepEqual((await options.locator('> span:not(.st-tick):not(.st-option-bar)').allInnerTexts()).map(t => t.trim()).sort(), ['.apk', '.jpg', '.log', '.pdf', '.png', '.zip', 'No extension']);
    await options.filter({ hasText: '.pdf' }).click();
    await heading(/Select all 1 item 3 MiB|Select all 1 item\s+3 MiB/);
    await page.getByRole('button', { name: 'Done' }).click();
    await page.getByRole('button', { name: 'Clear filters' }).click();
    await heading(/Select all 1,506 items/);

    // Sliders: with keys, and by dragging; the handles never cross.
    await slider('Size from').focus();
    for (let i = 0; i < 12; i++) await page.keyboard.press('ArrowRight');
    await page.locator('.st-range output', { hasText: '100 MiB or larger' }).waitFor();
    assert.equal(await slider('Size from').getAttribute('aria-valuetext'), '100 MiB');
    await heading(/Select all 30 items/);
    await slider('Size to').focus();
    for (let i = 0; i < 6; i++) await page.keyboard.press('ArrowLeft');
    await page.locator('.st-range output', { hasText: '100 MiB to 250 MiB' }).waitFor();
    assert.equal(await slider('Size to').inputValue(), '13', 'it stops one step from the other');
    await page.keyboard.press('End');
    const age = (await page.locator('.st-range').nth(1).locator('.st-track').boundingBox())!;
    await page.mouse.move(age.x, age.y + 11);
    await page.mouse.down();
    await page.mouse.move(age.x + age.width * 9 / 16, age.y + 11, { steps: 6 });
    await page.mouse.up();
    await page.locator('.st-range output', { hasText: 'Older than 30 days' }).waitFor();
    await heading(/Select all 22 items/);
    assert.deepEqual(await page.locator('.st-range').first().locator('.st-hist i.in').count(), 3);
    await shot('storage-old-and-large');

    // Selecting and deleting. The Manager can't delete one of them.
    await all.click();
    await page.locator('.st-act').getByText('22 items').waitFor();
    assert.equal(await all.getAttribute('aria-checked'), 'true');
    await rows.nth(3).click({ position: { x: 300, y: 20 } });
    await page.locator('.st-act').getByText('21 items').waitFor();
    assert.equal(await all.getAttribute('aria-checked'), 'mixed');
    await shot('storage-selected');
    await page.getByRole('button', { name: 'Delete…' }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByText('Delete 21 items?').waitFor();
    assert.match(await dialog.innerText(), /This frees 3 GiB on the Manager\.\s+game-prototype\s+21 items, 3 GiB\s+Conversations stay/);
    await shot('storage-confirm');
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(deletes.length, 0);
    await page.getByRole('button', { name: 'Delete…' }).click();
    failedKey = managerItems.find(i => i.name === 'game-prototype-windows-31.zip')!.key;
    await dialog.getByRole('button', { name: 'Delete 21 items' }).click();
    await page.getByText('Deleted 20 items, freed 2.8 GiB').waitFor();
    await page.getByText('1 item could not be deleted. The Runner could not be reached.').waitFor();
    assert.equal(deletes.flat().length, 21);
    await heading(/Select all 2 items/);
    await page.getByRole('button', { name: 'Clear filters' }).click();
    await heading(/Select all 1,486 items/);
    assert.match(await disk('Manager').innerText(), /29 of 64 GiB free/);
    failedKey = '';

    // Many at once go in parts, and each place on its own.
    deletes.length = 0;
    await all.click();
    await page.getByRole('button', { name: 'Delete…' }).click();
    assert.match(await dialog.innerText(), /This frees [\d.]+ GiB on runner-01 and [\d.]+ GiB on the Manager|This frees [\d.]+ GiB on the Manager and [\d.]+ GiB on runner-01/);
    await dialog.getByRole('button', { name: 'Delete 1,486 items' }).click();
    await page.getByText('Nothing to clean up').waitFor();
    assert.ok(deletes.length >= 7 && deletes.every(keys => keys.length <= 250 && new Set(keys.map(k => k.startsWith('upload:'))).size === 1));

    // Order, viewing and a picture that is missing.
    await open('/storage');
    await heading(/Select all 1,506 items/);
    await page.locator('.st-head .st-age').click();
    assert.match(await rows.first().innerText(), /5 months/);
    await page.locator('.st-head .st-project').click();
    assert.match(await rows.first().innerText(), /api-gateway/);
    await chip('Your uploads').click();
    await page.locator('.st-head .st-size').click();
    await rows.first().getByRole('button', { name: /^View/ }).click();
    await dialog.locator('img').waitFor();
    assert.match((await dialog.locator('img').getAttribute('src'))!, /^api\/storage\/runners\/[0-9a-f-]+\/image\?name=2026/);
    await dialog.getByRole('button', { name: 'Close' }).last().click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(await page.locator('.st-picked').count(), 0, 'viewing does not select');
    await page.getByRole('button', { name: 'Show 40 more' }).click();
    assert.equal(await rows.count(), 80);

    // Older uploads' projects are looked up in the background.
    finding = true;
    await open('/storage');
    await page.getByText('Finding out which projects your older uploads belong to, 40% done').waitFor();
    finding = false;
    await page.locator('.st-finding').waitFor({ state: 'detached' });

    // Every width, both themes; the menu and the Sessions page.
    for (const width of [1440, 1181, 1080, 900, 681]) {
        await page.setViewportSize({ width, height: 1000 });
        await page.waitForTimeout(100);
        await fits(`the Storage page at ${width}px`);
        const overlaps = await page.evaluate(() => [...document.querySelectorAll('.st-axis')].flatMap(axis => { const labels = [...axis.querySelectorAll('span')].map(l => l.getBoundingClientRect()).filter(r => r.width); return labels.filter((l, i) => i > 0 && labels[i - 1].right > l.left); }).length);
        assert.equal(overlaps, 0, `slider labels at ${width}px`);
    }
    await open('/storage', 1440, 1000, 'light');
    await heading(/Select all 1,506 items/);
    await shot('storage-light');
    await disk('runner-01').locator('.st-disk-bar').hover();
    await tip.waitFor();
    await shot('storage-breakdown-light');
    for (const width of [430, 390, 320]) {
        await open('/storage', width, 844);
        await heading(/Select all 1,506 items/);
        await fits(`the Storage page at ${width}px`);
        if (width === 390) await shot('storage-phone');
        await rows.first().scrollIntoViewIfNeeded();
        await rows.first().click({ position: { x: 150, y: 20 } });
        await page.locator('.st-act').getByText('1 item').waitFor();
        if (width === 390) await shot('storage-phone-selected');
        await page.locator('.st-drop-button').first().click();
        await fits(`the project filter at ${width}px`);
        assert.ok(await page.locator('.st-drop-button > span').evaluateAll(names => names.every(name => name.scrollWidth <= name.clientWidth)), 'the filters can be read');
        const pop = (await page.locator('.st-pop').boundingBox())!;
        assert.ok(pop.x >= 0 && pop.x + pop.width <= width, 'the project filter stays on the screen');
        if (width === 390) await shot('storage-phone-projects');
        await page.keyboard.press('Escape');
        await disk('Manager').locator('.st-disk-bar').click();
        await tip.waitFor();
        const box = (await tip.boundingBox())!;
        assert.ok(box.x >= 0 && box.x + box.width <= width, 'what fills a disk stays on the screen');
        if (width === 390) await shot('storage-phone-breakdown');
        await page.keyboard.press('Escape');
    }
    await open('/sessions');
    await page.getByText('3 sessions · 1.5 GiB').first().waitFor();
    assert.match(await page.locator('.agent-table .session-group-heading').first().innerText(), /web-shop · 2 sessions · 34 MiB/);
    await page.getByText('Largest first').click();
    await page.waitForURL(/sort=size/);
    await page.locator('.agent-table .session-group-heading').first().getByText('game-prototype', { exact: true }).waitFor();
    assert.deepEqual(await page.locator('.agent-table .list-title').allInnerTexts(), ['New levels', 'Add payments', 'Fix the menu']);
    await shot('sessions-by-size');
    await page.setViewportSize({ width: 360, height: 800 });
    await page.waitForTimeout(100);
    await shot('sessions-phone');
    await fits('the Sessions page on a phone');
    assert.deepEqual(errors, []);
    console.log('storage: ok');
} finally { await browser.close(); }
