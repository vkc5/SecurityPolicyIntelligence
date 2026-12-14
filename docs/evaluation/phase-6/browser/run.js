// Phase 6 browser verification (Playwright + installed Microsoft Edge) against the ISOLATED environment
// (Web https://localhost:7101 → API https://localhost:7102 → restored copy). Fictional evaluation accounts only.
// Output: results.json + screenshots in ./out. Never screenshots MFA setup (secrets) or credentials.
const { chromium } = require('playwright-core');
const fs = require('fs');
const path = require('path');

const BASE = 'https://localhost:7101';
const PASSWORD = process.env.SPI_EVAL_PASSWORD;
const OUT = path.join(__dirname, 'out');
fs.mkdirSync(OUT, { recursive: true });
const DOC_WITH_VERSIONS = process.env.SPI_DOC_VERSIONS; // document id with >1 versions (from the copy)
const ARABIC_QUERY = 'الأمن السيبراني';

const viewports = { desktop: { width: 1440, height: 900 }, tablet: { width: 820, height: 1180 }, phone: { width: 390, height: 844 } };
const employeePages = ['/Dashboard', '/Documents', '/Search', '/Search?q=password&mode=keyword', '/Search?q=how%20long%20must%20passwords%20be&mode=semantic',
  '/Search?q=' + encodeURIComponent(ARABIC_QUERY) + '&mode=hybrid', '/Bookmarks', '/Notifications', '/Notifications/Preferences', '/Profile', '/Security', '/Assistant'];
const adminPages = ['/Dashboard', '/Admin/Users', '/Admin/Documents', '/Admin/Categories', '/Admin/Audit', '/Admin/Email', '/Admin/Ai', '/Admin/Processing',
  '/Admin/Evaluation', '/Admin/Evaluation/CreateDataset', '/Admin/Evaluation/Compare', '/Admin/Evaluation/Analytics', '/Search?q=AC-2&mode=hybrid', '/Notifications'];

const results = { started: new Date().toISOString(), pages: [], links: [], checks: [] };

async function login(page, email) {
  await page.goto(BASE + '/Account/Login');
  await page.fill('input[name="Email"]', email);
  await page.fill('input[name="Password"]', PASSWORD);
  await Promise.all([page.waitForLoadState('load'), page.click('button[type="submit"]')]);
  return page.url();
}

function attach(page, sink) {
  page.on('console', m => { if (m.type() === 'error') sink.console.push(m.text().slice(0, 300)); });
  page.on('pageerror', e => sink.pageErrors.push(String(e).slice(0, 300)));
  page.on('requestfailed', r => sink.failed.push(r.url().replace(BASE, '') + ' ' + (r.failure()?.errorText || '')));
  page.on('response', r => { if (r.status() >= 400 && r.url().startsWith(BASE)) sink.http.push(r.status() + ' ' + r.url().replace(BASE, '')); });
  page.on('request', r => { const u = r.url(); if (!u.startsWith(BASE) && !u.startsWith('data:') && !u.startsWith('blob:')) sink.external.push(u.slice(0, 120)); });
}

async function visit(context, role, vpName, url) {
  const page = await context.newPage();
  const sink = { console: [], pageErrors: [], failed: [], http: [], external: [] };
  attach(page, sink);
  const t0 = Date.now();
  const response = await page.goto(BASE + url, { waitUntil: 'load', timeout: 60000 });
  await page.waitForTimeout(400);
  const layout = await page.evaluate(() => {
    const doc = document.documentElement;
    const overflowX = doc.scrollWidth - window.innerWidth;
    // Elements wider than the viewport that are not inside a horizontal scroll container (tables are in .table-wrap).
    const offenders = [];
    for (const el of document.querySelectorAll('body *')) {
      const r = el.getBoundingClientRect();
      if (r.width === 0 || r.right <= window.innerWidth + 1) continue;
      let p = el.parentElement, scrolls = false;
      while (p) { const s = getComputedStyle(p); if (['auto', 'scroll'].includes(s.overflowX) || s.overflowX === 'hidden') { scrolls = true; break; } p = p.parentElement; }
      if (!scrolls) offenders.push((el.tagName + '.' + (el.className || '')).slice(0, 60));
      if (offenders.length >= 5) break;
    }
    const h1 = document.querySelector('h1')?.innerText?.trim() || null;
    const rtl = [...document.querySelectorAll('[dir="auto"]')].filter(e => /[؀-ۿ]/.test(e.innerText) && getComputedStyle(e).direction === 'rtl').length;
    const arabicNodes = [...document.querySelectorAll('[dir="auto"]')].filter(e => /[؀-ۿ]/.test(e.innerText)).length;
    const imgsWithoutAlt = [...document.querySelectorAll('img:not([alt])')].length;
    const unlabeledInputs = [...document.querySelectorAll('input:not([type=hidden]):not([type=submit]), select, textarea')]
      .filter(i => !i.labels?.length && !i.getAttribute('aria-label') && !i.getAttribute('aria-labelledby')).length;
    const hrefs = [...document.querySelectorAll('a[href]')].map(a => a.getAttribute('href')).filter(h => h && h.startsWith('/'));
    return { overflowX, offenders, h1, rtl, arabicNodes, imgsWithoutAlt, unlabeledInputs, hrefs };
  });
  const file = `${role}-${vpName}-${url.replace(/[^a-z0-9]+/gi, '_').replace(/^_|_$/g, '').slice(0, 60) || 'root'}.png`;
  if (vpName !== 'tablet') await page.screenshot({ path: path.join(OUT, file), fullPage: false });
  results.pages.push({ role, viewport: vpName, url, status: response?.status(), ms: Date.now() - t0, finalUrl: page.url().replace(BASE, ''),
    h1: layout.h1, overflowX: layout.overflowX, offenders: layout.offenders, rtlArabic: layout.rtl, arabicNodes: layout.arabicNodes,
    imgsWithoutAlt: layout.imgsWithoutAlt, unlabeledInputs: layout.unlabeledInputs, ...sink, screenshot: vpName !== 'tablet' ? file : null });
  await page.close();
  return layout.hrefs;
}

