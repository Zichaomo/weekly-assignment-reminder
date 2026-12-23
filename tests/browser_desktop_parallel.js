const assert = require('node:assert/strict');
const { chromium } = require('./browser_runtime');

async function main() {
  const [base, itemKey] = process.argv.slice(2);
  assert(/^http:\/\/127\.0\.0\.1:\d+$/.test(base));
  assert(itemKey, 'An isolated fixture assignment is required');
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const external = [], unexpectedWrites = [], pageErrors = [];
    await context.route('**/*', route => {
      const url = new URL(route.request().url());
      if (url.origin !== base) {
        external.push(url.origin);
        return route.abort();
      }
      if (route.request().method() === 'POST' && !['/api/heartbeat', '/api/manual'].includes(url.pathname) &&
          !url.pathname.endsWith('/view')) {
        unexpectedWrites.push(url.pathname);
        return route.abort();
      }
      return route.continue();
    });
    const page = await context.newPage();
    page.setDefaultTimeout(7000);
    page.on('pageerror', error => pageErrors.push(error.message));
    const contentUrl = base + '/api/assignments/' + encodeURIComponent(itemKey) + '/content';
    const api = async path => {
      const response = await context.request.get(new URL(path, base).href);
      assert(response.ok());
      return response.json();
    };
    const previous = await api('/api/runtime');
    const crop = await api(contentUrl);
    assert.equal(crop.view.regions.length, 1);
    const saved = crop.view.regions[0];
    assert.deepEqual(saved.box, [0.1, 0.2, 0.8, 0.9]);

    await page.goto(base);
    await page.locator('#list .item').filter({hasText: '示例手动作业'}).click();
    await page.locator('#editBtn').click();
    assert.equal(await page.locator('#fNote').inputValue(), '桌面端保存的兼容备注');
    await page.locator('#fNote').fill('从网页回退后保存的备注');
    await page.locator('#hwForm [type="submit"]').click();
    await page.locator('#dlgForm').waitFor({ state: 'hidden' });

    await page.locator('#list .item').filter({hasText: 'fixture作业（脱敏）'}).click();
    const editCrop = page.locator(`[data-crop="${saved.asset_id}"]`);
    assert((await editCrop.locator('xpath=ancestor::figure').innerText()).includes('已保存裁剪'));
    await editCrop.click();
    await page.locator('#dlgCrop[open]').waitFor();
    const image = await page.locator('#cropImage').boundingBox();
    assert(image?.width > 30 && image.height > 30);
    await page.mouse.move(image.x + image.width * .25, image.y + image.height * .3);
    await page.mouse.down();
    await page.mouse.move(image.x + image.width * .65, image.y + image.height * .75, { steps: 8 });
    await page.mouse.up();
    await page.locator('#cropSave').click();
    await page.locator('#dlgCrop').waitFor({ state: 'hidden' });
    const current = await api(contentUrl);
    assert.notEqual(current.view.revision, crop.view.revision);
    assert(Math.abs(current.view.regions[0].box[0] - .25) < .02);

    await page.locator('#menuBtn').click();
    await page.locator('#openLogs').click();
    await page.locator('#runHistory').getByText('保存裁剪', { exact: true }).first().waitFor();
    await page.locator('#runHistory').getByText('手动作业', { exact: true }).first().waitFor();
    assert.equal((await api('/api/runtime')).pid, previous.pid);
    assert.deepEqual(pageErrors, []);
    assert.deepEqual(external, []);
    assert.deepEqual(unexpectedWrites, []);
    console.log('Web fallback read the desktop data, saved new edits and used the same run history.');
  } finally {
    await browser.close();
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
