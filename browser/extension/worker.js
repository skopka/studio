// Runs in the extension's isolated world, first to inspect and then in the same document to fill.
async function loginForm(origin, requestId, automatic, iconId, credential) {
  if (window !== window.top || !isSecureContext || window.origin !== origin ||
      location.origin !== origin || document.visibilityState !== "visible") return "changed";

  const fields = globalThis.skopkaFields;
  if (!fields) return "form";
  const { visible, unobstructed } = fields;
  // Give client-rendered sign-in pages a chance to mount their form. No credentials
  // have been requested at this point. Stop observing if the tab becomes hidden.
  if (automatic && !credential) {
    const mounted = () => Array.from(document.querySelectorAll('input[type="password"]'))
      .some(input => visible(input) && unobstructed(input));
    if (!mounted()) {
      await new Promise(resolve => {
        const observer = new MutationObserver(() => { if (mounted()) finish(); });
        const timeout = setTimeout(finish, 10000);
        function finish() {
          observer.disconnect();
          clearTimeout(timeout);
          document.removeEventListener("visibilitychange", finish);
          resolve();
        }
        document.addEventListener("visibilitychange", finish);
        observer.observe(document.documentElement, {
          childList: true, subtree: true, attributes: true,
          attributeFilter: ["type", "class", "style", "disabled", "readonly", "hidden"]
        });
      });
    }
    if (document.visibilityState !== "visible" || !mounted()) return "form";
  }
  const found = fields.find(automatic || !!iconId);
  if (!found || (iconId && !fields.matches(iconId, found.username) && !fields.matches(iconId, found.password)))
    return "form";
  const { password, username, form } = found;
  const originalPassword = password.value;
  const ready = () => found.ready() && password.value === originalPassword;

  // A toolbar click can switch accounts only if both fields still contain exactly
  // what this extension filled. Never keep a second copy of the password.
  async function fingerprint(salt, name, secret) {
    const bytes = new TextEncoder().encode(JSON.stringify([salt, name, secret]));
    try { return String(new Uint8Array(await crypto.subtle.digest("SHA-256", bytes))); }
    finally { bytes.fill(0); }
  }
  const originalLogin = username?.value ?? "";
  const last = globalThis.skopkaFilled;
  if (originalPassword && (automatic || last?.password.deref() !== password ||
      (last.username && last.username.deref()) !== username ||
      last.hash !== await fingerprint(last.salt, originalLogin, originalPassword) ||
      !ready() || (username?.value ?? "") !== originalLogin)) return "form";
  if (!credential) {
    globalThis.skopkaForm?.close?.();
    globalThis.skopkaForm = { requestId, password: new WeakRef(password),
      username: username && new WeakRef(username), form: form && new WeakRef(form),
      originalLogin, replacing: !!originalPassword };
    return { login: originalPassword ? "" : originalLogin };
  }
  const previous = globalThis.skopkaForm;
  if (previous?.requestId !== requestId || previous.password.deref() !== password ||
      (previous.username && previous.username.deref()) !== username ||
      (previous.form && previous.form.deref()) !== form || previous.originalLogin !== originalLogin ||
      previous.replacing !== !!originalPassword) return "changed";
  if (credential === "verify") return "ready";
  delete globalThis.skopkaForm;
  if (!originalPassword && originalLogin && originalLogin !== credential.login) return "login";

  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set;
  function fill(input, value) {
    setter.call(input, value);
    input.dispatchEvent(new Event("input", { bubbles: true }));
    input.dispatchEvent(new Event("change", { bubbles: true }));
  }
  if (username && username.value !== credential.login) {
    fill(username, credential.login);
    // Input handlers can replace the form synchronously.
    if (!ready() || !username.isConnected || username.value !== credential.login) return "changed";
  }
  fill(password, credential.password);
  const salt = crypto.randomUUID();
  globalThis.skopkaFilled = { password: previous.password, username: previous.username, salt,
    hash: await fingerprint(salt, username ? credential.login : "", credential.password) };
  return "done";
}