async function checkLinks(context, role, hrefs) {
  const unique = [...new Set(hrefs)].filter(h => !/Logout|Download|\/Delete|Export/i.test(h)).slice(0, 150);
  for (const h of unique) {
    const r = await context.request.get(BASE + h, { maxRedirects: 0, failOnStatusCode: false });
    results.links.push({ role, href: h, status: r.status() });
  }
}

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    // Keyboard and focus on the sign-in page (no account needed).
    {
      const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: viewports.desktop });
      const page = await context.newPage();
      await page.goto(BASE + '/Account/Login');
      const order = [];
      for (let i = 0; i < 6; i++) {
        await page.keyboard.press('Tab');
        order.push(await page.evaluate(() => {
          const e = document.activeElement; const s = getComputedStyle(e);
          return { tag: e.tagName, name: e.getAttribute('name') || e.innerText?.slice(0, 30), outline: s.outlineStyle !== 'none' || s.boxShadow !== 'none' };
        }));
      }
      results.checks.push({ name: 'login keyboard order and visible focus', order });
      await page.screenshot({ path: path.join(OUT, 'login-desktop.png') });
      await context.close();
    }
    for (const [role, email, pages] of [['employee', 'eval.employee@example.test', employeePages], ['administrator', 'eval.admin@example.test', adminPages]]) {
      for (const [vpName, vp] of Object.entries(viewports)) {
        const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: vp });
        const loginPage = await context.newPage();
        const landed = await login(loginPage, email);
        results.checks.push({ name: `${role} ${vpName} sign-in lands on`, value: landed.replace(BASE, '') });
        await loginPage.close();
        let hrefs = [];
        let list = [...pages];
        if (vpName === 'desktop') {
          const docs = await context.newPage();
          await docs.goto(BASE + (role === 'administrator' ? '/Admin/Documents' : '/Documents'));
          const detail = await docs.$$eval('a[href*="/Documents/Details/"]', as => as.slice(0, 1).map(a => a.getAttribute('href')));
          await docs.close();
          list.push(...detail);
          if (DOC_WITH_VERSIONS) list.push(`/Documents/Details/${DOC_WITH_VERSIONS}`, `/Compare?id=${DOC_WITH_VERSIONS}`);
          if (role === 'administrator' && DOC_WITH_VERSIONS) list.push(`/Admin/Documents/Details/${DOC_WITH_VERSIONS}`, `/Admin/Documents/Permissions/${DOC_WITH_VERSIONS}`);
        }
        for (const url of list) hrefs = hrefs.concat(await visit(context, role, vpName, url));
        if (vpName === 'desktop') await checkLinks(context, role, hrefs);
        // Responsive navigation: on the phone the sidebar must be reachable through the menu button.
        if (vpName === 'phone') {
          const p = await context.newPage();
          await p.goto(BASE + '/Dashboard');
          const toggle = await p.$('[data-sidebar-toggle], .sidebar-toggle, button[aria-controls]');
          let opened = null;
          if (toggle) { await toggle.click(); await p.waitForTimeout(600); opened = await p.evaluate(() => { const s = document.querySelector('.sidebar, nav'); return s ? s.getBoundingClientRect().left >= -1 && s.getBoundingClientRect().width > 0 : null; }); await p.screenshot({ path: path.join(OUT, `${role}-phone-menu.png`) }); }
          results.checks.push({ name: `${role} phone menu toggle`, toggleFound: !!toggle, sidebarVisible: opened });
          await p.close();
        }
        await context.close();
      }
    }
    // MFA setup page: QR generated locally (data: URI), no external request. No screenshot (it shows a secret).
    {
      const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: viewports.desktop });
      const page = await context.newPage();
      const sink = { console: [], pageErrors: [], failed: [], http: [], external: [] };
      attach(page, sink);
      await login(page, 'eval.employee@example.test');
      await page.goto(BASE + '/Security');
      const begin = await page.$('form[action*="BeginSetup"] button, a[href*="BeginSetup"]');
      let qr = null;
      if (begin) {
        const pw = await page.$('form[action*="BeginSetup"] input[name$="CurrentPassword"]');
        if (pw) await pw.fill(PASSWORD);
        await Promise.all([page.waitForNavigation({ waitUntil: 'load' }), begin.click()]);
        qr = await page.evaluate(() => { const i = document.querySelector('img.qr-code, .qr-code img, img[src^="data:image"]'); return i ? { dataUri: i.src.startsWith('data:image'), alt: i.alt || null } : null; });
      }
      results.checks.push({ name: 'MFA setup QR is local (setup not completed; no screenshot)', beginFound: !!begin, qr, external: sink.external, console: sink.console });
      await context.close();
    }
  } finally {
    await browser.close();
    results.finished = new Date().toISOString();
    fs.writeFileSync(path.join(__dirname, 'results.json'), JSON.stringify(results, null, 1));
  }
  const problems = results.pages.filter(p => p.status >= 400 || p.console.length || p.pageErrors.length || p.failed.length || p.http.length || p.external.length || p.overflowX > 1);
  console.log(JSON.stringify({ pages: results.pages.length, problemPages: problems.length, brokenLinks: results.links.filter(l => l.status >= 400).length, links: results.links.length }));
})().catch(e => { console.error(e); process.exit(1); });
