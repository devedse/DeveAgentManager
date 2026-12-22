// The last column of wide terminals: every letter ends inside its row, whatever the zoom, font size and style.
const { chromium } = (await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright') as typeof import('playwright'));
import assert from 'node:assert/strict';
const browser = await chromium.launch();
const base = process.env.DAM_TEST_URL ?? 'http://127.0.0.1:5099';
const id = '00000000-0000-0000-0000-000000000001', now = new Date().toISOString();
const problems: string[] = [];
let measured = 0, worst = 0;
try {
    for (const deviceScaleFactor of [1, 1.25, 1.5]) {
        const context = await browser.newContext({ viewport: { width: 2040, height: 700 }, deviceScaleFactor });
        const page = await context.newPage();
        await page.goto(base + '/login');
        await page.locator('[name=username]').fill('admin');
        await page.locator('[name=password]').fill(process.env.DAM_TEST_PASSWORD ?? 'preview-test-only');
        await Promise.all([page.waitForURL(base + '/'), page.locator('button[type=submit]').click()]);
        const info = await (await context.request.get(base + '/api/info')).json();
        const errors: string[] = [];
        page.on('pageerror', error => errors.push(error.message));
        await context.route('**/api/**', route => {
            const path = new URL(route.request().url()).pathname;
            if (path === '/api/me' || path.startsWith('/api/me/')) return route.continue();
            return route.fulfill({ json: path === '/api/info' ? info : path === `/api/agents/${id}` ? { id, runnerId: id, ownerId: id, access: 'Owner', ownerName: 'Test user', runnerName: 'runner-01', runnerState: 'Ready', runnerHarnessIds: ['claude'], runnerToolIds: [], name: 'Width test', harnessId: 'claude', workingDirectory: '/work/example', state: 'Running', createdAt: now, updatedAt: now }
                : path.endsWith('/session') || path.endsWith('/limit') ? null : path.endsWith('/limit/automatic') ? { enabled: false, sent: 0 } : [] });
        });
        await context.routeWebSocket('**/ws/terminal?**', ws => { ws.send(JSON.stringify({ type: 'ready', tty: '/dev/pts/9' })); });
        await page.goto(`${base}/agents/${id}`);
        await page.locator('.xterm-rows > div').first().waitFor({ timeout: 60000 });
        await page.waitForTimeout(500);
        for (const width of [2040, 1700]) {
            await page.setViewportSize({ width, height: 700 });
            await page.waitForTimeout(250);
            for (const change of [0, -1, -1, 3, 1, 1]) {
                const result = await page.evaluate(async change => {
                    const [key, object] = [...XtermBlazor._terminals.entries()][0];
                    const terminal = object.terminal;
                    (window as any).damTerminal.changeFont(key, change);
                    const text = 'pretended that had '.repeat(40).slice(0, terminal.cols - 1) + 'd';
                    const styles = { plain: '0', bold: '1', italic: '3', 'bold italic': '1;3' };
                    await new Promise<void>(done => terminal.write('\x1b[2J\x1b[H' + Object.values(styles).map(style => `\x1b[${style}m${text}\x1b[0m`).join('\r\n'), done));
                    await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
                    const rows = [...terminal.element.querySelectorAll('.xterm-rows > div')];
                    return { size: terminal.options.fontSize, cols: terminal.cols, letters: Object.keys(styles).map((style, index) => {
                        const row = rows[index], walker = document.createTreeWalker(row, NodeFilter.SHOW_TEXT);
                        let last: Text | null = null;
                        while (walker.nextNode()) if (walker.currentNode.textContent) last = walker.currentNode as Text;
                        const range = document.createRange();
                        range.setStart(last!, last!.length - 1); range.setEnd(last!, last!.length);
                        return { style, letter: range.toString(), over: range.getBoundingClientRect().right - row.getBoundingClientRect().right };
                    }) };
                }, change);
                for (const { style, letter, over } of result.letters) {
                    assert.equal(letter, 'd', 'the row is filled to its last column');
                    measured++;
                    worst = Math.max(worst, Math.abs(over));
                    if (Math.abs(over) > .3) problems.push(`${style} ${result.size}px at ${deviceScaleFactor * 100}%, ${result.cols} columns: ${over.toFixed(2)}px`);
                }
            }
        }
        assert.deepEqual(errors, []);
        await context.close();
    }
    assert.deepEqual(problems, [], 'the last letter ends where its row ends');
    console.log(`Terminal width: ${measured} rows end within ${worst.toFixed(2)}px of their last column`);
} finally { await browser.close(); }
