const allSites = { origins: ["https://*/*"] };
const toggle = document.querySelector("input");
document.documentElement.lang = chrome.i18n.getUILanguage();
document.querySelector("span").textContent = chrome.i18n.getMessage("allSites");
document.querySelector("#all-sites-help").textContent = chrome.i18n.getMessage("allSitesHelp");
const manifest = chrome.runtime.getManifest();
document.querySelector("footer strong").textContent = `Skopka Studio Browser ${manifest.version_name || manifest.version}`;
document.querySelector("#compatibility").textContent = chrome.i18n.getMessage("description");

async function refresh() {
  toggle.checked = await chrome.permissions.contains(allSites);
  toggle.disabled = false;
}
toggle.addEventListener("change", async () => {
  toggle.disabled = true;
  try {
    if (toggle.checked) await chrome.permissions.request(allSites);
    else await chrome.permissions.remove(allSites);
  } finally { await refresh(); }
});
void refresh();