// The page sees an empty host. Labels stay in an extension-origin frame. A page
// embedding its own picker.html cannot guess the nonce or receive the account list.
function mountPicker(requestId, url, count) {
  const state = globalThis.skopkaForm;
  if (state?.requestId !== requestId || document.visibilityState !== "visible") return false;
  const anchor = (state.username || state.password).deref();
  if (!anchor?.isConnected) return false;
  const host = document.createElement("div");
  const frame = document.createElement("iframe");
  const shadow = host.attachShadow({ mode: "closed" });
  shadow.append(frame);
  host.style.cssText = "all:initial!important;position:fixed!important;z-index:2147483647!important;" +
    "display:block!important;box-shadow:0 6px 24px #0f292433!important;border-radius:12px!important;";
  frame.title = "Skopka Studio";
  frame.style.cssText = "display:block;width:100%;height:100%;border:0;border-radius:12px;";
  const controller = new AbortController();
  let bounds;
  const options = { capture: true, signal: controller.signal };
  function close() {
    const rect = frame.getBoundingClientRect();
    const intact = bounds && host.isConnected && Math.abs(rect.width - bounds.width) < 1 && Math.abs(rect.height - bounds.height) < 1 &&
      Math.abs(rect.x - bounds.left) < 1 && Math.abs(rect.y - bounds.top) < 1 &&
      document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2) === host &&
      [host, document.documentElement].every(node => {
        const style = getComputedStyle(node);
        return style.opacity === "1" && style.visibility === "visible" && style.filter === "none" &&
          style.transform === "none" && style.clipPath === "none";
      });
    controller.abort();
    host.remove();
    delete state.close;
    return !!intact;
  }
  function position() {
    const rect = anchor.getBoundingClientRect();
    const below = innerHeight - rect.bottom - 12;
    const above = rect.top - 12;
    const desired = count ? 88 + Math.min(count, 5) * 56 + (count > 1 ? 44 : 0) : 236;
    const flip = below < Math.min(desired, 200) && above > below;
    const height = Math.min(desired, flip ? above : below);
    const width = Math.round(Math.min(innerWidth - 16, Math.max(rect.width, 316), 460));
    if (!anchor.isConnected || height < 144 || width < 220 || rect.top >= innerHeight ||
        rect.bottom <= 0 || rect.right <= 0 || rect.left >= innerWidth) return close();
    bounds = { width, height: Math.floor(height),
      left: Math.max(8, Math.min(rect.left, innerWidth - width - 8)),
      top: flip ? rect.top - height - 5 : rect.bottom + 5 };
    for (const [name, value] of Object.entries(bounds)) host.style.setProperty(name, value + "px", "important");
  }
  state.close = close;
  document.addEventListener("pointerdown", event => {
    if (event.target !== host && event.target !== anchor && !globalThis.skopkaFields.isIcon(event.target)) close();
  }, options);
  document.addEventListener("keydown", event => {
    if (event.key === "Escape") close();
    if (event.key === "ArrowDown" && event.target === anchor && event.isTrusted) {
      event.preventDefault();
      frame.focus();
      frame.contentWindow?.postMessage({ focusFirst: true }, new URL(url).origin);
    }
  }, options);
  document.addEventListener("visibilitychange", close, options);
  window.addEventListener("pagehide", close, options);
  window.addEventListener("resize", position, options);
  document.addEventListener("scroll", position, options);
  anchor.addEventListener("input", close, options);
  state.password.deref()?.addEventListener("input", close, options);
  frame.addEventListener("load", () => {
    frame.contentWindow?.postMessage({ skopka: requestId }, new URL(url).origin);
  }, { once: true });
  frame.src = url;
  document.documentElement.append(host);
  position();
  return host.isConnected;
}

const pickers = new Map();
const pickerUrl = chrome.runtime.getURL("picker.html");
chrome.runtime.onConnect.addListener(port => {
  const source = port.sender;
  if (port.name !== "picker" || source?.id !== chrome.runtime.id || source.url !== pickerUrl ||
      !source.tab || !source.frameId) return port.disconnect();
  let active;
  port.onMessage.addListener(message => {
    if (!active) {
      const picker = pickers.get(message?.requestId);
      if (!picker || picker.port || picker.tabId !== source.tab.id) return port.disconnect();
      active = picker;
      active.port = port;
      port.postMessage({ accounts: active.accounts, defaultId: active.defaultId, notice: active.notice });
    } else if (active.notice) {
      active.finish(message?.request === true && active.notice.key !== "siteDenied" ?
        { request: true, length: active.notice.key === "offerGenerate" ? message.length : null } : null);
    } else {
      const account = active.accounts.find(a => a.id === message?.id);
      active.finish(account ? { account, changeDefault: message.changeDefault === true } : null);
    }
  });
  port.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    active?.finish(null);
  });
});

