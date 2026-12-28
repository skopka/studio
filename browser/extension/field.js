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

  // Only explicitly marked new-password inputs are eligible for generation.
  // Never include a current-password field when a site asks to change a password.
  function passwordFields(anchor) {
    const inputs = Array.from(document.querySelectorAll("input")).filter(visible);
    const passwords = inputs.filter(input => input.type === "password");
    const fresh = passwords.filter(input => autocomplete(input, "new-password"));
    if (!fresh.length) {
      const login = find(true);
      if (!login || (anchor && anchor !== login.password)) return null;
      return { ...login, targets: [login.password], registration: false };
    }
    const form = fresh[0].form;
    if (fresh.length > 2 || (anchor && !fresh.includes(anchor)) || !safeDestination(form) ||
        passwords.some(input => input.form !== form || autocomplete(input, "one-time-code") ||
          autocomplete(input, "new-password") === autocomplete(input, "current-password")) ||
        passwords.length > fresh.length + 1 || !fresh.every(unobstructed)) return null;
    const names = inputs.filter(input => input.form === form && ["text", "email", "tel"].includes(input.type) &&
      !autocomplete(input, "one-time-code"));
    const marked = names.filter(input => autocomplete(input, "username") || input.type === "email");
    const username = marked.length === 1 ? marked[0] : names.length === 1 ? names[0] : null;
    if (username && !unobstructed(username)) return null;
    return { password: anchor || fresh[0], targets: fresh, username, form, registration: true };
  }

  function generate(length) {
    const sets = ["ABCDEFGHJKLMNPQRSTUVWXYZ", "abcdefghijkmnopqrstuvwxyz", "23456789", "!@#$%&*+-_?"];
    const all = sets.join("");
    const bytes = new Uint8Array(128);
    let offset = bytes.length;
    function index(limit) {
      let n;
      do {
        if (offset === bytes.length) { crypto.getRandomValues(bytes); offset = 0; }
        n = bytes[offset++];
      } while (n >= 256 - 256 % limit);
      return n % limit;
    }
    const chars = sets.map(set => set[index(set.length)]);
    while (chars.length < length) chars.push(all[index(all.length)]);
    for (let i = chars.length - 1; i > 0; i--) {
      const j = index(i + 1);
      [chars[i], chars[j]] = [chars[j], chars[i]];
    }
    bytes.fill(0);
    return chars.join("");
  }

  function passwordAction(id, requestId, choice) {
    const state = globalThis.skopkaForm;
    const anchor = id ? icon?.input : null;
    if (id && (!anchor || icon.id !== id || !icon.host.isConnected)) return "changed";
    const found = passwordFields(anchor);
    if (!found) return "form";
    const { password, username, form, registration, targets } = found;
    const empty = targets.every(input => !input.value);
    if (empty && !registration) return "form";
    const key = empty ? "offerGenerate" : "offerSave";
    if (!choice) {
      state?.close?.();
      globalThis.skopkaForm = { requestId, key, password: new WeakRef(password),
        targets: targets.map(input => new WeakRef(input)), login: username && new WeakRef(username),
        form: form && new WeakRef(form) };
      return key;
    }
    if (state?.requestId !== requestId || state.key !== key || state.password.deref() !== password ||
        (state.login && state.login.deref()) !== username || (state.form && state.form.deref()) !== form ||
        state.targets.length !== targets.length || targets.some((input, i) => state.targets[i].deref() !== input))
      return "changed";
    delete globalThis.skopkaForm;
    if (!empty) {
      if (targets.some(input => input.value !== password.value)) return "mismatch";
      const login = username?.value ?? "";
      if (login.length > 256 || password.value.length > 768 ||
          /[\x00-\x1f\x7f-\x9f]/.test(login + password.value)) return "invalidEntry";
      return { login, password: password.value };
    }
    const length = choice.length;
    if (![16, 20, 24, 32].includes(length) ||
        targets.some(input => input.maxLength >= 0 && input.maxLength < length || input.minLength > length))
      return "lengthError";
    const value = generate(length);
    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set;
    for (const input of targets) {
      const current = passwordFields(password);
      if (!current || current.form !== form || !current.registration || input.value ||
          current.targets.length !== targets.length || targets.some((item, i) => item !== current.targets[i]))
        return "changed";
      setter.call(input, value);
      input.dispatchEvent(new Event("input", { bubbles: true }));
      input.dispatchEvent(new Event("change", { bubbles: true }));
    }
    return targets.every(input => input.isConnected && input.value === value) ? "generated" : "changed";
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
        !["text", "email", "tel", "password"].includes(input.type) || document.activeElement !== input) return;
    const tools = input.type === "password";
    const fields = tools ? passwordFields(input) : find(true);
    if (!fields || (!tools && fields.username !== input)) return;
    if (icon?.input === input && icon.host.isConnected) return;
    hide();
    const host = document.createElement("div");
    const shadow = host.attachShadow({ mode: "closed" });
    const button = document.createElement("button");
    button.type = "button";
    button.title = chrome.i18n.getMessage(!tools ? "openAccounts" : fields.registration ? "passwordTools" : "saveLogin");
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
      if (tools ? !passwordFields(input) : find(true)?.username !== input) return;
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
      const passwordTools = tools && (fields.registration || !!input.value);
      chrome.runtime.sendMessage({ type: passwordTools ? "passwordTools" : "openAccounts", id }).catch(hide);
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
    root: document.documentElement, find, visible, unobstructed, passwordAction,
    matches: (id, input) => icon?.id === id && icon.input === input && icon.host.isConnected,
    isIcon: node => node === icon?.host,
    dispose: () => { hide(); lifetime.abort(); }
  };
  show(document.activeElement);
})();
