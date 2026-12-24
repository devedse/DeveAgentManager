// An agent whose start found its harness missing or broken (HarnessCheck, exit 127) says which harness, and offers to
// reinstall it: the Manager installs it on the Runner and starts the agent. An install that takes longer goes on by
// itself and says so. Other exits keep plain Start. Mocked agent on a disposable Manager, both themes, desktop and phone.
import assert from 'node:assert/strict';
import { mkdirSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
const playwright = (await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright') as typeof import('playwright'));
const base = process.env.DAM_TEST_URL ?? 'http://127.0.0.1:19081';
const password = process.env.DAM_TEST_PASSWORD ?? 'preview-test-only';
const shots = process.env.DAM_TEST_SCREENSHOTS;
const id = (n: number) => `00000000-0000-0000-0000-${String(n).padStart(12, '0')}`;
const browser = await playwright.chromium.launch();
const now = new Date().toISOString();
const missing = 'Claude Code isn\'t installed on this Runner, or its install is broken.';
try {
    for (const theme of ['light', 'dark'] as const) {
        const context = await browser.newContext({ viewport: { width: 1280, height: 900 }, colorScheme: theme });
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
            const me = await (await context.request.get(base + '/api/me')).json();
            const info = await (await context.request.get(base + '/api/info')).json();
            assert.ok(info.harnesses.some((h: any) => h.id === 'claude' && h.displayName === 'Claude Code'));
            const agent: any = { id: id(31), ownerId: me.id, ownerName: 'Admin', access: 'Owner', name: 'pxe-agent', harnessId: 'claude',
                runnerId: id(32), runnerName: 'test-runner', runnerState: 'Ready', runnerHarnessIds: ['claude'], runnerToolIds: [],
                state: 'Exited', exitCode: 127, stateMessage: missing, harnessMissing: true, workingDirectory: '/workspace/example',
                createdAt: now, updatedAt: now, canUseRunner: true };
            const posts: string[] = [];
            let answer: (() => void) | null = null;
            let outcome: 'later' | 'started' = 'later';
            await context.route('**/api/**', async route => {
                const path = new URL(route.request().url()).pathname;
                if (path === '/api/me' || path.startsWith('/api/me/') || path === '/api/build' || path === '/api/diagnostics/cpu') return route.continue();
                if (route.request().method() === 'POST') {
                    posts.push(path);
                    assert.equal(path, `/api/agents/${agent.id}/harness/reinstall`, 'Reinstall starts the agent on the Manager, not with a second request');
                    await new Promise<void>(release => answer = release);
                    if (outcome === 'later') return route.fulfill({ status: 202 });
                    Object.assign(agent, { state: 'Running', exitCode: null, stateMessage: null, harnessMissing: false });
                    return route.fulfill({ status: 204 });
                }
                const body = path === '/api/info' ? info : path === '/api/agents' ? [agent] : path === `/api/agents/${agent.id}` ? agent
                    : path.endsWith('/limit/automatic') ? { enabled: false, sent: 0 } : path.endsWith('/limit') || path.endsWith('/session') ? null : [];
                return route.fulfill({ json: body });
            });
            await context.routeWebSocket('**/ws/terminal?**', ws => ws.send(JSON.stringify({ type: 'ready', tty: '/dev/pts/99' })));
            const fits = async (what: string) => assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${what}: no horizontal scroll`);
            // On the terminal's dark background, in the light theme too.
            const readable = async (button: any, what: string) => {
                const brightness = await button.evaluate((e: Element) => Math.min(...getComputedStyle(e).color.match(/[\d.]+/g)!.slice(0, 3).map(Number)));
                assert.ok(brightness > 110, `${theme}: ${what} is readable (${brightness})`);
            };

            // The harness is missing: which one, Reinstall first, Start still there, and help on what Reinstall does.
            await page.goto(base + `/agents/${agent.id}`);
            const stopped = page.locator('.terminal-stopped');
            await stopped.getByText('\'pxe-agent\' is not running', { exact: true }).waitFor();
            await stopped.getByText(missing, { exact: true }).waitFor();
            const reinstall = stopped.getByRole('button', { name: 'Reinstall Claude Code', exact: true });
            await reinstall.waitFor();
            await readable(stopped.locator('button.switch-chip'), 'Change harness or login');
            assert.equal(await stopped.getByRole('button', { name: 'Start agent', exact: true }).count(), 1, 'Start stays for a harness that is back by itself');
            await stopped.getByRole('button', { name: 'Help about reinstalling the harness' }).click();
            const tip = page.locator('.help-tooltip.mud-popover-open');
            await tip.getByText('Installs the latest Claude Code on test-runner', { exact: false }).waitFor();
            await tip.getByText('Every agent on this Runner shares that install', { exact: false }).waitFor();
            if (shots) await page.screenshot({ path: `${shots}/harness-reinstall-${theme}.png` });
            await page.keyboard.press('Escape');
            await page.mouse.click(5, 5);

            // While it installs: says so, and nothing can be pressed twice.
            await reinstall.click();
            const busy = stopped.locator('button[aria-busy="true"]');
            await busy.waitFor();
            assert.equal((await busy.innerText()).trim(), 'Reinstalling Claude Code…');
            assert.ok(await busy.isDisabled());
            assert.ok(await stopped.getByRole('button', { name: 'Start agent', exact: true }).isDisabled());
            // An install that takes longer goes on by itself: the agent is started by hand once it's done.
            answer!();
            await page.getByText('Claude Code is still being installed on test-runner. Start the agent once it\'s done.', { exact: true }).waitFor();
            await reinstall.waitFor();

            // Installed and started: the terminal.
            outcome = 'started';
            await reinstall.click();
            await busy.waitFor();
            answer!();
            await page.locator('.terminal-stopped').waitFor({ state: 'detached' });
            assert.deepEqual(posts, [`/api/agents/${agent.id}/harness/reinstall`, `/api/agents/${agent.id}/harness/reinstall`]);

            // Any other exit: plain Start, no reinstall.
            Object.assign(agent, { state: 'Exited', exitCode: 1, stateMessage: 'The harness exited (code 1). Start it again to resume the conversation.', harnessMissing: false });
            await page.goto(base + `/agents/${agent.id}`);
            await stopped.getByText('The harness exited (code 1). Start it again to resume the conversation.', { exact: true }).waitFor();
            assert.equal(await stopped.getByRole('button', { name: /Reinstall/ }).count(), 0);

            // While its Runner boots: the button says so in words, not with the state's name in the code.
            for (const [runnerState, text] of [['WaitingForNetwork', 'Runner is connecting'], ['SettingUp', 'Runner is setting up']]) {
                Object.assign(agent, { state: 'Stopped', exitCode: null, stateMessage: null, runnerState });
                await page.goto(base + `/agents/${agent.id}`);
                const start = stopped.getByRole('button', { name: text, exact: true });
                await start.waitFor();
                assert.ok(await start.isDisabled());
                assert.equal(await start.getAttribute('title'), text + '.');
                // It says why it can't start.
                await readable(start, 'a disabled Start');
                if (shots) await page.screenshot({ path: `${shots}/runner-${runnerState}-${theme}.png` });
            }
            Object.assign(agent, { state: 'Exited', runnerState: 'Ready' });

            // Phones: the buttons wrap.
            Object.assign(agent, { exitCode: 127, stateMessage: missing, harnessMissing: true });
            await page.setViewportSize({ width: 360, height: 800 });
            await page.goto(base + `/agents/${agent.id}`);
            await reinstall.waitFor();
            await page.waitForTimeout(500);
            await fits('A missing harness on a phone');
            if (shots) await page.screenshot({ path: `${shots}/harness-reinstall-phone-${theme}.png` });
            assert.deepEqual(errors, []);
        } catch (error) {
            const directory = resolve('.validation/browser', `harness-reinstall-${theme}`);
            mkdirSync(directory, { recursive: true });
            await page.screenshot({ path: `${directory}/failure.png`, fullPage: true }).catch(() => {});
            writeFileSync(`${directory}/errors.json`, JSON.stringify(errors, null, 2));
            throw error;
        } finally {
            await context.close();
        }
    }
    console.log('Passed: a missing harness names itself and offers Reinstall (help, busy state, an install that takes longer, installed and started); other exits keep plain Start; a booting Runner is named in words; phone layout in both themes.');
} finally {
    await browser.close();
}
