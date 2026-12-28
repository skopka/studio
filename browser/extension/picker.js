// This document is web-accessible, but has no data until the worker authenticates
// the single-use nonce sent directly to this frame by the isolated content script.
const text = key => chrome.i18n.getMessage(key);
const list = document.querySelector("main");
const search = document.querySelector("#search");
const closeButton = document.querySelector("#close");
const port = chrome.runtime.connect({ name: "picker" });
let ready = false;
window.addEventListener("message", event => {
  if (!ready && event.source === parent && typeof event.data?.skopka === "string")
    port.postMessage({ requestId: event.data.skopka });
  if (ready && event.source === parent && event.data?.focusFirst)
    (search.hidden ? list.querySelector("button") : search)?.focus();
});
port.onDisconnect.addListener(() => {
  document.body.hidden = true;
  list.replaceChildren();
});
function onClick(button, action) {
  button.addEventListener("click", event => {
    if (event.isTrusted && ready && document.visibilityState === "visible")
      port.postMessage(typeof action === "function" ? action() : action);
  });
}
port.onMessage.addListener(({ accounts, defaultId, notice }) => {
  if (ready) return;
  ready = true;
  document.documentElement.lang = chrome.i18n.getUILanguage();
  closeButton.title = text("close");
  onClick(closeButton, { cancel: true });
  if (notice) {
    list.className = "notice";
    list.setAttribute("role", "dialog");
    const site = document.createElement("b");
    site.textContent = notice.origin;
    site.title = notice.origin;
    const message = document.createElement("p");
    message.textContent = text(notice.key);
    list.append(site, message);
    document.querySelector("footer").hidden = true;
    document.body.hidden = false;
    if (notice.key !== "siteDenied") {
      const request = document.createElement("button");
      request.textContent = text(({ access: "requestAccess", offerSave: "sendSave",
        offerGenerate: "generate" })[notice.key] ?? "retry");
      if (notice.key === "offerGenerate") {
        const label = document.createElement("label");
        const length = document.createElement("select");
        for (const n of [16, 20, 24, 32]) length.add(new Option(String(n), String(n), n === 20, n === 20));
        label.append(text("length"), length);
        list.append(label);
        onClick(request, () => ({ request: true, length: Number(length.value) }));
      } else onClick(request, { request: true });
      list.append(request);
    }
    return;
  }
  for (const { id, login, title } of accounts) {
    const row = document.createElement("section");
    const account = document.createElement("button");
    account.className = "account";
    const primary = document.createElement("b");
    const secondary = document.createElement("span");
    primary.textContent = login || title;
    secondary.textContent = login ? title : text("passwordOnly");
    account.title = primary.textContent + " · " + secondary.textContent;
    account.dataset.id = id;
    account.append(primary, secondary);
    onClick(account, { id });
    const star = document.createElement("button");
    const selected = id === defaultId;
    star.className = "star";
    star.textContent = selected ? "★" : "☆";
    star.setAttribute("aria-pressed", String(selected));
    star.title = text(selected ? "unsetDefault" : "setDefault");
    star.setAttribute("aria-label", star.title + " · " + primary.textContent);
    onClick(star, { id, changeDefault: true });
    row.append(account, star);
    list.append(row);
  }
  if (accounts.length > 1) {
    search.hidden = false;
    search.placeholder = text("search");
    search.setAttribute("aria-label", search.placeholder);
    const empty = document.createElement("p");
    empty.id = "empty";
    empty.hidden = true;
    empty.setAttribute("role", "status");
    empty.textContent = text("noMatches");
    list.append(empty);
    search.addEventListener("input", () => {
      const query = search.value.trim().toLocaleLowerCase();
      for (const row of list.querySelectorAll("section"))
        row.hidden = !row.firstChild.title.toLocaleLowerCase().includes(query);
      empty.hidden = !!list.querySelector("section:not([hidden])");
      list.scrollTop = 0;
    });
  }
  document.querySelector("footer").textContent = text("starHelp");
  document.body.hidden = false;
});
document.addEventListener("keydown", event => {
  if (!event.isTrusted || !ready || event.isComposing || event.target.tagName === "SELECT") return;
  if (event.key === "Escape") port.postMessage({ cancel: true });
  const rows = [...list.querySelectorAll("section:not([hidden]) .account")];
  if (event.key === "Enter" && event.target === search && rows.length)
    port.postMessage({ id: rows[0].dataset.id });
  if (event.key === "ArrowUp" || event.key === "ArrowDown") {
    event.preventDefault();
    if (!rows.length) return;
    const index = rows.indexOf(document.activeElement);
    const step = event.key === "ArrowDown" ? 1 : -1;
    rows[index < 0 ? (step > 0 ? 0 : rows.length - 1) : (index + step + rows.length) % rows.length].focus();
  }
});