async function showPanel(target, requestId, accounts, defaultId, notice) {
  let finish;
  const choice = new Promise(resolve => { finish = resolve; });
  const state = { tabId: target.tabId, accounts, defaultId, notice, finish };
  pickers.set(requestId, state);
  const loaded = setTimeout(() => { if (!state.port) finish(null); }, 5000);
  const timeout = setTimeout(() => finish(null), 90000);
  let result;
  try {
    const [frame] = await chrome.scripting.executeScript({
      target, func: mountPicker, args: [requestId, pickerUrl, accounts.length]
    });
    if (!frame?.result) return null;
    result = await choice;
  } finally {
    clearTimeout(loaded);
    clearTimeout(timeout);
    pickers.delete(requestId);
    state.port?.disconnect();
    const [closed] = await chrome.scripting.executeScript({
      target, args: [requestId], func: id => {
        return globalThis.skopkaForm?.requestId === id && globalThis.skopkaForm.close?.();
      }
    }).catch(() => []);
    if (!closed?.result) result = null;
  }
  return result;
}

// Only opaque vault/site keys and entry IDs persist. Private windows keep their
// choice in memory in their separate worker and never read the regular profile.
const privateDefaults = new Map();
const trustedStorage = chrome.storage.local.setAccessLevel({ accessLevel: "TRUSTED_CONTEXTS" })
  .then(() => chrome.storage.local).catch(() => null);
async function getDefault(key) {
  if (chrome.extension.inIncognitoContext) return privateDefaults.get(key);
  return (await (await trustedStorage)?.get(key))?.[key];
}
async function setDefault(key, id) {
  if (chrome.extension.inIncognitoContext) {
    if (id) privateDefaults.set(key, id);
    else privateDefaults.delete(key);
    return;
  }
  const storage = await trustedStorage;
  if (id) await storage.set({ [key]: id });
  else await storage.remove(key);
}

// The native process owns the session. Keep only approved origins and tab IDs
// in this worker, never credentials. A new port starts with no approvals.
const hostName = "ru.skopka.studio";
let connection, received;
const sessionSites = new Set();
const attemptedTabs = new Set();

function closeConnection(port) {
  if (connection !== port) return;
  connection = undefined;
  void indicate("offline");
  sessionSites.clear();
  attemptedTabs.clear();
  privateDefaults.clear();
  for (const picker of pickers.values()) picker.finish(null);
  port.disconnect();
  received?.({ error: "host" });
}

function openConnection() {
  const port = chrome.runtime.connectNative(hostName);
  port.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    closeConnection(port);
  });
  port.onMessage.addListener(reply => {
    if (connection === port) received?.(reply);
  });
  return port;
}

// Chrome can stay running in the background after the last window closes.
chrome.windows.onRemoved.addListener(async () => {
  const port = connection;
  if (port && !(await chrome.windows.getAll()).length) closeConnection(port);
});

function requestCredential(origin, automatic = false, selection = null) {
  if (received || (automatic && (!connection || !sessionSites.has(origin))))
    return Promise.resolve({ error: "busy" });
  return new Promise(resolve => {
    const port = connection ??= openConnection();
    const timeout = setTimeout(() => finish({ error: "offline" }), 130000);
    function finish(reply) {
      clearTimeout(timeout);
      received = undefined;
      if (reply?.error === "offline") closeConnection(port);
      resolve(reply);
    }
    received = finish;
    try { port.postMessage({ origin, automatic, action: selection ? "select" : "accounts", ...selection }); }
    catch { closeConnection(port); }
  });
}

