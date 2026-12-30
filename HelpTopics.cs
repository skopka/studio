using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private sealed record HelpTopic(string Name, string Icon, Uri Guide, string? Summary = null,
        params (string Title, string Body)[] Sections);

    private StackPanel HelpSummary(HelpTopic topic)
    {
        var content = new StackPanel { Spacing = 10 };
        var summary = Label(topic.Summary!, 16);
        summary.LineHeight = 24;
        var intro = new Border { Child = summary, Padding = new Thickness(16, 13), CornerRadius = new CornerRadius(10) };
        Paint(intro, Border.BackgroundProperty, "RecordFill");
        content.Children.Add(intro);
        foreach (var (title, body) in topic.Sections)
        {
            var heading = Label(title, 17);
            heading.FontWeight = FontWeight.SemiBold;
            heading.Margin = new Thickness(0, 10, 0, 0);
            Paint(heading, TextBlock.ForegroundProperty, "AccentInk");
            var text = Label(body);
            text.LineHeight = 22;
            content.Children.Add(heading);
            content.Children.Add(text);
        }
        return content;
    }

    private static HelpTopic[] HelpTopics()
    {
        static string T(string ru, string en) => Ui.English ? en : ru;
        var docs = new Uri(Ui.English ? "https://studio.skopka.ru/en/docs/" : "https://studio.skopka.ru/docs/");
        const string repo = "https://github.com/skopka/studio/blob/main/";
        const string keyboard = "M1 4H23V20H1Z M3 6V18H21V6Z M5 8H8V10H5Z M10 8H14V10H10Z M16 8H19V10H16Z M5 12H8V14H5Z M10 12H14V14H10Z M16 12H19V14H16Z M7 15H17V17H7Z";
        const string folder = "M2 4H10L12 6H22V20H2Z M4 6V18H20V8H11L9 6Z";
        const string api = "M7 5L0 12L7 19L9 17L4 12L9 7Z M17 5L24 12L17 19L15 17L20 12L15 7Z M13 3H15L11 21H9Z";
        const string key = "M8 3A7 7 0 1 0 13 15L16 18V21H19V23H23V18L15 10A7 7 0 0 0 8 3Z M6 6A2.5 2.5 0 1 1 6 11A2.5 2.5 0 1 1 6 6Z";
#if WINDOWS
        const string browser = "M1 3H23V21H1Z M3 5V8H21V5Z M3 10V19H21V10Z";
#endif
        return
        [
            new(Ui.Text("Горячие клавиши"), keyboard, docs),
            new(Ui.Text("Главная"), HomeIcon, new(docs, "start/"),
                T("Здесь видны выбранный проект и инструменты Studio. Можно начать с файла или открыть хранилище.",
                  "Home shows the current project and the tools available in Studio. Start with a file or open your vault."),
                (T("Открыть файл", "Open a file"),
                 T("Перейдите в «Конфигурацию» и откройте файл или вставьте текст. Для обычного редактирования контейнер не нужен.",
                   "Open Configuration and choose a file or paste text. You can edit plain text without opening a vault.")),
                (T("Создать хранилище", "Create a vault"),
                 T("В «Моих секретах» создайте контейнер и задайте мастер-пароль. Сохраните его отдельно. Studio не сможет восстановить забытый пароль.",
                   "Open My secrets, create a vault and choose a master password. Keep a separate copy of the password. Studio cannot recover it."))),
            new(Ui.Text("Проекты"), folder, new(docs, "secrets/"),
                T("Проект объединяет записи, папки и файлы конфигурации. Меню над разделами переключает рабочее пространство.",
                  "A project groups entries, folders and configuration files. Switch workspaces from the menu above the sidebar."),
                (T("Выбрать проект", "Choose a project"),
                 T("Выберите «Все проекты» для общего поиска или «Без проекта» для записей без привязок. В отдельном проекте видны его записи и файлы.",
                   "Choose All projects to search across projects or No project to find unassigned entries. Select a project to see its entries and files.")),
                (T("Использовать общую запись", "Share an entry across projects"),
                 T("В карточке отметьте несколько проектов и выберите папку для каждого. Изменения одной записи будут видны во всех этих проектах.",
                   "Assign multiple projects on the entry card and choose a folder for each. Editing the entry updates it in every assigned project."))),
            new(Ui.Text("Конфигурация"), JsonIcon, new(docs, "configuration/"),
                T("Открывайте JSON, JSON5, YAML, .env и INI в отдельных вкладках. Переключайтесь между деревом и исходным текстом.",
                  "Open JSON, JSON5, YAML, .env and INI files in separate tabs. Switch between the tree and the source text."),
                (T("Изменить значение", "Edit a value"),
                 T("Найдите поле в дереве и откройте его для правки. Enter применяет изменение, Esc отменяет его. Сохраните файл после проверки.",
                   "Find the field in the tree and open it for editing. Press Enter to apply the change or Esc to cancel. Review and save the file.")),
                (T("Просмотреть SOPS", "Preview SOPS values"),
                 T("Выберите ключ age и включите «Показать все значения». Нажмите на подчёркнутое значение в исходном тексте, чтобы скопировать его или декодировать Base64. «Редактировать» открывает зашифрованный фрагмент только этого поля. Esc отменяет правку.",
                   "Choose an age key and turn on Show all values. Click an underlined value in the source to copy it or decode Base64. Edit shows the encrypted text for that field only. Press Esc to cancel."))),
            new(Ui.Text("Мои секреты"), SecretsIcon, new(docs, "secrets/"),
                T("Храните пароли, токены, API-ключи и другие записи в локальном зашифрованном контейнере.",
                  "Keep passwords, tokens, API keys and other entries in a local encrypted vault."),
                (T("Добавить запись", "Add an entry"),
                 T("Выберите тип секрета, задайте название и заполните поля. Для подстановки в браузере укажите полный HTTPS-адрес в поле «Сервис / URL».",
                   "Choose an entry type, give it a name and fill in the fields. For browser autofill, enter the full HTTPS address in Service / URL.")),
                (T("Изменить тип записи", "Change an entry type"),
                 T("Откройте карточку и нажмите «Преобразовать». Токен или API-ключ станет паролем. Для обратного преобразования нужен пароль без логина и ключа OTP. Предыдущий тип можно восстановить из истории.",
                   "Open the entry and choose Convert. A token or API key becomes the password. To convert a password to a token, leave the username and OTP key empty. Restore a previous type from the entry history.")),
                (T("Одноразовый код", "One-time code"),
                 T("В записи «Логин и пароль» вставьте ключ Base32 в поле «Ключ OTP». После сохранения рядом с кодом появится круговой таймер. Нажмите значок копирования справа от кода.",
                   "In a Username and password entry, paste the Base32 secret into OTP key. Save the entry to see the code and countdown ring. Use the copy button next to the code.")),
                (T("Быстро скопировать", "Copy from the list"),
                 T("Наведите указатель на строку или откройте карточку. Сочетания для копирования пароля, логина и адреса перечислены в разделе «Горячие клавиши».",
                   "Point to a row or open the entry card. See Keyboard shortcuts for the commands to copy a password, login or URL."))),
            new(Ui.Text("SSH-агент"), AgentIcon, new(docs, "ssh/"),
                T("Сравните ключи работающего SSH-агента с ключами в хранилище по их публичной части.",
                  "Match keys in the running SSH agent to vault entries using their public keys."),
                (T("Проверить ключ", "Inspect a key"),
                 T("Обновите список и нажмите на строку, чтобы увидеть комментарий и отпечаток. Разблокируйте контейнер для поиска совпадений во всех проектах.",
                   "Refresh the list and click a row to see the comment and fingerprint. Unlock the vault to find matches across all projects.")),
                (T("Передать ключ", "Load a key"),
                 T("Проверьте получателя перед подтверждением. Блокировка Studio не выгружает ключи из агента. Для Bitwarden и произвольного сокета доступно только чтение.",
                   "Check the destination before confirming. Locking Studio leaves keys loaded in the agent. Bitwarden and custom sockets support read-only access."))),
            new("Base64", Base64Icon, new(docs, "base64/"),
                T("Преобразуйте текст UTF-8 в Base64 или Base64URL и обратно. Любой, у кого есть строка, может её декодировать.",
                  "Convert UTF-8 text to Base64 or Base64URL and back. Anyone with the encoded string can decode it."),
                (T("Преобразовать текст", "Convert text"),
                 T("Выберите направление и вставьте исходный текст. Результат обновится сразу. Кнопка «Поменять местами» меняет направление и переносит результат в исходное поле.",
                   "Choose a direction and paste the input. The result updates as you type. Swap moves the result to the input and reverses the direction.")),
                (T("Скопировать результат", "Copy the result"),
                 T("Скопируйте нужный текст до выхода из раздела. При переходе в другой раздел или блокировке Studio оба поля очищаются.",
                   "Copy the result before you leave. Switching sections or locking Studio clears both fields."))),
            new("SOPS", key, new(docs, "sops/"),
                T("SOPS шифрует значения в файле конфигурации. Имена полей остаются видимыми.",
                  "SOPS encrypts configuration values. Field names remain visible."),
                (T("Выбрать ключ", "Choose a key"),
                 T("Создайте или импортируйте ключ age в «Моих секретах». В «Конфигурации» выберите тот же проект, включите SOPS и укажите ключ.",
                   "Create or import an age key in My secrets. In Configuration, choose the same project, enable SOPS and select the key.")),
                (T("Проверить перед сохранением", "Review before saving"),
                 T("Закрытый замок отмечает зашифрованное поле. Открытый замок означает, что значение останется читаемым в файле. Сохраните резервную копию приватного ключа отдельно.",
                   "A closed padlock marks an encrypted field. An open padlock means the value will remain readable in the file. Keep a separate backup of your private key."))),
            new(Ui.Text("Перенос хранилища"), ExportIcon, new(docs, "vault/"),
                T("В настройках откройте «Перенос хранилища», чтобы сделать резервную копию или перенести записи на другое устройство.",
                  "Open Vault transfer in Settings to make a backup or move entries to another device."),
                (T("Экспорт", "Export"),
                 T("Для резервной копии выберите формат .skopka и задайте отдельный пароль. При необходимости включите историю изменений. Файлы конфигурации сохраните отдельно.",
                   "For a backup, choose .skopka and set a separate password. Include version history if needed. Back up your configuration files separately.")),
                (T("Импорт", "Import"),
                 T("Проверьте проекты и совпадения в предпросмотре. Выберите дополнение, чтобы сохранить местные записи. Замена удалит текущие секреты и папки во всех проектах.",
                   "Review projects and matches in the preview. Merge to keep local entries. Replacing the vault removes current secrets and folders from every project."))),
            new(Ui.Text("Безопасность"), LockIcon, new(docs, "vault/"),
                T("Мастер-пароль открывает контейнер. В настройках можно включить быстрый вход и выбрать время автоблокировки.",
                  "Your master password opens the vault. In Settings, configure quick unlock and choose an idle timeout."),
                (T("Заблокировать Studio", "Lock Studio"),
                 T("Используйте кнопки с замками внизу боковой панели. Полная блокировка закрывает контейнер до следующего ввода мастер-пароля.",
                   "Use the lock buttons at the bottom of the sidebar. A full lock closes the vault until you enter the master password again.")),
                (T("Очистить буфер обмена", "Clipboard clearing"),
                 T("Studio очищает скопированное значение через 30 секунд или при блокировке, если оно ещё в буфере обмена. Другие менеджеры буфера могут хранить свои копии.",
                   "Studio clears its clipboard entry after 30 seconds or when it locks, provided it still owns the entry. Clipboard managers may keep their own copies."))),
            new(Ui.Text("Настройки"), SettingsIcon, new(docs, "faq/"),
                T("Нажмите шестерёнку внизу боковой панели, чтобы изменить язык, тему и поведение Studio.",
                  "Click the gear at the bottom of the sidebar to change the language, theme and behavior of Studio."),
                (T("Разблокировка при запуске", "Unlock on startup"),
                 T("По умолчанию Studio предлагает открыть хранилище при запуске. Нажмите «Отмена», чтобы оставить его заблокированным. Отключить запрос можно в общих настройках.",
                   "By default, Studio prompts you to unlock your vault on startup. Choose Cancel to keep it locked. You can turn off the prompt in General settings.")),
                (T("Оставить Studio в трее", "Keep Studio in the tray"),
                 T("В общих настройках включите сворачивание в трей при закрытии. Меню значка позволяет открыть окно или выйти. Автоблокировка продолжает работать.",
                   "In General, enable minimizing to the tray on close. Use the tray menu to reopen the window or exit. The idle lock still applies.")),
                (T("Настроить редактор", "Configure the editor"),
                 T("Выберите, открывать ли пустую вкладку или ранее открытые файлы при запуске. Для длинных строк можно включить перенос.",
                   "Choose whether to start with an empty tab or reopen previous files. Turn on line wrapping to read long lines."))),
            new(Ui.Text("Локальный API"), api, new(repo + T("docs/local-api.md", "README.md#local-api")),
                T("Локальные приложения могут запрашивать отдельные значения из Studio. Включите API в настройках безопасности и выберите нужные категории.",
                  "Local applications can request individual values from Studio. Enable the API in Security settings and choose the categories they need."),
                (T("Разрешить запрос", "Approve a request"),
                 T("Проверьте приложение, проект и запрошенное поле. Для разовой операции оставьте срок «Один раз». Откажитесь, если вы не запускали эту операцию.",
                   "Check the application, project and requested field. Keep the one-time option for a single operation. Decline requests you did not initiate.")),
                (T("Завершить доступ", "End access"),
                 T("Заблокируйте контейнер или отключите API. Программы, которым уже переданы значения, могут сохранять их у себя.",
                   "Lock the vault or disable the API. Applications may retain values they have already received."))),
#if WINDOWS
            new(T("Браузер", "Browser"), browser, new(repo + T("browser/README.md", "README.md#browser-autofill-in-chrome-and-edge-on-windows")),
                T("Расширение Studio заполняет формы входа в Chrome и Edge на разрешённых HTTPS-сайтах.",
                  "The Studio extension fills sign-in forms in Chrome and Edge on approved HTTPS sites."),
                (T("Подключить расширение", "Connect the extension"),
                 T("Включите локальный API, «Пароли и токены» и расширение в настройках безопасности. Загрузите папку расширения в браузере и разрешите доступ к сайту.",
                   "Enable the local API, Passwords and tokens and the extension in Security settings. Load the unpacked extension in the browser and allow access to the site.")),
                (T("Заполнить или сохранить", "Fill or save"),
                 T("Нажмите значок в поле логина для выбора аккаунта. В поле нового пароля можно создать пароль. Для сохранения нажмите значок в заполненном поле до отправки формы и подтвердите запись в Studio.",
                   "Click the username field icon to choose an account. Generate a password in an empty new-password field. To save, click the filled password field icon before submitting and confirm in Studio."))),
#endif
        ];
    }
}
