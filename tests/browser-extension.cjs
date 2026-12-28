// Run with Node and playwright-core, passing the Windows build directory.
const assert = require("node:assert/strict");
const crypto = require("node:crypto");
const fs = require("node:fs/promises");
const os = require("node:os");
const path = require("node:path");
const { chromium } = require("playwright-core");

async function check(build, tmp) {
  const folder = path.join(tmp, "extension");
  await fs.cp(path.join(build, "browser/extension"), folder, { recursive: true });
  const file = path.join(folder, "manifest.json");
  const manifest = JSON.parse(await fs.readFile(file));
  assert.deepEqual(manifest.permissions.sort(), ["activeTab", "nativeMessaging", "scripting", "storage"]);
  assert.deepEqual(manifest.web_accessible_resources, [{ resources: ["picker.html", "studio.png"], matches: ["https://*/*"] }]);
  assert.equal(manifest.content_scripts, undefined);
  assert.equal(manifest.options_ui.page, "options.html");
  assert.equal(manifest.host_permissions, undefined);
  assert.deepEqual(manifest.optional_host_permissions, ["https://*/*"]);
  const id = crypto.createHash("sha256").update(Buffer.from(manifest.key, "base64")).digest("hex")
    .slice(0, 32).replace(/./g, c => String.fromCharCode(97 + parseInt(c, 16)));
  const host = JSON.parse(await fs.readFile(path.join(build, "ru.skopka.studio.json")));
  assert.deepEqual(host.allowed_origins, ["chrome-extension://" + id + "/"]);
  await fs.access(path.join(build, host.path));

  // Give only this disposable copy access to the mock page without a physical toolbar click.
  const origin = "https://login.example.test";
  manifest.host_permissions = [origin + "/*"];
  await fs.writeFile(file, JSON.stringify(manifest));
  if (!process.argv.includes("--native-offline")) {
    // The test runner registers a unique temporary host for Skopka.Smoke.exe.
    const name = process.argv.includes("--native-session") ? process.env.STUDIO_TEST_BROWSER_HOST :
      "ru.skopka.studio.test_" + crypto.randomBytes(16).toString("hex");
    assert.match(name, /^ru\.skopka\.studio\.test_[a-f0-9]{32}$/);
    const worker = path.join(folder, "worker.js");
    const source = await fs.readFile(worker, "utf8");
    await fs.writeFile(worker, source.replace('"ru.skopka.studio"', JSON.stringify(name)));
  }
  const context = await chromium.launchPersistentContext(path.join(tmp, "profile"), {
    channel: process.argv.includes("--edge") ? "msedge" : "chromium", headless: true,
    args: ["--disable-extensions-except=" + folder, "--load-extension=" + folder]
  });
  try {
    const worker = context.serviceWorkers()[0] ?? await context.waitForEvent("serviceworker", { timeout: 10000 });
    assert.equal(worker.url(), host.allowed_origins[0] + "worker.js");
    if (process.argv.includes("--native-offline")) {
      // Only for a registered test build with Studio closed. No vault or real credentials.
      assert.deepEqual(await worker.evaluate(site => requestCredential(site), origin), { error: "offline" });
      console.log("PASS: native messaging launched the registered Studio executable");
    }
    const page = context.pages()[0];
    const url = origin + "/login?private=123";
    await context.route(origin + "/**", route => route.fulfill({ contentType: "text/html", body: "<body></body>" }));
    await page.goto(url);
    const run = () => worker.evaluate(async () => run((await chrome.tabs.query({ active: true }))[0], false, true));
    const click = access => worker.evaluate(async allowed => {
      // Simulate only the browser's permission prompt. The page access itself is
      // limited to the fixture host by this disposable manifest.
      const request = chrome.permissions.request;
      try {
        chrome.permissions.request = async options => {
          globalThis.requestedSite = options.origins;
          return allowed;
        };
        return await manualFill((await chrome.tabs.query({ active: true }))[0]);
      } finally { chrome.permissions.request = request; }
    }, access);
    await worker.evaluate(() => syncFields());
    const scripts = await worker.evaluate(() => chrome.scripting.getRegisteredContentScripts());
    assert.deepEqual(scripts[0].matches, [origin + "/*"]);
    assert.deepEqual(scripts[0].js, ["field.js"]);
    const password = '<input type="password" autocomplete="current-password">';
    const form = '<form><input type="text" autocomplete="username">' + password + '</form>';
    const vertical = '<style>input{display:block;width:320px;height:40px;margin-bottom:24px}</style>' + form;
    await context.route(origin + "/field", route => route.fulfill({ contentType: "text/html", body: vertical }));
    async function icon(target = page, input = target.locator("input").first()) {
      await input.click();
      const box = await input.boundingBox();
      const x = box.x + box.width - 14;
      const y = box.y + box.height / 2;
      await target.waitForFunction(([x, y]) => document.elementFromPoint(x, y)?.tagName === "DIV",
        [x, y], { timeout: 2000 });
      await target.mouse.click(x, y);
    }
    async function notice(target = page, previous = null) {
      for (let i = 0; i < 80; i++) {
        const frame = target.frame({ url: host.allowed_origins[0] + "picker.html" });
        if (frame && frame !== previous && await frame.locator(".notice").count().catch(() => 0)) return frame;
        await target.waitForTimeout(50);
      }
      throw new Error("Missing access request");
    }
    async function idle() {
      for (let i = 0; i < 100; i++) {
        if (await worker.evaluate(() => !pending && !pickers.size)) return;
        await page.waitForTimeout(40);
      }
      throw new Error("Request still active");
    }
    async function menu(target = page, expected = 2) {
      for (let i = 0; i < 80; i++) {
        const frame = target.frame({ url: host.allowed_origins[0] + "picker.html" });
        if (frame && await frame.locator(".account").count().catch(() => 0) === expected) return frame;
        await target.waitForTimeout(50);
      }
      throw new Error("Missing browser picker " + JSON.stringify(await worker.evaluate(() => ({
        awaiting: pickers.size, attached: [...pickers.values()].some(p => !!p.port)
      }))) + " " + target.frames().map(f => f.url()));
    }
    if (!process.argv.includes("--native-session")) {
      await worker.evaluate(async () => {
        await checking?.catch(() => {});
        const send = chrome.runtime.sendNativeMessage;
        try {
          for (const state of ["ready", "locked", "offline"]) {
            chrome.runtime.sendNativeMessage = async (_, data) => {
              if (JSON.stringify(data) !== '{"action":"status"}') throw Error("Status payload");
              return { state };
            };
            await refreshStudio(true);
            if (await chrome.action.getTitle({}) !== chrome.i18n.getMessage(state)) throw Error("Status label");
          }
        } finally { chrome.runtime.sendNativeMessage = send; }
        refreshStudio = async () => {};
      });
      await worker.evaluate(() => {
        globalThis.attempts = 0;
        requestCredential = async () => ({ error: ++attempts === 1 ? "offline" : "denied" });
      });
      await page.goto(origin + "/field");
      const login = page.locator("input").first();
      await icon(page, page.locator("input").last());
      const emptyPassword = await notice();
      await emptyPassword.locator("#close").click();
      await idle();
      await login.click();
      assert.equal(await worker.evaluate(() => attempts), 0);
      assert.equal(page.frames().length, 1);
      await icon();
      const access = await notice();
      assert.equal(await access.locator(".notice b").textContent(), origin);
      assert.equal(await worker.evaluate(() => attempts), 0);
      await access.evaluate(() => document.querySelector(".notice button").click());
      await access.locator("#close").click();
      await idle();
      assert.equal(await worker.evaluate(() => attempts), 0);
      assert.equal(await page.locator("input").last().inputValue(), "");
      await icon();
      const request = await notice();
      await request.locator(".notice button").click();
      const retry = await notice(page, request);
      assert.equal(await worker.evaluate(() => attempts), 1);
      await retry.locator(".notice button").click();
      await idle();
      assert.equal(await worker.evaluate(() => attempts), 2);
      assert.equal(await page.locator("input").last().inputValue(), "");
      assert.equal(page.frames().length, 1);
      await login.press("Alt+ArrowDown");
      await notice();
      await page.keyboard.press("Escape");
      await idle();
      assert.equal(await worker.evaluate(() => attempts), 2);
      await worker.evaluate(() => {
        globalThis.containsSite = chrome.permissions.contains;
        chrome.permissions.contains = async () => false;
      });
      await icon();
      const blocked = await notice();
      assert.equal(await blocked.locator(".notice button, .account").count(), 0);
      await blocked.locator("#close").click();
      await idle();
      assert.equal(await worker.evaluate(() => attempts), 2);
      await worker.evaluate(() => { chrome.permissions.contains = containsSite; });
      await icon();
      const beforeChange = await notice();
      await page.evaluate(() => document.querySelector("form").action = "https://elsewhere.test/");
      await beforeChange.locator(".notice button").click();
      await idle();
      assert.equal(await worker.evaluate(() => attempts), 2);
      const settings = await context.newPage();
      await settings.goto(host.allowed_origins[0] + "options.html");
      const minimum = (await fs.readFile(path.join(__dirname, "../browser/minimum-studio.txt"), "utf8")).trim();
      assert.equal(await settings.locator("footer strong").innerText(), "Skopka Studio Browser " + (manifest.version_name || manifest.version));
      assert.ok((await settings.locator("#compatibility").innerText()).includes("Skopka Studio " + minimum + " "));
      const toggle = settings.locator("input[type=checkbox]");
      await settings.waitForFunction(() => !document.querySelector("input").disabled, null, { timeout: 3000 });
      assert.equal(await toggle.isChecked(), false);
      await settings.evaluate(() => {
        chrome.permissions.request = async options => {
          globalThis.requested = options.origins;
          return false;
        };
      });
      await toggle.click();
      await settings.waitForFunction(() => !document.querySelector("input").disabled, null, { timeout: 3000 });
      assert.deepEqual(await settings.evaluate(() => requested), ["https://*/*"]);
      assert.equal(await toggle.isChecked(), false);
      await settings.close();
      await page.bringToFront();
      console.log("PASS: focus without native requests, cancellation, offline retry, denial, changed form and opt-in site access");
    }
    if (process.argv.includes("--native-session")) {
      async function filled(target) {
        await target.waitForFunction(() => document.querySelector("input[type=password]")?.value, null, { timeout: 3500 });
        assert.equal(await target.locator("input").first().inputValue(), "второй");
        assert.equal(await target.locator("input").last().inputValue(), 'пароль"🔑');
      }
      await page.goto(origin + "/field");
      await icon();
      const access = await notice();
      assert.equal(await access.locator(".notice b").textContent(), origin);
      await access.locator(".notice button").click();
      const picker = await menu();
      assert.deepEqual(await picker.locator(".account b").allTextContents(), ["first", "второй"]);
      assert.equal(await page.locator("input").last().inputValue(), "");
      await picker.locator(".star").last().click();
      await idle();
      await filled(page);
      await context.route(origin + "/**", route => route.fulfill({
        contentType: "text/html", body: route.request().url().endsWith("/dynamic") ? "<body></body>" : form
      }));
      await page.reload();
      await filled(page);
      const next = await context.newPage();
      await next.goto(origin + "/dynamic");
      await next.waitForTimeout(300);
      await next.evaluate(html => document.body.insertAdjacentHTML("beforeend", html), form);
      await filled(next);
      await icon(next);
      const current = await menu(next);
      assert.equal(await current.locator(".star").last().getAttribute("aria-pressed"), "true");
      await current.locator(".star").last().click();
      await idle();
      await next.goto(origin + "/login");
      await next.waitForTimeout(250);
      assert.equal(await next.locator("input").last().inputValue(), "");
      assert.equal(next.frames().length, 1);
      await icon(next);
      const fresh = await menu(next);
      await fresh.locator(".account").first().click();
      await next.waitForFunction(() => document.querySelector("input[type=password]").value === "one", null, { timeout: 3500 });
      assert.equal(await next.locator("input").first().inputValue(), "first");
      await idle();
      await worker.evaluate(async () => {
        await refreshStudio(true);
        if (studioState !== "ready") throw new Error("Missing ready status in tray");
      });
      await next.locator("input").last().fill("test-change");
      await icon(next, next.locator("input").last());
      await (await notice(next)).locator(".notice button").click();
      await idle();
      assert.equal(await next.locator("input").last().inputValue(), "test-change");
      console.log("PASS: automatic fills after one Studio approval in", process.argv.includes("--edge") ? "Edge" : "Chromium");
      return;
    }
    await worker.evaluate(() => {
      globalThis.calls = [];
      requestCredential = async (site, automatic, selection) => {
        calls.push(site);
        if (!selection) return { accounts: [{ id: "1", login: "тест" }], ticket: "ticket", siteKey: "test" };
        return { login: "тест", password: "example-🔑" };
      };
    });
    assert.equal(await worker.evaluate(() => run({ url: "http://login.example.test" })), "https");
    for (const html of [
      '<iframe srcdoc="' + password.replaceAll('"', "'") + '"></iframe>',
      '<div style="opacity:0">' + form + '</div>', form + form, '<input type="password" autocomplete="new-password">',
      '<form action="https://elsewhere.test/">' + password + '</form>',
      '<form>' + password + '<button formaction="http://login.example.test/"></button></form>',
      '<input type="password" value="existing">', '<input type="password" disabled>'
    ]) {
      await page.setContent(html);
      assert.equal(await run(), "form", html);
    }
    assert.deepEqual(await worker.evaluate(() => calls), []);
    await page.setContent(form);
    await page.evaluate(() => {
      window.events = [];
      for (const type of ["input", "change", "submit"])
        document.addEventListener(type, event => events.push(event.target.type + ":" + type));
    });
    assert.equal(await run(), "done");
    assert.deepEqual(await worker.evaluate(() => calls), [origin, origin]);
    assert.equal(await page.locator("input").first().inputValue(), "тест");
    assert.equal(await page.locator("input").last().inputValue(), "example-🔑");
    assert.deepEqual(await page.evaluate(() => events), ["text:input", "text:change", "password:input", "password:change"]);
    await page.setContent(form);
    await page.locator("input").first().fill("other");
    assert.equal(await run(), "login");
    assert.equal(await page.locator("input").last().inputValue(), "");
    await page.setContent(form);
    await page.evaluate(() => document.querySelector("input").addEventListener("input", () => {
      document.querySelector("form").action = "https://elsewhere.test/";
    }));
    assert.equal(await run(), "changed");
    assert.equal(await page.locator("input").last().inputValue(), "");

    // Neither a one-time Studio response nor an optional site permission on its own
    // activates automatic filling. Browser refusal also prevents manual filling.
    await worker.evaluate(() => {
      connection = { disconnect() {} };
      requestCredential = async (site, automatic, selection) => {
        if (automatic) calls.push("automatic");
        if (!selection) return { accounts: [{ id: "1", login: "test" }], ticket: "ticket",
          siteKey: "test", session: globalThis.allowSession };
        return { login: "test", password: "example", session: globalThis.allowSession };
      };
    });
    for (const [access, session] of [[false, true], [true, false]]) {
      await worker.evaluate(value => { globalThis.allowSession = value; }, session);
      await page.setContent(form);
      assert.equal(await click(access), access ? "done" : "siteDenied");
      if (!access) assert.equal(await page.locator("input").last().inputValue(), "");
      assert.deepEqual(await worker.evaluate(() => requestedSite), [origin + "/*"]);
      assert.equal(await worker.evaluate(() => sessionSites.size), 0);
    }
    await worker.evaluate(() => { globalThis.allowSession = true; });
    await page.setContent(form);
    assert.equal(await click(true), "done");
    assert.deepEqual(await worker.evaluate(() => [...sessionSites]), [origin]);
    await worker.evaluate(() => closeConnection(connection));
    assert.equal(await worker.evaluate(() => sessionSites.size), 0);

    await worker.evaluate(() => {
      connection = { disconnect() {} };
      globalThis.selections = [];
      requestCredential = async (site, automatic, selection) => {
        if (!selection) return {
          accounts: [{ id: "1", login: "first", title: "Work" },
            { id: "2", login: "second", title: "<b>Private</b>" }],
          ticket: "ticket", siteKey: "test", session: true
        };
        selections.push(selection);
        return { login: selection.id === "1" ? "first" : "second", password: "example", session: true };
      };
    });
    await page.setContent(form);
    const start = click(true);
    const picker = await menu();
    await picker.locator("#search").fill("none");
    assert.equal(await picker.locator("#empty").isVisible(), true);
    await picker.locator("#search").fill("pRiVaTe");
    assert.equal(await picker.locator(".account:visible b").textContent(), "second");
    await picker.locator("#search").fill("FIRST");
    assert.equal(await picker.locator(".account:visible b").textContent(), "first");
    await picker.locator("#search").fill("");
    assert.equal(await page.evaluate(() => document.documentElement.innerHTML.includes("Private")), false);
    assert.equal(await picker.locator(".account span").last().textContent(), "<b>Private</b>");
    assert.equal(await picker.locator(".account span b").count(), 0);
    assert.equal(await page.locator("input").last().inputValue(), "");
    const box = await page.locator("input").first().boundingBox();
    const panel = await picker.locator("body").boundingBox();
    assert.ok(Math.abs(box.x - panel.x) < 3 && panel.y > box.y + box.height && panel.y < box.y + box.height + 12);
    await picker.evaluate(() => document.querySelector(".star").click());
    await page.evaluate(() => window.frames[0]?.postMessage({ id: "1", changeDefault: true }, "*"));
    assert.deepEqual(await worker.evaluate(() => selections), []);
    await picker.locator(".star").last().click();
    assert.equal(await start, "done");
    assert.deepEqual(await worker.evaluate(() => selections), [{ ticket: "ticket", id: "2" }]);
    assert.deepEqual(await worker.evaluate(() => chrome.storage.local.get(null)), { test: "2" });
    assert.equal(await page.locator("input").first().inputValue(), "second");
    const again = click(true);
    const nextPicker = await menu();
    await nextPicker.locator(".account").first().click();
    assert.equal(await again, "done");
    assert.equal(await page.locator("input").first().inputValue(), "first");
    assert.deepEqual(await worker.evaluate(() => chrome.storage.local.get(null)), { test: "2" });
    await page.locator("input").last().fill("manual");
    const cancelSave = click(true);
    await (await notice()).locator("#close").click();
    assert.equal(await cancelSave, "fill");
    assert.equal(await page.locator("input").last().inputValue(), "manual");
    await page.setContent(form);
    const canceled = click(true);
    await menu();
    await page.keyboard.press("Escape");
    assert.equal(await canceled, "fill");
    assert.equal(await page.locator("input").last().inputValue(), "");
    assert.equal(await worker.evaluate(() => selections.length), 2);
    await page.setContent(form);
    await page.locator("input").first().fill("first");
    assert.equal(await worker.evaluate(async () => run((await chrome.tabs.query({ active: true }))[0], true)), "fill");
    const filtered = click(true);
    const match = await menu(page, 1);
    assert.equal(await match.locator(".account b").textContent(), "first");
    assert.equal(await worker.evaluate(() => selections.length), 2);
    await page.evaluate(() => document.querySelector("form").action = "https://elsewhere.test/");
    await match.locator(".account").click();
    assert.equal(await filtered, "changed");
    assert.equal(await worker.evaluate(() => selections.length), 2);
    await page.setContent(form);
    const replaced = click(true);
    const original = await menu();
    await page.evaluate(() => document.querySelector("form").innerHTML += "");
    await original.locator(".account").first().click();
    assert.equal(await replaced, "changed");
    assert.equal(await worker.evaluate(() => selections.length), 2);
    await page.setContent(form);
    const hidden = click(true);
    const obscured = await menu();
    await page.evaluate(() => document.documentElement.lastElementChild.style.setProperty("opacity", "0", "important"));
    await obscured.locator(".account").first().click();
    assert.equal(await hidden, "fill");
    assert.equal(await worker.evaluate(() => selections.length), 2);
    await page.setContent(form);
    const keyboard = click(true);
    await menu();
    await page.locator("input").first().focus();
    await page.keyboard.press("ArrowDown");
    await page.waitForTimeout(100);
    await page.keyboard.press("Enter");
    assert.equal(await keyboard, "done");
    assert.equal(await page.locator("input").first().inputValue(), "first");
    await worker.evaluate(() => closeConnection(connection));

    await worker.evaluate(() => {
      globalThis.writes = 0;
      requestCredential = async (site, automatic, selection) => {
        if (site !== "https://login.example.test" || automatic || selection.action !== "save" ||
            selection.entry.login !== "tester" || selection.entry.password !== "sample") throw Error("Save request");
        writes++;
        return { state: "saved" };
      };
    });
    await page.goto(origin + "/field");
    await page.locator("input").first().fill("tester");
    await page.locator("input").last().fill("sample");
    await icon(page, page.locator("input").last());
    const save = await notice();
    await save.evaluate(() => document.querySelector(".notice button").click());
    assert.equal(await worker.evaluate(() => writes), 0);
    await save.locator(".notice button").click();
    await idle();
    assert.equal(await worker.evaluate(() => writes), 1);
    const signup = vertical.replace(password, '<input type="password" autocomplete="new-password">'.repeat(2));
    await context.route(origin + "/signup", route => route.fulfill({ contentType: "text/html", body: signup }));
    await page.goto(origin + "/signup");
    await icon(page, page.locator("input").nth(1));
    const generator = await notice();
    await generator.locator("select").selectOption("24");
    await generator.locator(".notice button").click();
    await idle();
    assert.equal(await page.evaluate(() => {
      const [a, b] = document.querySelectorAll("input[type=password]");
      return a.value === b.value && a.value.length === 24 && [/[a-z]/, /[A-Z]/, /[0-9]/, /\W|_/].every(r => r.test(a.value));
    }), true);
    await page.locator("input").last().fill("different");
    const mismatch = click(true);
    await (await notice()).locator(".notice button").click();
    assert.equal(await mismatch, "mismatch");
    await page.setContent(signup.replace("<form>", '<form action="https://other.example.test">'));
    assert.equal(await click(true), "form");
    assert.equal(await worker.evaluate(() => writes), 1);
    assert.deepEqual(await worker.evaluate(() => chrome.storage.local.get(null)), { test: "2" });
    console.log("PASS: status, account search, explicit save, generator, mismatch and unsafe destination");

    for (const change of ["replace", "reload", "switch"]) {
      await page.setContent(form);
      await worker.evaluate(async () => {
        requestCredential = () => new Promise(resolve => { globalThis.approve = resolve; });
        globalThis.result = run((await chrome.tabs.query({ active: true }))[0]).catch(() => "changed");
      });
      for (let i = 0; i < 50 && !await worker.evaluate(() => !!globalThis.approve); i++) await page.waitForTimeout(20);
      if (change === "reload") await page.reload();
      if (change === "switch") await context.newPage();
      else await page.setContent(form);
      assert.equal(await worker.evaluate(() => {
        approve({ accounts: [{ id: "1", login: "test" }], ticket: "ticket", siteKey: "test" });
        delete globalThis.approve;
        return result;
      }), "changed");
      assert.equal(await page.locator("input").last().inputValue(), "");
    }
    console.log("PASS: Chromium extension identity, site filtering, login events, changed document and form");
  } finally { await context.close(); }
}

(async () => {
  const tmp = await fs.mkdtemp(path.join(os.tmpdir(), "studio-browser-test-"));
  try { await check(path.resolve(process.argv[2]), tmp); }
  finally { await fs.rm(tmp, { recursive: true, force: true, maxRetries: 3 }); }
})().catch(err => { console.error(err); process.exitCode = 1; });