const feedback = new Map();
const actionTabs = new Set();
let studioState = "offline", lastCheck = 0, checking;
async function indicate(key, tabId) {
  if (tabId === undefined) {
    studioState = key;
    for (const id of actionTabs) if (!feedback.has(id)) void indicate(key, id);
  }
  const [text, color] = key === "ready" ? ["●", "#11654e"] :
    key === "locked" ? ["PIN", "#966100"] : key === "busy" ? ["…", "#966100"] :
    key === "offline" || key === "host" ? ["–", "#52635b"] :
    key === "choose" ? ["▾", "#11654e"] : key === "confirm" ? ["…", "#345078"] :
    ["done", "generated", "saved", "updated", "unchanged"].includes(key) ? ["✓", "#11654e"] : ["!", "#a92034"];
  await Promise.all([
    chrome.action.setBadgeBackgroundColor({ tabId, color }),
    chrome.action.setBadgeText({ tabId, text }),
    chrome.action.setTitle({ tabId, title: chrome.i18n.getMessage(key) })
  ]).catch(() => {});
}

async function status(tabId, key) {
  actionTabs.add(tabId);
  clearTimeout(feedback.get(tabId));
  const restore = async () => {
    feedback.delete(tabId);
    await indicate(studioState, tabId);
    void refreshStudio(true);
  };
  if (key === "fill") return restore();
  feedback.set(tabId, setTimeout(restore, ["confirm", "choose"].includes(key) ? 130000 : 5000));
  await indicate(key, tabId);
}

// Probes never carry an origin or credentials, and cannot prompt for an unlock.
async function refreshStudio(force = false) {
  if (pending || received || checking || (!force && Date.now() - lastCheck < 10000)) return;
  lastCheck = Date.now();
  const port = connection;
  try {
    checking = port ? requestCredential(undefined, false, { action: "status" }) :
      chrome.runtime.sendNativeMessage(hostName, { action: "status" });
    const reply = await checking;
    if (connection !== port) return;
    const key = ["ready", "locked", "empty", "busy"].includes(reply?.state) ? reply.state :
      reply?.error === "denied" ? "denied" : "offline";
    await indicate(key);
  } catch { if (!connection) await indicate("host"); }
  finally { checking = undefined; }
}

function siteOf(tab) {
  if (!tab.url?.startsWith("https://")) return null;
  const url = new URL(tab.url);
  if (url.username || url.password || url.hostname.includes("*")) return null;
  return url.origin;
}

async function stillActive(tab) {
  const current = await chrome.tabs.get(tab.id);
  return current.active && current.windowId === tab.windowId && current.url === tab.url && !current.pendingUrl;
}

// Browser permission only enables the field button. It is independent of the
// native session, and never authorizes reading accounts from Studio.
const fieldScript = "skopka-field";
let registration = Promise.resolve();
function syncFields() {
  registration = registration.then(async () => {
    const { origins } = await chrome.permissions.getAll();
    const matches = (origins ?? []).filter(site => site.startsWith("https://")).sort();
    const [existing] = await chrome.scripting.getRegisteredContentScripts({ ids: [fieldScript] });
    if (!matches.length) {
      if (existing) await chrome.scripting.unregisterContentScripts({ ids: [fieldScript] });
      return;
    }
    const script = { id: fieldScript, matches, js: ["field.js"], runAt: "document_idle" };
    if (!existing) await chrome.scripting.registerContentScripts([script]);
    else if (existing.matches.slice().sort().join() !== matches.join())
      await chrome.scripting.updateContentScripts([script]);
  }).catch(() => {}); // The toolbar still works if browser policy prevents registration.
  return registration;
}
chrome.runtime.onInstalled.addListener(syncFields);
chrome.permissions.onAdded.addListener(syncFields);
chrome.permissions.onRemoved.addListener(() => {
  if (connection) closeConnection(connection);
  void syncFields();
});
void syncFields();

function allowedSite(origin) {
  return chrome.permissions.contains({ origins: [origin + "/*"] }).catch(() => false);
}

function installField(tabId) {
  return chrome.scripting.executeScript({ target: { tabId, frameIds: [0] }, files: ["field.js"] });
}

