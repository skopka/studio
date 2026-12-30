# Skopka Studio

**English** · [Русский](README.ru.md)

Skopka Studio is a desktop app for managing secrets, SSH keys and configuration files. Keep entries in a local encrypted vault, match keys against your SSH agent and edit JSON, JSON5, YAML, .env and INI as text or as a tree. Studio is built with C#, .NET 10 and Avalonia.

## Beta 21

[Download Studio 0.1.0-beta.21](https://github.com/skopka/studio/releases/tag/v0.1.0-beta.21) · [Chrome and Edge extension 0.6.1-beta.1](https://github.com/skopka/studio/releases/tag/browser-v0.6.1-beta.1) · [Installation and updates](docs/distribution.md) · [Verify the Windows signature](security/README.md)

[Beta guide](https://studio.skopka.ru/en/docs/) · [Quick start](https://studio.skopka.ru/en/docs/start/) · [Vault and migration](https://studio.skopka.ru/en/docs/vault/) · [SOPS](https://studio.skopka.ru/en/docs/sops/) · [Документация на русском](https://studio.skopka.ru/docs/)

**This is a prerelease.** Start with test data and keep independent backups of important secrets. Leave keys, configuration contents, vault files and screenshots with personal data out of public bug reports.

Install the package for your operating system and architecture or extract the entire portable archive. Portable builds keep data in your user profile. To move your vault to another computer, use encrypted export.

Studio's source code is available under the [MIT license](LICENSE). [Third-party components](licenses/) retain their own licenses. Packages include unmodified builds of [SOPS 3.13.3](https://github.com/getsops/sops/tree/v3.13.3) and [age 1.4.0](https://github.com/FiloSottile/age/tree/v1.4.0).

Press **F1** or click **?** next to Settings to open Help at the keyboard shortcuts. Choose a topic on the left for a short guide. The link at the bottom opens the corresponding documentation. Press **Esc** to close Help.

**Ctrl+F** focuses search in My secrets, Configuration and SSH agent. **Ctrl+L** locks access to secrets. **Ctrl+Shift+L** closes the vault completely. On macOS use ⌘ in place of Ctrl.

If you already have a vault, Studio asks for the master password once at startup. Choose **Cancel** to keep the vault locked. To skip this prompt on future launches, turn off **Settings → General → Prompt to unlock the vault on startup**. Reopening Studio from the system tray does not repeat the startup prompt.

In **Settings → General**, turn on **Minimize to the system tray on close** to hide the window when you click the close button. The tray menu lets you reopen Studio or exit. The idle lock still applies in the tray. By default, closing the window exits Studio.

## Run from source

Install a current .NET 10 SDK. Studio checks the SHA-256 digests of the official builds of SOPS 3.13.3, age 1.4.0, age-keygen and age-plugin-batchpass for your architecture. Place the tools next to the application. On Linux, Studio also checks `/usr/bin` and `/usr/local/bin`. Studio supports local age keys for SOPS files and rejects metadata that refers to external key sources.

```sh
dotnet run --project Skopka.Studio.csproj
```

1. **Open Configuration.** Paste JSON, JSON5, YAML, .env or INI into an untitled tab. To edit a file, choose **Open…** and select a recent file, use the system file picker or search project files. You can inspect the structure, search and view unencrypted values without a key.
2. **Choose a view.** Check **Tree** to see the structure or clear it for source text. Click a name or value in the source or a tree node to open its card on the right. In narrow windows the card overlays the editor. Click a parent name, an array index or `$` in the path above the fields to jump to that node. The tree highlights it. Switching views keeps the card open. The pencil next to the name changes only the last key in the path, including object and array names. Moving array items changes their indexes. You can save or copy plain text.
3. **Enable SOPS** for encryption and choose an age key from the active project. You can import a key from the card. Studio detects existing SOPS files and opens the source read-only. Use **Reveal** for a single value or **Show all values** to preview decrypted values in both views. Locking Studio hides them.
4. **Edit a field.** Click the pencil, edit the name or value and move to another field to apply the change. Esc cancels it. In a group card, Tab and Shift+Tab cycle through editable values, skipping objects and arrays. Enter applies an edit. Shift+Enter inserts a line break. Use the arrow inside the field to choose a type. For JSON, JSON5 or YAML nulls, choose the null type and press Enter. In SOPS this option is available for unencrypted JSON and YAML fields because null remains visible in the file. Typing `null` with the String type stores text. If validation fails when leaving the field, you can continue editing or cancel.

   For SOPS, enter strings without enclosing quotes, use a decimal point for numbers and enter `true` or `false` for booleans. Studio updates the encrypted copy and checks the result with `sops decrypt --extract`. Press **Ctrl+S** (⌘S on macOS) or choose **Save** to write to disk. **Save as…** creates a new file.
5. **Choose which fields to encrypt.** New documents encrypt every field by default. Click a closed padlock and confirm to leave a field unencrypted. Click an open padlock to encrypt it again. Objects and arrays have an arrow to open their children. In an encrypted document, a change updates the source and tree immediately. For a new document, Studio applies the rules on save or copy. Copying in SOPS mode produces encrypted output.

   Changing the rules requires a single age recipient and confirmation to replace the SOPS rule. Studio stops if duplicate names or a partial array selection would affect other values. Editing the source resets the exclusions. Opening an existing file without changing its rules preserves its recipients and settings. Before overwriting a file, Studio checks its contents on disk. Save under another name if another application changed it.
6. **Move nodes.** Drag a node to the top or bottom edge of a row to insert it before or after that row. Drop it in the middle of an object or array to append it. Move fields between objects and array items between arrays. YAML, INI and .env use individual lines or blocks. Studio rejects a move if it cannot preserve the structure and values. Renaming or moving SOPS nodes requires re-encryption with one age key.
7. **Add or delete nodes.** Right-click a tree node or use the icons on its card. **Add node** adds a child to an object or array, or a sibling to a scalar. Choose a string, number, boolean, null, object or array. The .env format supports strings. INI also supports sections. Deleting a branch requires confirmation. You cannot delete the root.
8. **Duplicate a node.** The copy appears immediately after the original. Give an object field a unique name. Array indexes are assigned automatically. Copying without values preserves nested keys, order, array lengths and nulls. Strings become empty, numbers become 0 and booleans become false. In SOPS, copies inherit the original fields' rules. New fields are encrypted by default. The file on disk changes only when you save.
9. **Check the format.** SOPS supports .env, INI, single-document YAML and strict JSON with an object at the root. You can edit JSON5 as text or a tree. Convert it to JSON before encryption.

## Project files

When attaching a file, you can give it a display name for tabs and file lists. This name is stored in the unencrypted project catalog. Keep secrets out of it. In the project file picker, click the pencil next to a row to change settings without opening the file. **Remove from project** detaches it after confirmation and leaves the file on disk.

**Open…** lists up to ten recent files for the current project. **All projects** combines the ten most recent distinct paths across lists. **Open file…** opens the system picker. **Project file…** searches by name, path and project name.

Opening a file does not attach it. Choose **Attach to project…**, select the project and format and optionally select an age key. In file settings, change the project or choose **No project** to detach the file. If an older catalog lists a path under several projects, Studio keeps the first project in catalog order. The file contents stay intact.

Enabling SOPS or opening a file with a saved SOPS setting prompts you to unlock a locked vault. When you delete an age key, Studio lists the associated files. By default, they stay in the project with SOPS mode off. Encrypted contents remain encrypted. You can opt to detach the files and, with additional confirmation, delete them from disk.

The encrypted vault stores the key association. After unlocking, Studio restores it only for keys in the file's project. Unattached files do not remember the selected key. Studio stores the format, SOPS mode, recent file history and project association locally in `projects.json`. Secret exports exclude file history and settings.

## Configuration tabs

Click **+** after the last tab to create a blank tab. Drag tabs to reorder them. Studio restores their order on restart. You can open up to ten tabs. A file opens in an empty tab or a new one. Selecting an open file activates its tab. A dot marks unsaved changes.

The **Main menu / Editor menu** switch sits above the lock and settings buttons. In compact mode, five icons open panels for path search, source commands, viewing and SOPS, saving and copying, and conversion. Click the icon again, click in the editor or press Esc to dismiss the panel.

Use the mouse side buttons or **Alt+←** and **Alt+→** to go back and forward (⌘[ and ⌘] on macOS). Ctrl+S saves the active configuration. Ctrl+Shift+S opens **Save as…**. On macOS use ⌘ instead of Ctrl.

Click the close button or middle-click to close a tab. Ctrl+Shift+T reopens up to five recently closed tabs, one at a time, while space remains. Closing the last tab leaves an empty one.

Under **Settings → Configuration**, choose whether to start with an empty tab or reopen previous files (the default). This setting applies the first time you open each workspace after launch. Each project, No project and All projects has its own tabs, order and active file. Switching workspaces during a session also preserves drafts and closed-tab history.

Local `configuration-tabs*.json` files store saved file paths, positions and encrypted draft IDs. The old shared list becomes the All projects list. On restore, Studio rereads files and skips unavailable paths. On a normal exit or lock with the vault open, Studio saves unsaved configurations inside the encrypted vault, including text, cursor position, selected node and unfinished edits. Drafts reappear after unlocking, even if you start with an empty tab. Secret exports exclude drafts. Saving a file or explicitly closing its tab removes the draft. If the vault is locked, Studio offers to unlock it with the master password. If no vault exists, Studio warns about losing edits. A crash can lose recent changes.

## JSON and JSON5

Clear **Tree** and paste text. Studio detects JSON or JSON5 and builds a tree. Click an error to jump to its line and column. An end-of-line comment belongs to the preceding item. A standalone comment belongs to the next item. Selecting a tree node highlights its value in the text.

Search using paths such as `services.0.name`, `$.services[0].name` or `$["key.with.dots"]`. Indexes start at zero. **Path search** also accepts a literal key such as `stacks/shared/kubernetes/kubeconfig.test.local`. When nested groups have matching names, press Enter or Shift+Enter to cycle through results. Use `$.a.b` to navigate nested fields and `$["a.b"]` for one key containing a dot.

The tree supports up to 100,000 items and 128 levels. Input is limited to 2,000,000 characters. Text stays in window memory when you switch sections or lock the vault.

When line wrapping is on, click the arrow beside a line number to collapse a long value. Searching for hidden text expands it. Folding leaves the source unchanged.

**Copy value** on a field card or group row copies strings without their outer quotes. For an encrypted field, Studio uses the SOPS key and keeps the value hidden on the card.

In source view, open **Text actions** under the SOPS settings.

- **Format** indents JSON, JSON5 and YAML and normalizes spacing around separators in INI and .env. Formatting is the only text action for INI and .env.
- **Compact** removes redundant whitespace from JSON and JSON5 and uses flow style for YAML.
- **Decode Unicode** converts escapes such as `\u0417` to З in JSON, JSON5 and double-quoted YAML strings.

These actions affect the current tab. The disk file changes when you save. Formatting an encrypted SOPS file works on ciphertext and metadata without revealing values. If you only changed the formatting of an open file, you can save without a key. Manual edits still require SOPS validation.

## Link entries

Choose **Link** to select an existing entry or create one. The direction determines how the added entry relates to the open entry. Clear an existing link to remove it. Nesting is limited to one level.

## Version history

The clock on an entry card opens up to ten earlier versions stored in the encrypted vault. Choose the current version or a saved one. The date shows when the entry was saved. The selected version's card lists differences from the current state.

Rolling back or restoring creates a new version. Saving unchanged fields adds no history. Restoring brings back the old fields and preserves current projects and links. Project membership and link changes have no separate version history.

Delete one version or the entire history. Deleting an entry deletes its versions. Exports exclude history by default. If you include it, the encrypted archive contains earlier secret values too. Merging entries with matching IDs preserves local history.

## Base64

Choose **Decode**, **To Base64** or **To Base64URL**. The result updates as you type. **Swap** moves the result to the input and reverses the conversion. Leaving this section or locking Studio clears both fields.

Encoding uses UTF-8. Standard Base64 adds `=` padding where necessary. Base64URL uses `-` and `_` in place of `+` and `/` and omits trailing padding. The decoder accepts both variants, including line breaks and missing padding.

Copying a secret field or configuration value puts the original on the clipboard. If it looks like Base64 and decodes to text, **Copy decoded text** appears at the bottom of the window. It works while the original is still on Studio's clipboard. Detection is approximate. Base64 encoding provides no password protection.

## SSH agent

Studio detects the agent automatically. On Windows it checks the OpenSSH named pipe, also used by Bitwarden Desktop. On Linux it checks `SSH_AUTH_SOCK` and standard Bitwarden sockets, including Snap and Flatpak. You can select OpenSSH or Bitwarden manually. For **Other**, enter the full path to a local Windows pipe or Linux socket, then click **Refresh**.

Search covers every project. A colored strip shows the matching entry's primary project. Studio uses the entry label when available and the agent's comment otherwise. Click a row to see its comment, fingerprint and public key. Copy the public key or save it to a `.pub` file. After unlocking, Studio compares public keys across all projects, ignoring comments. For a match, copy the private key from the open vault or open the full card with tags and notes directly in the agent section.

After confirmation, Studio sends the key over a verified connection to the system OpenSSH agent. A change of recipient cancels the transfer. If Studio cannot verify the agent process, for example when Linux restricts access to `/proc`, only read operations are available. Bitwarden and custom sockets are read-only. Locking Studio leaves loaded keys in the agent.

## Configuration modes and conversion

For a SOPS file, turn on **Show all values** to decrypt values with the selected age key. The setting applies to the tree and source. Switching tabs or keys, leaving the window, sending Studio to the tray or locking it hides the values again.

Click an underlined value in the source. **Copy value** copies the decrypted contents of that field. If Studio detects Base64-encoded text, the same menu offers **Copy decoded text**.

**Edit** selects the original `ENC[…]` fragment for the chosen field. Other values stay visible and read-only. Press Esc to cancel the edit and restore the field preview. Drafts, search and whole-document copying use the source with encrypted fields.

Studio detects an untitled tab's format automatically, or you can select it manually. On the first save, choose a file name. The tab takes that name. Subsequent saves check for external changes before updating the file. Choose **Save as…** to write to another file.

Sidebar search is case-insensitive and works even when the document contains errors. Enter advances to the next match. Shift+Enter returns to the previous one. The clear button clears the search and leaves the document intact. **Path search** switches to an element address such as `services.0.name`.

The current line number is mint green. Hover over the red icon next to a line number to read the error or click it to jump to the problem. Enable wrapping in Configuration settings to fit long lines to the window. The numbers still refer to the original document lines.

For .env, use the variable name. For INI, use a path such as `database.host`. In SOPS, both formats use double-quoted JSON strings for editing. To encrypt .env, use `NAME=value` entries without `export`, the reserved `sops_` prefix or literal multiline values. Use `\n` for a newline.

Choose a target format and click **Convert**. For an existing file, the result opens in a new untitled tab. In an untitled tab, conversion replaces the text after confirmation. The original disk file stays unchanged. Conversion drops comments and formatting.

- JSON5 output uses strict JSON syntax.
- In .env, `db.host` becomes `db__host`.
- In INI, top-level objects become sections. Deeper paths use dots.
- Arrays use indexes. Both flat formats turn values into strings. Converting back does not reconstruct nesting from separators.
- Name collisions, empty collections and unsupported values stop conversion.

With SOPS enabled, conversion requires an age key. An encrypted file must have a single matching recipient. Studio re-encrypts the result without exclusions. JSON5 does not support encryption.

## Projects

Select a project below the logo at startup. Home shows its description and entry and file counts. New entries in My secrets inherit the selected project. SOPS paths and available age keys are filtered by project. Studio passes only the selected vault key to SOPS. SOPS's own external key sources operate independently of this filter.

**No project** shows unassigned secrets and SOPS paths. In **All projects**, you can leave the project field blank. Removing the last assignment moves an entry or file to No project. Entry counts appear after unlocking. You can include No project alone or alongside other projects in a selective export.

Use **Manage projects** to edit names, descriptions, colors, entries and files. An entry can belong to several projects. A file belongs to at most one. Creating a project in the dialog preserves your current screen and selection. Unlock the vault to edit entry assignments. Studio remembers the last project across locks and restarts.

To delete a project, click its trash icon. Choose where to move secrets and SOPS paths or keep **No project**, which receives only items without other assignments. Clearing **Transfer contents** permanently deletes secrets and saved paths exclusive to that project. Shared entries and disk files remain. Confirm by typing the exact case-sensitive project name. If the vault is locked, deleting contents or moving them to another project requires the master password.

## My secrets

Choose the entry type when you create it. The card supports login and password, token or API key, SSH key, age (SOPS) key and secure note. An ordinary note appears when you select an entry after unlocking. You can independently reveal or copy a secure note and each secret field. The vault encrypts all fields.

Studio asks before you leave the editor with unsaved changes. **Yes** continues without saving. **No** keeps the draft open. An idle lock or computer lock immediately blocks access to secrets and discards the entry draft.

### Change an entry type

Open the card and choose **Convert to username and password** to use a token or API key as the password. If the entry has a website URL, it may become available for browser autofill. **Convert to token / API key** requires a password, an empty username and no OTP key. Confirm the change to keep the same entry, including its projects, folders, tags and links. You can restore the previous type from the entry history.

### One-time codes

In a **Username and password** entry, paste the site's Base32 setup key into **OTP key** and save. Studio supports six-digit TOTP with SHA-1 and a 30-second period. The open card shows the code and a countdown ring. Copy the current code using the button next to it or the row's copy menu.

Leave the key blank when editing to keep the existing key. Choose **Remove OTP key** to remove it from the current entry. Earlier keys remain in the encrypted entry history until those versions are deleted. Only the encrypted Studio archive (`.skopka`) includes OTP keys.

### Views and folders

Switch between **Table** and **Tree** to the right of search. Both share the same search and filters. The table shows the folder name below the project. Hover for the full path. In the tree, expand projects and folders to find an entry. Each folder count includes matching entries in its subfolders.

Click the folder with a plus sign in the header to create a folder. Choose a project and parent folder and enter a name. When you add an entry with **+**, Studio uses the folder selected in the tree. Select a folder and use the toolbar or context menu to rename it, move it or create a subfolder. Deleting a branch moves its entries to its parent or the project root.

In the editor, choose a project and folder or leave the entry under **No project**. For a shared entry, use the folder icon on the card to choose a separate location in each project. The encrypted vault stores folder names, hierarchy and entry locations.

The list starts with no selection. Click a row to open its card. The card replaces the list in a narrow window and opens on the right in a wider window. Close it to return to the same search and page. You can search and sort while editing. Switching entries prompts you to discard unsaved changes.

A strip shows the project color. Click **Name**, **Project** or **Type** to sort all matches. Click again to reverse the order. The table footer lets you choose 20, 50 or 100 rows per page. Use a row's copy icon to choose a field. Secret fields on the card use a fixed-length mask. Click the eye to reveal or hide a value.

### Entry shortcuts

Open an entry card or point to a table row. For copying, editing and favorites, the row under the pointer takes precedence over the open card. Copying an empty field leaves the clipboard unchanged. Ctrl+C copies selected text when a field has a selection.

| Shortcut | Action |
| --- | --- |
| Ctrl+C | Copy the password, token or API key |
| Ctrl+Shift+C | Copy the username |
| Ctrl+U | Copy Service / URL |
| Ctrl+E | Edit the entry |
| Ctrl+D | Toggle favorite status. In the editor this changes the checkbox until you save. |
| Ctrl+N | Choose a new entry type |
| Ctrl+G | Open the password generator from the list, card or login editor |
| Ctrl+S | Save the entry |
| Esc | Close the card, with confirmation for unsaved changes |

### Filters and tags

Deleting an entry or changing its type keeps your search and filters. If the entry no longer matches, the card closes. If you delete the last row on the last page, Studio moves back one page.

Turn on **Favorites** next to search. Select multiple types or projects to match any selected item within that filter. Studio combines the filters. Selecting a project or No project in the sidebar disables the local project filter. **Include linked** adds direct links from the selected projects. Linked entries keep their own project names. All projects with no local selection already includes every entry.

Tags apply across projects and live in the encrypted vault. Start typing and choose a suggestion or press Enter. Separate tags with commas, semicolons or line breaks. Search and duplicate removal are case-insensitive. The table shows the first two tags. Hover over **+N** for the others. The tag filter matches at least one selected tag and combines with search, type and favorites.

### Generate passwords, tokens and keys

For a login, choose a password length of 12 to 128 characters and the character groups to include. You can exclude similar-looking characters. In the editor, the generate and reveal icons sit inside the password or token field. **Apply** transfers the result to the editor. The generator in the My secrets header lets you copy a password or start a new login entry with it. Click **Save entry** to store the entry.

The token generator produces 32 random bytes in hexadecimal for your own services. External services issue their own tokens.

Choose a type from **+** or **Create linked entry**. For SSH, select Ed25519, RSA-4096, ECDSA P-256 or **Import from file…**. For age (SOPS), generate an X25519 key or import a single X25519 key. Keys appear in the draft immediately. The entry type is fixed. Click **Save entry** to add it to the vault.

### Import and save keys

When you import a duplicate SSH or age key, Studio offers to open the existing entry. Choose a private key file up to 1 MB. For a protected key, Studio asks for its passphrase, decrypts it and places the key on the card without the original passphrase. The source file stays unchanged. **Copying a private key from the vault gives you a key without a passphrase.**

Age requires `age-keygen`. Passphrase-protected age files also require `age` with `-j` support and `age-plugin-batchpass`. Studio looks next to the application and, on Linux, also in `/usr/local/bin` and `/usr/bin`. For protected age files, Studio passes the password to the child process in `AGE_PASSPHRASE`. SSH.NET handles SSH keys inside Studio. Studio does not write the decrypted key to a temporary file.

The arrow buttons save public and private keys to separate files. Private keys use a new passphrase by default. Studio writes protected SSH keys in OpenSSH format and age keys in the passphrase-encrypted age text format. You can explicitly choose **Save without a password**. Studio creates a new file and refuses to overwrite an existing one. Private keys use mode 0600 on Linux and permissions for the current user on Windows. On import, Studio suggests a name from the file name. Check the project and click **Save entry**.

### Relationships and older vaults

For example, on a GitLab card, choose **Create linked entry** for a new token or **Select existing entries** to link a saved SSH key. Both cards show the link. A child secret can have several parents. Nesting is limited to one level. Older links without a direction remain ordinary links. Deleting an entry removes its links and preserves the other entries. Studio passes only age private keys to SOPS. New age keys created in All projects or No project stay unassigned.

When opening an older vault, Studio converts ordinary entries to tokens and adds age entries. The first successful unlock of SKOPKA01–03 moves projects and paths to `projects.json` and saves the vault as SKOPKA04. This format requires an updated Studio. Open an older vault before resetting it to migrate the projects.

Choose the light or dark theme in Settings at the bottom of the sidebar. Studio remembers your choice between launches.

## Export and import

Vault transfer is always available in Settings. Choosing export or import prompts you to unlock the vault or create one if needed. The chosen operation then opens in a separate window. You can also start a transfer directly from My secrets.

Export includes all entries unless you turn on **Selected projects**. Choose projects by color and name. A second switch includes directly linked entries one level deep. A full export includes unassigned entries. When exporting selected projects, you can include direct links without importing unrelated projects. These additional entries remain accessible from cards and All projects.

### Backups and single entries

For backups choose Skopka Studio (`.skopka`). Export creates a new encrypted file with a separate password of at least 12 characters. It contains entries, links, projects, folders and SOPS paths. The actual SOPS files, local PIN and master password stay out of the archive. Enable history separately if needed.

Use the export icon on a card to transfer a single entry. This excludes linked entries and SOPS paths.

### Exchange formats

Studio supports its own JSON, YAML and CSV layouts plus Bitwarden JSON. They transfer current values and the primary project. Additional projects, links, history, creation and modification dates and SOPS paths are omitted.

**Bitwarden JSON.** Login entries remain logins. Tokens and keys become secure notes with additional fields. Studio reads personal Bitwarden JSON with logins and their first URL, secure notes, SSH keys and Studio fields. Attachments, TOTP and third-party custom fields are omitted. Cards, identities and encrypted Bitwarden JSON are unsupported.

**KeePass (.kdbx).** Set a separate password for a new database. Import supports password authentication without a key file.

- To put the entire database in one project, choose an existing or new project and keep **Keep folder hierarchy** enabled. Groups, including empty ones, become folders. Root entries go to the project root.
- With **Projects from file**, top-level groups become projects, nested groups become folders and root entries remain unassigned.
- On export, projects become top-level groups and folders become nested groups. Shared entries use the primary project. Standard KeePass fields store title, username, password, URL and note. Additional properties use `Studio.*` fields.
- Entries with a note but no password become secure notes. If both are missing but the login or URL is present, Studio imports a login entry with an empty password that you can fill in later. For missing titles, Studio uses KeePass followed by the first eight characters of the ID.
- Studio skips entries with an empty login, URL, password and note. The preview lists each skipped entry's title, source group, ID prefix and reason. Matches by ID and by age key are marked separately. If the file contains any entries with all four fields empty, only merge mode is available.
- On repeated imports in merge mode, Studio compares UUIDs. For changed entries, choose the login, password, URL and note independently. You can also update secure note text. The preview shows Studio and KeePass values side by side. Passwords and secure notes start hidden. The eye reveals only its own column. Switching windows hides them again.
- All update checkboxes start clear. A clear marker means that the KeePass field is empty. An empty KeePass password never erases a local password. Studio keeps one previous version per updated entry.
- The recycle bin, history, attachments and third-party custom fields are excluded.

**dotenv (.env).** Only names and primary values are exported. Characters outside A–Z, a–z, digits and underscores become underscores. Names with no Latin letters or digits use `SECRET_` followed by an ID. Duplicate names block export. Import supports `export`, comments, quotes and multiline strings without executing commands or expanding variables. Empty values and duplicate names are unsupported. Each variable creates a token in the selected project or under No project.

**SOPS.** Choose an age key from the active project. Export creates an encrypted `.sops.json` file of Studio entries. Keep the private key separately for recovery. On import, Studio looks for a matching age key in the selected project. Ordinary SOPS YAML and JSON files encrypted with age become tokens named by path, such as `app.tokens.0`. Use Configuration to edit a file without importing it.

### Archive protection and import preview

By default, Studio puts JSON, YAML, CSV, Bitwarden JSON and .env exports in an AES-256 ZIP with a separate password. Use a long ASCII password for 7-Zip compatibility. ZIP import requires a single encrypted file up to 16 MB. Another program may require extracting it first. Disabling protection requires confirmation. **A plaintext export contains readable passwords and private keys.**

In the import window, choose where entries should go. By default, Studio uses **Projects from file** and matches projects from external formats by name. To combine entries in one project, choose an existing project or name a new one. This destination supports merge only and excludes SOPS paths from Studio archives. Clear **Keep folder hierarchy** to put new entries at the project root. Project names are stored unencrypted.

Studio detects the format by content and previews the destination, new entry and folder counts, versions and matches. Canceling at this stage leaves the vault and project list untouched.

On another device, create or open a vault and select **Import**. Merge keeps local entries with matching UUIDs except for fields selected for update from KeePass. Identical age private keys are merged. Review the changes and confirm separately to restore project, folder and entry links for skipped entries. Studio appends a number to the imported name when distinct projects share a name.

**Replace** removes secrets and folders from every project and restores them from the file. Both modes retain local projects, paths, the master password and PIN.

## Local API

Enable **Settings → Security → Local API**. If Studio has a PIN, confirm with your current PIN. This leaves the vault's lock state unchanged. Studio remembers the API setting and categories and starts the API with the app after a restart. The first interactive request in an allowed category prompts for the master password if the vault is closed. Process approvals reset on exit. Disabling the API revokes all approvals without a PIN prompt.

Separate switches control passwords and tokens, SOPS values, and public and private SSH and age keys. Private key access is off by default and requires confirmation for **every request**. For other categories, choose a duration for the process and project. Allow a single request, 15 minutes, 1, 2, 4 or 8 hours, or the rest of the session. The default is 2 hours. Verify the PID and executable path before approving. Unlock the vault in Studio first if prompted.

[Python example for Windows, Linux and macOS and protocol details for other clients](docs/local-api.md)

### Browser autofill in Chrome and Edge on Windows

Extension **0.6.1-beta.1** includes account search, password generation, a Studio status indicator and a button in the password field to save or update a login. **Requires Skopka Studio 0.1.0-beta.17 or later for Windows.** [Saving and updating passwords](browser/README.md#сохранение-и-обновление).

In a build that includes `browser\extension`, enable **Local API**, **Passwords and tokens** and the **Chrome and Edge extension**. [Load the unpacked extension](browser/README.md). Enter the full HTTPS address in the entry's Service / URL field. Click the Studio toolbar icon and grant site access.

Click the username field to see the Studio icon on the right. Click it to request access or choose an account. In Studio, review the site and entry list, select access until the end of the session and click **Allow**. On subsequent visits, Studio automatically fills the only account or the one marked with a star. One-time access does not enable automatic filling. Locking Studio ends the session.

### PowerShell on Windows

Open PowerShell as the same user, in the same Windows session and at the same privilege level. For the default installation, run

```powershell
Import-Module "$env:LOCALAPPDATA\Programs\Skopka Studio\Skopka.Studio.psm1"
$PID
$password = Get-SkopkaPassword -Project 'Work' -Name 'GitLab'
```

For Portable, point to the module next to the running `Skopka.Studio.exe`. Use PowerShell 7 or Windows PowerShell 5.1 with local module loading and `Add-Type` enabled.

The command returns a `SecureString`. For both fields, use `$credential = Get-SkopkaCredential -Project 'Work' -Name 'GitLab'`. Pass the result to a `-Credential` parameter. Dispose of the password after use with `$password.Dispose()` or `$credential.Password.Dispose()`.

The module also supports these commands.

```powershell
$token = Get-SkopkaToken -Project 'Work' -Name 'GitLab API'
$publicKey = Get-SkopkaPublicKey -Project 'Work' -Name 'SSH'
$privateKey = Get-SkopkaPrivateKey -Project 'Work' -Name 'SSH'
$dbPassword = Get-SkopkaSopsSecret -Project 'Production' -File 'Kubernetes' -Path 'database.password'
```

- A public key is a string. Tokens, private keys and SOPS fields return a `SecureString`. Call `.Dispose()` after use.
- For SOPS, attach the file to a project, enable SOPS and assign an age key from that project. Provide the file label or name and the exact encrypted field path. Alternatively, pass `-FileId` from the file settings in place of `-Project` and `-File`. Each request returns one field. An approval can cover other encrypted fields in files belonging to that project.
- `Get-SkopkaPassword` requires a nonempty password. `Get-SkopkaCredential` also requires a login. Expired entries are unavailable.
- Project and entry names must match in full, ignoring case. The current UI project selection has no effect on a request. For unassigned entries or matches in different folders, copy the ID from the card. Entry commands accept `-Id` instead of `-Project` and `-Name`.
- Check the executable path, PID, project and categories in Studio. One-time approval covers only the current request. Other durations cover all entries and files in the project for the listed categories. For No project, consent covers one entry. Repeated requests do not extend the duration. Unlock a closed vault in Studio. The script never receives the master password or PIN.
- All scripts in the same process can use a reusable approval. The session ends when the process exits, the API is disabled or Studio exits. A new process must request access again. Revocation affects future requests. Scripts retain any copies they already received.

## Vault

Enable **Prompt to unlock on return** under **Settings → Security**. If the vault was open when you locked your computer or the idle timer expired, Studio prompts for the PIN or master password when you return. Cancel to leave it locked. Manual locks do not trigger this prompt. The option is off by default.

Set the idle lock to 5, 15 or 30 minutes, 1 hour or 4 hours, or disable it. Local API requests do not count as activity in Studio.

Studio clears copied data after 30 seconds or on lock if it still owns the clipboard entry. Third-party clipboard managers may retain copies.

If the vault changes on disk during a session, Studio stops the save. Before reopening, you can export a snapshot of the open session from Settings. If saving drafts fails, unlock the vault in the same process and save your changes before exiting.

### PIN and quick unlock

In **Settings → Security**, enable the application PIN. Enter 4 to 8 digits and repeat them in the next step. To unlock, enter the full PIN and press Enter or click **Unlock**. Studio checks the PIN only when you submit it. Every incorrect submission of 4 to 8 digits counts as one attempt. Studio no longer stores the PIN length. Existing PINs still work.

After saving your PIN, you can enable Windows Hello if it is available for your user account. Enrollment and each Hello sign-in require confirmation in the system dialog. If you cancel, you can enter your Studio PIN. Use the same settings control to disable Hello. The user profile file `studio-pin.bin` contains a salt and PIN verification hash. New PIN records on Windows use DPAPI for the current user.

In secret settings, enter your master password to enable PIN unlock. The vault starts closed. With PIN unlock enabled, a quick lock keeps the open session in memory. With it disabled, a quick lock closes the vault. A full lock or five incorrect attempts ends access to secrets. Locking the Windows desktop triggers a quick lock. On Linux, Studio monitors session locks through systemd-logind.

### Data on disk

The vault file is `Skopka/Studio/vault.bin` under the current user's system LocalApplicationData directory. A single vault encrypts all entries, age keys and UUID-based project memberships. The adjacent `projects.json` stores project names, descriptions, colors, paths, recent file history, file formats and the selected project **without encryption**. Resetting the vault preserves this file.

The vault format specifies PBKDF2-HMAC-SHA256 with 600,000 iterations and a random 16-byte salt, and AES-256-GCM with a fresh 12-byte nonce per write and a 16-byte tag. The session remains open until Studio locks or exits. To recover both secrets and project structure, keep both files and your master password.

When invoking SOPS, Studio passes imported keys through the child process environment and new values through standard input. Keys and revealed values are in application memory during use. You remain responsible for the original key files. Key names containing `[` and multi-document YAML files are currently unsupported.

### Quick lock on Windows

Studio creates a temporary unnamed RSA key through Microsoft Platform Crypto Provider. To test the TPM, it encrypts and decrypts 32 random bytes with RSA-OAEP/SHA-256. Run the check separately with `dotnet run --project tests/Skopka.Smoke.csproj -- --windows-tpm`. If the TPM is unavailable, quick lock uses CryptProtectMemory.

### Quick lock on Linux

If the current user has access to a TPM 2.0 through `/dev/tpmrm0`, Studio creates a temporary RSA-2048 key inside the TPM and encrypts the vault key with RSA-OAEP/SHA-256. Studio verifies the PIN. After a successful check, decryption takes place inside the TPM. A full lock releases TPM objects. If the TPM or its adapter is unavailable, Studio uses the Linux process keyring and warns you during credential setup.

On Ubuntu, building with the TPM adapter requires GCC and `libtss2-dev`. Build on Linux for the target architecture or set `TpmCompiler` to a cross-compiler and install the target TPM2-TSS libraries. The adapter `libskopka-tpm2.so` ships alongside Studio. Hardware mode requires the ESAPI libraries, TCTI loader and TCTI device transport. Building with `-p:BuildLinuxTpm=false` uses the kernel keyring.

## Tests

Add `sops`, `age-keygen` and `ssh-keygen` to PATH. On Windows, place `age-keygen.exe` next to the test application. Run the smoke tests from the project root.

```sh
dotnet run --project tests/Skopka.Smoke.csproj
```

The test creates a disposable key and file, reopens the vault, checks that a wrong password is rejected, edits a string and a number, decrypts the result in a separate SOPS process and verifies how Studio handles external edits.

## macOS (experimental)

On macOS 14 or later, install the .NET 10 SDK and Xcode Command Line Tools. Run `bash scripts/macos.sh` from the project root. The script detects the architecture, verifies the downloaded SOPS 3.13.3 and age 1.4.0 tools, runs tests with a temporary vault for native builds and creates a self-contained application and disk image in `bin/Skopka-Studio-osx-arm64.dmg` or `bin/Skopka-Studio-osx-x64.dmg`. The PKG and application ZIP go to `bin/dist/<version>/`.

To build both architectures, choose **GitHub Actions → macOS packages → Run workflow → both**. Both x64 and ARM64 packages are built on Intel. The [macOS ARM64 native tests](.github/workflows/macos-arm64-tests.yml) check the Apple Silicon ZIP from `main` separately. Packaging can finish even if an ARM64 runner is unavailable. [Repeat the native check](docs/distribution.md#проверка-на-apple-silicon). Building only the C# code on Windows omits the native `libstudio-mac.dylib` library.

A temporary Apple Security key protects the open vault key. Quick lock requests the Secure Enclave and falls back to a software key if unavailable. Studio checks for hardware protection during PIN or master password setup. Enable Touch ID after setting a PIN. The first unlock and the first unlock after a full lock require the master password. SSH agent support uses `SSH_AUTH_SOCK` or the Bitwarden socket. Unknown agents are read-only.

The application uses an ad hoc signature without Developer ID or notarization. Before distributing it, test temporary vault creation, Touch ID enrollment and cancellation, screen lock, sleep, user switching, full lock and restart on a physical Mac. The `com.apple.screenIsLocked` notification depends on the macOS version. Until you verify it, lock Studio manually before leaving your device.

## Update checks

Studio checks GitHub Releases in the background at startup. Stable builds check the latest stable release. Beta builds examine up to 30 recent releases, including betas. The startup check stays silent if there is no update or GitHub is unavailable.

The same dialog appears at startup and through **Settings → About → Check for updates**. You can check without saving files. Before installing, Studio saves configuration drafts and cursor positions in the encrypted vault. For new changes, Studio prompts you to unlock if needed. If saving drafts fails, installation stops. Finish editing any secret entry separately.

In an installed build, click **Install**. Studio downloads the package to a temporary directory and compares its SHA-256 digest with GitHub's data. On Windows it also checks the installer signature against the [Skopka certificate](security/README.md). Studio closes after the installer starts. Canceling the download or encountering an error leaves Studio open. If a package with a checksum is unavailable for your platform, Studio offers a link to the release.

In Portable, click **Open on GitHub**, download the new archive and extract it to a separate folder. In either build, **Later** defers the update until the next launch.

[Build and distribution guide](docs/distribution.md)
