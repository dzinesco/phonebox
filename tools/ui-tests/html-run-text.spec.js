// A Custom HTML page may send text with a run (phonebox.run(id, "hello")): the panel hands it to the agent, which
// gives it to the program of a key that asks for text. The text goes to the agent and nowhere else.
const { test, expect } = require('@playwright/test');

const SHORTCUTS = [
  { id: 'say', label: 'Say', icon: '💬', color: '#6b7280', cmd: 'player', args: '--say' },
];

// what the frame posted to the panel, and what the panel asked the agent
const posted = (page) => page.evaluate(() => window.__posted);
const sent = (page) => page.evaluate(() => window.__runs.map((r) => r.url + ' ' + r.status));

async function open(page) {
  await page.addInitScript((config) => localStorage.setItem('pb-demo-config', config), JSON.stringify({
    night: { enabled: false }, rules: [], shortcuts: SHORTCUTS,
    pages: [{ id: 'html-text', title: 'Text', widgets: [{ id: 'h0', type: 'html', x: 0, y: 0, w: 6, h: 6, options: { html: '<p>text</p>' } }] }],
  }));
  await page.goto('/panel/');
  const handle = await page.locator('[data-id="html-text"] iframe.html-frame').elementHandle();
  const frame = await handle.contentFrame();
  await expect.poll(() => frame.evaluate(() => typeof window.phonebox?.run)).toBe('function');
  await page.evaluate(() => {
    // what the frame posted to the panel
    window.__posted = [];
    addEventListener('message', (e) => { if (e.data?.phonebox === 'run') window.__posted.push(e.data); });
    // the demo answers in the page (no network request), so the runs are recorded around its fetch; __refuse answers
    // that many runs with __status (the agent's 400 for a key that takes no text)
    const original = window.fetch; window.__runs = []; window.__refuse = 0; window.__status = 400;
    window.fetch = async (input, init) => {
      const u = new URL(String(input.url || input), location.href);
      if (!u.pathname.includes('/api/run/')) return original(input, init);
      const r = { url: decodeURIComponent(u.pathname.split('/').pop()) + u.search, method: init?.method || 'GET' };
      window.__runs.push(r);
      const res = window.__refuse > 0 ? (window.__refuse--, new Response('{}', { status: window.__status })) : await original(input, init);
      r.status = res.status;
      return res;
    };
  });
  return frame;
}

test('run(id, "hello") posts the text with the run, and no number', async ({ page }) => {
  const frame = await open(page);
  await frame.evaluate(() => phonebox.run('say', 'hello'));
  await expect.poll(() => posted(page)).toHaveLength(1);
  const [m] = await posted(page);
  expect(m.phonebox).toBe('run');
  expect(m.id).toBe('say');
  expect(m.text).toBe('hello');
  expect('value' in m).toBe(false);
  expect('asked' in m).toBe(false);
});

test('a number still posts a value, and what is not a number is dropped', async ({ page }) => {
  const frame = await open(page);
  await frame.evaluate(() => { phonebox.run('say', 42); phonebox.run('say', { a: 1 }); phonebox.run('say', true); phonebox.run('say', NaN); });
  await expect.poll(() => posted(page)).toHaveLength(1);
  await page.waitForTimeout(300);
  const list = await posted(page);
  expect(list).toHaveLength(1);
  expect(list[0].value).toBe(42);
  expect('text' in list[0]).toBe(false);
});

test('a text over 500 characters is dropped', async ({ page }) => {
  const frame = await open(page);
  await frame.evaluate(() => { phonebox.run('say', 'x'.repeat(500)); phonebox.run('say', 'x'.repeat(501)); });
  await expect.poll(() => posted(page)).toHaveLength(1);
  await page.waitForTimeout(300);
  const list = await posted(page);
  expect(list).toHaveLength(1);
  expect(list[0].text).toBe('x'.repeat(500));
});

test('the panel asks the agent for the text, encoded', async ({ page }) => {
  const frame = await open(page);
  await frame.evaluate(() => phonebox.run('say', 'hello & goodbye / 100%'));
  await expect.poll(() => sent(page)).toEqual(['say?text=hello%20%26%20goodbye%20%2F%20100%25 200']);
  const [r] = await page.evaluate(() => window.__runs);
  expect(r.method).toBe('POST');
});

test('a key that takes no text says so, as a refused number does', async ({ page }) => {
  const frame = await open(page);
  await page.evaluate(() => { window.__refuse = 1; }); // the agent's 400 for a key that takes no text
  await frame.evaluate(() => phonebox.run('say', 'hello'));
  await expect.poll(() => sent(page)).toEqual(['say?text=hello 400']);
  await expect(page.locator('#toast')).toContainText('The PC refused this number');
});

test('the text stays out of the console and the error messages', async ({ page }) => {
  const said = [];
  page.on('console', (m) => said.push(m.text()));
  page.on('pageerror', (e) => said.push(String(e)));
  const frame = await open(page);
  await page.evaluate(() => { window.__refuse = 1; }); // the agent's 400 for a key that takes no text
  await frame.evaluate(() => phonebox.run('say', 'the secret message'));
  await expect(page.locator('#toast')).toContainText('The PC refused this number');
  expect(said.join('\n')).not.toContain('the secret message');
  expect(await page.locator('#toast').textContent()).not.toContain('the secret message');
});

test('a text the frame sends as the widget goes away still goes out', async ({ page }) => {
  const frame = await open(page);
  // the token of this frame: the panel knows a frame by it, even once the frame itself is gone
  const token = await frame.evaluate(() => (document.documentElement.outerHTML.match(/m\.frame='([0-9a-f]+)'/) || [])[1]);
  expect(token).toBeTruthy();
  await page.evaluate(() => { document.querySelector('[data-id="html-text"] iframe.html-frame').dataset.old = '1'; });
  // the phone turned: the panel builds the layout again, which takes the widget (and its frame) away
  await page.setViewportSize({ width: 360, height: 780 });
  await expect.poll(() => page.evaluate(() => !!document.querySelector('[data-id="html-text"] iframe.html-frame[data-old]'))).toBe(false);
  await page.evaluate((tok) => window.postMessage({ phonebox: 'run', id: 'say', text: 'hello', frame: tok }, '*'), token);
  await expect.poll(() => sent(page)).toEqual(['say?text=hello 200']);
});