async function run(tab, automatic = false, siteAccess = false, inline = null) {
  const origin = siteOf(tab);
  if (!origin) return "https";
  const initialPort = connection;
  if (automatic && (!initialPort || !sessionSites.has(origin))) return "denied";
  const tabId = tab.id;
  const requestId = crypto.randomUUID();
  if (!inline) await installField(tabId);
  const args = [origin, requestId, automatic, inline?.id ?? null];
  const [page] = await chrome.scripting.executeScript({
    target: inline ? { tabId, documentIds: [inline.documentId] } : { tabId, frameIds: [0] },
    func: loginForm, args
  });
  if (typeof page?.result?.login !== "string" || !page.documentId) return "form";
  const target = { tabId, documentIds: [page.documentId] };
  if (!await stillActive(tab) || (automatic && (pending || connection !== initialPort))) return "changed";
  const verify = async () => {
    const [check] = await chrome.scripting.executeScript({ target, func: loginForm, args: [...args, "verify"] });
    return check?.result === "ready" && await stillActive(tab) && await allowedSite(origin);
  };
  const notice = key => showPanel(target, requestId, [], null, { key, origin });
  if (inline && !siteAccess) {
    await notice("siteDenied");
    return "siteDenied";
  }
  if (inline && (!connection || !sessionSites.has(origin))) {
    if (!await notice("access")) return "fill";
    if (!await verify()) return "changed";
  }
  if (!automatic) await status(tabId, "confirm");
  let list = await requestCredential(origin, automatic);
  while (!automatic && ["host", "offline"].includes(list?.error)) {
    await status(tabId, list.error);
    if (!await stillActive(tab) || !await notice(list.error)) return "fill";
    if (!await verify()) return "changed";
    await status(tabId, "confirm");
    list = await requestCredential(origin, false);
  }
  if (list?.error === "denied") sessionSites.delete(origin);
  if (["denied", "offline"].includes(list?.error)) return list.error;
  if (automatic && (list?.session !== true || connection !== initialPort)) return "denied";
  if (!Array.isArray(list?.accounts) || !list.ticket || !list.siteKey) return "host";
  const port = connection;
  if (!automatic) {
    if (list.session === true && siteAccess && port) sessionSites.add(origin);
    else sessionSites.delete(origin);
  }
  const accounts = list.accounts.filter(a => !page.result.login || a.login === page.result.login);
  if (!accounts.length) return "login";
  const defaultId = await getDefault(list.siteKey).catch(() => undefined);
  // Prefilling a username must not let page scripts choose an arbitrary password.
  let account = list.accounts.length === 1 ? accounts[0] : automatic && accounts.find(a => a.id === defaultId);
  let changeDefault = false;
  if (!await stillActive(tab) || connection !== port || !await allowedSite(origin)) return "changed";
  if (!account) {
    if (automatic) return "fill";
    await status(tabId, "choose");
    const choice = await showPanel(target, requestId, accounts, defaultId);
    if (!choice) return "fill";
    ({ account, changeDefault } = choice);
  }
  // Check again after the user interacted with the list, before requesting a password.
  if (!await verify() || connection !== port) return "changed";
  const reply = await requestCredential(origin, automatic, { ticket: list.ticket, id: account.id });
  if (["denied", "offline"].includes(reply?.error)) return reply.error;
  if (reply?.login !== account.login || typeof reply?.password !== "string" || !reply.password ||
      reply.session !== list.session) return "host";
  if (!await stillActive(tab) || !await allowedSite(origin) || connection !== port) return "changed";
  const [filled] = await chrome.scripting.executeScript({
    target, func: loginForm,
    args: [...args, { login: reply.login, password: reply.password }]
  });
  if (filled?.result === "done" && changeDefault) {
    try { await setDefault(list.siteKey, defaultId === account.id ? null : account.id); }
    catch { return "saveFailed"; }
  }
  return filled?.result ?? "changed";
}

