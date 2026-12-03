// A Runner set up with an older setup says what the newer one adds (Runners page, its card, Update all's badge, the
// Runner page), and the Runner page shows its memory guard (earlyoom): whether it runs, when it acts and what it
// stopped; a guard that stopped with an error shows on the card too. Mocked Runners on a disposable Manager, both
// themes, desktop and phone widths.
import assert from 'node:assert/strict';
import { mkdirSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
const playwright = (await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright') as typeof import('playwright'));
const base = process.env.DAM_TEST_URL ?? 'http://127.0.0.1:19081';
const password = process.env.DAM_TEST_PASSWORD ?? 'preview-test-only';
const shots = process.env.DAM_TEST_SCREENSHOTS;
const outdatedId = '00000000-0000-0000-0000-0000000000a1', currentId = '00000000-0000-0000-0000-0000000000a2';
const browser = await playwright.chromium.launch();
const at = new Date().toISOString();
const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60000).toISOString();
try {
    for (const theme of ['light', 'dark'] as const) {
        const context = await browser.newContext({ viewport: { width: 1400, height: 1000 }, colorScheme: theme });
        await context.addInitScript(theme => localStorage.setItem('dam-theme', theme), theme);
        const page = await context.newPage();
        page.setDefaultTimeout(60000);
        const errors: string[] = [];
        page.on('pageerror', error => errors.push(error.message));
        try {
            await page.goto(base + '/login');
            await page.locator('input[name="username"]').fill('admin');
            await page.locator('input[name="password"]').fill(password);
            await Promise.all([page.waitForURL(url => !url.pathname.endsWith('/login')), page.locator('button[type="submit"]').click()]);
            const info = await (await context.request.get(base + '/api/info')).json();
            const me = await (await context.request.get(base + '/api/me')).json();
            const setupUpdate = [
                { version: info.setupVersion - 1, title: 'Docker', detail: 'Docker Engine with compose and buildx, for agents\' containers.' },
                { version: info.setupVersion, title: 'Memory guard', detail: 'earlyoom stops the biggest process before the Runner runs out of memory, so SSH, the agents and the desktop keep running.' },
            ];
            let memoryGuard: any = null;
            let outdated = true;
            const runner = (id: string, name: string, current: boolean) => ({
                id, name, ownerId: me.id, ownerName: 'Admin', access: 'Owner', keysOnly: false, providerId: 'existing', kind: 'Headless', state: 'Ready',
                host: name + '.test', username: 'runneruser', sshPort: 22, cores: 8, memoryMb: 34816, diskGb: 100, agents: [], harnessIds: ['claude'],
                toolIds: [], setupVersion: current || !outdated ? info.setupVersion : info.setupVersion - 2, createdAt: at, updatedAt: at,
                installedVersions: 'Claude Code 2.1.0',
                status: { powerState: 'Running', cpuUsage: 12, memoryUsedBytes: 8 * 2 ** 30, memoryTotalBytes: 34 * 2 ** 30, diskUsedBytes: 40 * 2 ** 30, diskTotalBytes: 100 * 2 ** 30 },
                updates: { software: [], softwareCheckedAt: at, systemPackageCount: 2, systemCheckedAt: at, checking: false, rebootRequired: false, systemPackages: [] },
                memoryGuard: current ? { state: 'on', stops: [] } : memoryGuard,
                setupUpdate: current || !outdated ? null : setupUpdate,
            });
            await context.route('**/api/**', route => {
                const path = new URL(route.request().url()).pathname;
                if (path === '/api/me' || path.startsWith('/api/me/') || path === '/api/build' || path === '/api/diagnostics/cpu') return route.continue();
                assert.equal(route.request().method(), 'GET', 'Looking never changes a Runner');
                const body = path === '/api/info' ? info
                    : path === '/api/runners' ? [runner(outdatedId, 'old-runner', false), runner(currentId, 'new-runner', true)]
                    : path === `/api/runners/${outdatedId}` ? runner(outdatedId, 'old-runner', false)
                    : path.endsWith('/timezone') ? { defaultTimeZoneId: 'UTC', overrideTimeZoneId: null } : [];
                return route.fulfill({ json: body });
            });
            const tip = page.locator('.help-tooltip.mud-popover-open');
            const fits = async (what: string) => assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${what}: no horizontal scroll`);

            // The Runners page: one line above the cards, and on the outdated Runner's card and its Update all.
            await page.goto(base + '/runners');
            const banner = page.locator('.setup-update-notice');
            await banner.waitFor();
            assert.match(await banner.innerText(), /Setup update for 1 Runner: Docker, Memory guard\.\s+Hold Update all to apply it\./);
            await banner.getByRole('button', { name: 'Help about the setup update' }).click();
            await tip.getByText('earlyoom stops the biggest process before the Runner runs out of memory', { exact: false }).waitFor();
            await tip.getByText('Running agents keep running.', { exact: false }).waitFor();
            await page.keyboard.press('Escape');
            await page.mouse.click(5, 5);
            const oldCard = page.locator('.runner-card', { hasText: 'old-runner' }), newCard = page.locator('.runner-card', { hasText: 'new-runner' });
            assert.equal((await oldCard.locator('.runner-card-setup').innerText()).trim(), 'Setup update: Docker, Memory guard');
            assert.equal(await newCard.locator('.runner-card-setup').count(), 0, 'A current Runner has no setup update');
            const cardUpdate = oldCard.getByRole('button', { name: 'Update all', exact: true });
            assert.equal((await cardUpdate.locator('.runner-setup-badge').innerText()).trim(), 'Setup', 'Update all stands out with a setup badge');
            assert.match(await cardUpdate.innerText(), /2 system/, 'next to the update counts');
            assert.equal(await newCard.locator('.runner-setup-badge').count(), 0);
            const describedBy = await cardUpdate.getAttribute('aria-describedby');
            assert.match(await page.locator('#' + describedBy).textContent(), /^Setup update: Docker, Memory guard\. Updates tools/, 'screen readers hear it first');
            if (shots) await page.screenshot({ path: `${shots}/runners-${theme}.png`, fullPage: true });

            // The Runner page: the notice, the badge in the header and the memory guard.
            const guard = page.locator('.memory-guard');
            const open = async (value: any) => {
                memoryGuard = value;
                await page.goto(base + `/runners/${outdatedId}`);
                await page.locator('.usage').first().waitFor();
            };
            await open(null);
            await page.locator('.setup-update-notice').getByText('Setup update', { exact: false }).waitFor();
            assert.match(await page.locator('.setup-update-notice').innerText(), /^Setup update: Docker, Memory guard\.\s+Hold Update all to apply it\.$/);
            const headerUpdate = page.locator('.page-header-actions').getByRole('button', { name: 'Update all', exact: true });
            await headerUpdate.locator('.runner-setup-badge').waitFor();
            // Before the guard was read: loading, not "no memory guard".
            assert.equal(await guard.getAttribute('aria-busy'), 'true');
            assert.equal(await guard.getByText('Loading the memory guard').count(), 1);

            await open({ state: 'not-set-up', stops: [] });
            assert.equal((await guard.locator('.memory-guard-title').innerText()).trim(), 'No memory guard yet');
            assert.equal((await guard.locator('.memory-guard-detail').innerText()).trim(), 'Update all sets it up.');

            await open({ state: 'on', stops: [{ at: minutesAgo(12), name: 'python3' }, { at: minutesAgo(90), name: 'cc1plus' }, { at: minutesAgo(200), name: 'node' }, { at: minutesAgo(300), name: 'java' }] });
            assert.equal((await guard.locator('.memory-guard-title').innerText()).trim(), 'Memory guard on');
            // 10 % of 34 GB is more than 2 GB: the cap.
            assert.equal((await guard.locator('.memory-guard-detail').innerText()).trim(), 'Stops the biggest process below 2 GB free.');
            const stops = await guard.locator('.memory-guard-stop').allInnerTexts();
            assert.equal(stops.length, 3, 'the latest three stops');
            assert.match(stops[0], /^Stopped python3 · 12 minutes ago$/);
            assert.match(stops[1], /^Stopped cc1plus · (an hour|2 hours) ago$/);
            await guard.getByRole('button', { name: 'Help about the memory guard' }).click();
            await tip.getByText('Never systemd, SSH, the tmux server that runs every agent', { exact: false }).waitFor();
            await tip.getByText('Settings changed on the Runner (/etc/default/earlyoom) stay as they are', { exact: false }).waitFor();
            if (shots) await page.screenshot({ path: `${shots}/runner-${theme}.png`, fullPage: true });
            await page.keyboard.press('Escape');
            await page.mouse.click(5, 5);

            await open({ state: 'own-settings', stops: [] });
            assert.equal((await guard.locator('.memory-guard-title').innerText()).trim(), 'Memory guard on, with this Runner\'s own settings');
            assert.equal(await guard.locator('.memory-guard-detail').count(), 0, 'its own settings: no claim about when it acts');
            await open({ state: 'off', stops: [] });
            assert.equal((await guard.locator('.memory-guard-title').innerText()).trim(), 'Memory guard off: earlyoom isn\'t running');
            // Stopped with an error: on the Runner page and its card, as Update all starts it again.
            await open({ state: 'failed', stops: [] });
            assert.equal((await guard.locator('.memory-guard-title').innerText()).trim(), 'Memory guard failed: earlyoom stopped with an error');
            assert.equal((await guard.locator('.memory-guard-detail').innerText()).trim(), 'Update all starts it again.');
            await page.goto(base + '/runners');
            await oldCard.locator('.runner-card-guard').waitFor();
            assert.equal((await oldCard.locator('.runner-card-guard').innerText()).trim(), 'Memory guard failed: Update all starts it again');
            assert.equal(await newCard.locator('.runner-card-guard').count(), 0, 'A guard that runs adds nothing to the card');

            // Once Update all ran: no notice or badge, and a guard that isn't there says where to look.
            outdated = false;
            await open({ state: 'not-set-up', stops: [] });
            assert.equal(await page.locator('.setup-update-notice').count(), 0);
            assert.equal(await headerUpdate.locator('.runner-setup-badge').count(), 0);
            assert.equal((await guard.locator('.memory-guard-detail').innerText()).trim(), 'Setup couldn\'t set it up: see the setup log.');

            // Phones: everything wraps.
            outdated = true;
            await page.setViewportSize({ width: 360, height: 800 });
            await open({ state: 'on', stops: [{ at: minutesAgo(3), name: 'a-very-long-process-name-from-a-build' }] });
            await page.waitForTimeout(500);
            await fits('Runner page on a phone');
            if (shots) await page.screenshot({ path: `${shots}/runner-phone-${theme}.png`, fullPage: true });
            await page.goto(base + '/runners');
            await banner.waitFor();
            await page.waitForTimeout(500);
            await fits('Runners page on a phone');
            if (shots) await page.screenshot({ path: `${shots}/runners-phone-${theme}.png`, fullPage: true });
            assert.deepEqual(errors, []);
        } catch (error) {
            const directory = resolve('.validation/browser', `runner-setup-update-${theme}`);
            mkdirSync(directory, { recursive: true });
            await page.screenshot({ path: `${directory}/failure.png`, fullPage: true }).catch(() => {});
            writeFileSync(`${directory}/errors.json`, JSON.stringify(errors, null, 2));
            throw error;
        } finally {
            await context.close();
        }
    }
    console.log('Passed: setup updates on the Runners page, cards, Update all and the Runner page; the memory guard\'s states, threshold and stops; phone layouts in both themes.');
} finally {
    await browser.close();
}
