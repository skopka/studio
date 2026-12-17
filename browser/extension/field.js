// Runs only in the isolated top-frame world of a browser-approved HTTPS page.
// Focusing an input neither reads its value nor contacts the worker or Studio.
(() => {
  if (window !== window.top || !isSecureContext || location.protocol !== "https:" ||
      window.origin !== location.origin || globalThis.skopkaFields?.root === document.documentElement) return;
  globalThis.skopkaFields?.dispose();
  function visible(input) {
    if (input.matches(":disabled") || input.readOnly || input.closest("[inert], [hidden]")) return false;
    const box = input.getBoundingClientRect();
    return box.width > 0 && box.height > 0 && input.checkVisibility({
      checkOpacity: true, checkVisibilityCSS: true
    });
  }
  function unobstructed(input) {
    const box = input.getBoundingClientRect();
    return box.width >= 8 && box.height >= 8 &&
      document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2) === input;
  }
  function autocomplete(input, field) {
    return input.autocomplete.toLowerCase().split(/\s+/).includes(field);
  }
  function safeDestination(form) {
    if (!form) return true;
    // Include submit buttons that override the form destination, even outside the form.
    const targets = [form, ...Array.from(document.querySelectorAll("button[formaction],input[formaction]"))
      .filter(button => button.form === form)];
    for (const target of targets) {
      const action = target.getAttribute(target === form ? "action" : "formaction");
      if (action) {
        let url;
        try { url = new URL(action, document.baseURI); } catch { return false; }
        if (url.protocol !== "https:" || url.origin !== location.origin || url.username || url.password) return false;
      }
    }
    return true;
  }

  function find(automatic = false) {
    const inputs = Array.from(document.querySelectorAll("input"));
    const passwords = inputs.filter(input => input.type === "password" && visible(input));
    if (passwords.length !== 1) return null;
    const password = passwords[0];
    const form = password.form;
    function ready() {
      return password.isConnected && password.type === "password" && password.form === form &&
        visible(password) && (!automatic || unobstructed(password)) && !autocomplete(password, "new-password") &&
        !autocomplete(password, "one-time-code") && safeDestination(form);
    }
    if (!ready()) return null;
    const names = inputs.slice(0, inputs.indexOf(password)).filter(input =>
      input.form === form && ["text", "email", "tel"].includes(input.type) &&
      !autocomplete(input, "one-time-code") && visible(input));
    const marked = names.filter(input => autocomplete(input, "username") || input.type === "email");
    const username = marked.length === 1 ? marked[0] : names.length === 1 ? names[0] : null;
    if ((names.length && !username) || (automatic && username && !unobstructed(username))) return null;
    return { password, username, form, ready };
  }

  const lifetime = new AbortController();
  const events = { capture: true, signal: lifetime.signal };
  let icon;

  function hide() {
    icon?.controller.abort();
    icon?.host.remove();
    icon = undefined;
  }

  function show(input) {
    if (document.visibilityState !== "visible" || !(input instanceof HTMLInputElement) ||
        !["text", "email", "tel"].includes(input.type) || document.activeElement !== input) return;
    const fields = find(true);
    if (!fields || fields.username !== input) return;
    if (icon?.input === input && icon.host.isConnected) return;
    hide();
    const host = document.createElement("div");
    const shadow = host.attachShadow({ mode: "closed" });
    const button = document.createElement("button");
    button.type = "button";
    button.title = chrome.i18n.getMessage("openAccounts");
    button.setAttribute("aria-label", button.title);
    button.setAttribute("aria-haspopup", "dialog");
    const image = document.createElement("img");
    image.src = chrome.runtime.getURL("studio.png");
    image.alt = "";
    image.draggable = false;
    image.style.cssText = "width:100%;height:100%;display:block";
    button.append(image);
    shadow.append(button);
    host.style.cssText = "all:initial!important;position:fixed!important;display:block!important;z-index:2147483646!important;";
    button.style.cssText = "display:block;width:100%;height:100%;padding:0;border:0;border-radius:22%;background:#172425;cursor:pointer;";
    const controller = new AbortController();
    const id = crypto.randomUUID();
    icon = { input, host, controller, id };
    const options = { capture: true, signal: controller.signal };

    function place() {
      const rect = input.getBoundingClientRect();
      if (!input.isConnected || !visible(input) || rect.width < 76 || rect.height < 16 ||
          rect.bottom <= 0 || rect.top >= innerHeight || rect.right > innerWidth || rect.right < 24) return hide();
      const size = Math.min(24, Math.floor(rect.height - 4));
      const left = rect.right - size - Math.min(9, Math.floor(rect.height / 5));
      const top = rect.top + (rect.height - size) / 2;
      for (const [name, value] of Object.entries({ width: size, height: size, left, top })) {
        if (host.style.getPropertyValue(name) !== value + "px") host.style.setProperty(name, value + "px", "important");
      }
      return { left, top, size };
    }

    function open(event) {
      if (!event.isTrusted || !chrome.runtime.id || icon?.id !== id || !document.hasFocus() ||
          document.visibilityState !== "visible") return;
      if (globalThis.skopkaForm?.close) {
        globalThis.skopkaForm.close();
        return;
      }
      if (find(true)?.username !== input) return;
      const pos = place();
      if (!pos) return;
      const rect = button.getBoundingClientRect();
      if (Math.abs(rect.x - pos.left) > 1 || Math.abs(rect.y - pos.top) > 1 ||
          Math.abs(rect.width - pos.size) > 1 || Math.abs(rect.height - pos.size) > 1 ||
          document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2) !== host ||
          [host, document.documentElement].some(node => {
            const css = getComputedStyle(node);
            return css.visibility !== "visible" || css.opacity !== "1" || css.filter !== "none" ||
              css.transform !== "none" || css.clipPath !== "none";
          })) return;
      chrome.runtime.sendMessage({ type: "openAccounts", id }).catch(hide);
    }

    button.addEventListener("mousedown", event => event.preventDefault());
    button.addEventListener("click", open);
    document.addEventListener("keydown", event => {
      if (event.key === "Escape" && !globalThis.skopkaForm?.close) hide();
      if (event.target === input && event.altKey && event.key === "ArrowDown" && !globalThis.skopkaForm?.close) {
        event.preventDefault();
        open(event);
      }
    }, options);
    document.addEventListener("pointerdown", event => {
      if (event.target !== host && event.target !== input) hide();
    }, options);
    window.addEventListener("resize", place, options);
    document.addEventListener("scroll", place, options);
    document.addEventListener("visibilitychange", hide, options);
    window.addEventListener("pagehide", hide, options);
    const observer = new ResizeObserver(place);
    observer.observe(input);
    controller.signal.addEventListener("abort", () => observer.disconnect());
    if (place()) document.documentElement.append(host);
  }

  function focus(event) {
    if (!event.isTrusted || !chrome.runtime.id || event.target === icon?.host) return;
    if (event.target instanceof HTMLInputElement && event.target !== icon?.input) hide();
    show(event.target);
  }
  window.addEventListener("focusin", focus, events);
  window.addEventListener("click", focus, events);
  globalThis.skopkaFields = {
    root: document.documentElement, find, visible, unobstructed,
    matches: (id, input) => icon?.id === id && icon.input === input && icon.host.isConnected,
    isIcon: node => node === icon?.host,
    dispose: () => { hide(); lifetime.abort(); }
  };
  show(document.activeElement);
})();