async function passwordTools(tab, origin, inline) {
  const requestId = crypto.randomUUID();
  const target = { tabId: tab.id, documentIds: [inline.documentId] };
  async function action(choice) {
    if (!await stillActive(tab) || !await allowedSite(origin)) return "siteDenied";
    const [page] = await chrome.scripting.executeScript({
      target, args: [origin, inline.id, requestId, choice],
      func: (site, id, request, decision) => {
        if (window !== window.top || !isSecureContext || window.origin !== site ||
            location.origin !== site || document.visibilityState !== "visible") return "changed";
        return globalThis.skopkaFields?.passwordAction(id, request, decision);
      }
    });
    return page?.result ?? "changed";
  }
  const key = await action(null);
  if (!["offerGenerate", "offerSave"].includes(key)) return key;
  const choice = await showPanel(target, requestId, [], null, { key, origin });
  if (!choice) return "fill";
  const entry = await action(choice);
  if (typeof entry === "string") return entry;
  if (key !== "offerSave" || !await stillActive(tab) || !await allowedSite(origin)) return "changed";
  await status(tab.id, "confirm");
  const saving = requestCredential(origin, false, { action: "save", entry });
  // postMessage serializes the payload synchronously. Do not retain it during consent.
  entry.password = "";
  const reply = await saving;
  if (["saved", "updated"].includes(reply?.state)) sessionSites.delete(origin);
  if (["saved", "updated", "unchanged", "busy"].includes(reply?.state)) return reply.state;
  return ["offline", "host"].includes(reply?.error) ? reply.error : "notSaved";
}

let pending = false;
async function manualFill(tab, inline = null) {
  if (pending || (received && !checking)) return;
  pending = true;
  try {
    const origin = siteOf(tab);
    // Only the toolbar gesture requests browser permission. A field click can
    // ask Studio for access but cannot expand the browser's site permissions.
    const access = origin && (inline ? await allowedSite(origin) :
      await chrome.permissions.request({ origins: [origin + "/*"] }).catch(() => false));
    if (origin && !access && !inline) {
      sessionSites.delete(origin);
      await installField(tab.id).catch(() => {});
      await status(tab.id, "siteDenied");
      return "siteDenied";
    }
    if (checking && received) await checking;
    let result;
    if (inline?.tools) result = await passwordTools(tab, origin, inline);
    else {
      result = await run(tab, false, access, inline).catch(() => "changed");
      if (result === "form" && !inline && access) {
        const [page] = await installField(tab.id);
        if (page?.documentId) result = await passwordTools(tab, origin, { documentId: page.documentId, id: null });
      }
    }
    if (result === "done") attemptedTabs.add(tab.id);
    await status(tab.id, result);
    return result;
  } catch {
    // The tab may already be gone. Never log the request or the response.
  } finally {
    pending = false;
  }
}
chrome.action.onClicked.addListener(tab => manualFill(tab));
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  const tab = sender.tab;
  if (!["openAccounts", "passwordTools"].includes(message?.type) || typeof message.id !== "string" || sender.id !== chrome.runtime.id ||
      sender.frameId !== 0 || !sender.documentId || !tab?.active || !siteOf(tab) ||
      sender.origin !== siteOf(tab) || sender.url !== tab.url) return;
  manualFill(tab, { id: message.id, documentId: sender.documentId, tools: message.type === "passwordTools" })
    .then(() => respond(true));
  return true;
});

async function onPage(tab) {
  if (!sessionSites.size || !tab.active || tab.status !== "complete" || pending || attemptedTabs.has(tab.id)) return;
  const origin = siteOf(tab);
  if (!sessionSites.has(origin)) return;
  attemptedTabs.add(tab.id);
  try {
    if (!await chrome.permissions.contains({ origins: [origin + "/*"] })) {
      sessionSites.delete(origin);
      return;
    }
    if (checking && received) await checking;
    const result = await run(tab, true);
    if (["done", "fill", "saveFailed"].includes(result)) await status(tab.id, result);
  } catch {
    // Navigation, a closed tab or revoked site access cancels an automatic attempt.
  }
}

chrome.tabs.onUpdated.addListener((tabId, change, tab) => {
  if (change.status === "loading") attemptedTabs.delete(tabId);
  if (change.status === "complete") void onPage(tab);
});
chrome.tabs.onActivated.addListener(({ tabId }) => {
  void refreshStudio();
  if (sessionSites.size) chrome.tabs.get(tabId).then(onPage).catch(() => {});
});
chrome.tabs.onRemoved.addListener(tabId => {
  actionTabs.delete(tabId);
  attemptedTabs.delete(tabId);
  clearTimeout(feedback.get(tabId));
  feedback.delete(tabId);
});
chrome.runtime.onStartup.addListener(() => refreshStudio());
chrome.runtime.onInstalled.addListener(() => refreshStudio());
setInterval(() => { if (connection) void refreshStudio(); }, 15000);
