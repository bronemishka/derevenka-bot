using System.Net;
using System.Text.RegularExpressions;
using System.Text;
using DerevenkaBot.Core.Domain;

namespace DerevenkaBot.Core.Application;

public static class Texts
{
    public const string ChatDisabled = "💬 Чат сейчас недоступен. Попробуй позже.";
    public const string ChatScreenshotUnavailable = "Не удалось прочитать изображение. Пришли скриншот как фото или файл PNG, JPEG или WebP. Если файл большой, вырежи нужную область.";
    public const string ChatSingleScreenshot = "Для разбора одного снимка ответь на него командой /chat с вопросом или пришли его отдельно.";
    public const string ChatFailure = "Не получилось ответить. Попробуй ещё раз: /chat и твой вопрос.";
    public const string ChatSearchUnavailable = "Сервис отклонил веб-поиск. Владелец бота может проверить доступ модели к поиску или отключить Chat.WebSearchEnabled.";
    public const string ChatInterrupted = "Не удалось закончить ответ. Отправь вопрос ещё раз через /chat.";
    public const string DrawingUnavailable = "Этот черновик или ответ уже недоступен. Выбери сообщение из своего текущего диалога.";
    public const string DrawingFailure = "Не получилось подготовить описание. Попробуй ещё раз под исходным сообщением.";
    internal static string DrawingInstructions(bool revision) => (revision
        ? "Обнови описание изображения по последней правке пользователя. Сохрани остальные детали."
        : "Подготовь самостоятельное описание одной иллюстрации для /imagine по вопросу пользователя и выбранному ответу. " +
          "Сохрани конкретные пожелания к сюжету, стилю, композиции и формату.") +
        " Верни только готовое описание на языке пользователя, до 600 символов, без команды, ссылок, Markdown и пояснений.";
    public static string DrawingDraft(string description) => "🎨 <b>Черновик /imagine</b>\n\n" + Escape(description) +
        "\n\nНажми «Нарисовать» или ответь на этот черновик командой /imagine. Чтобы поменять детали, нажми «Внести правку».";
    public static string Escape(string? text) => WebUtility.HtmlEncode(text ?? "");
    public static string Plain(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", ""));
    public static string Toast(string html)
    {
        var plain = Plain(html);
        if (plain.Length <= 180) return plain;
        var output = new StringBuilder();
        foreach (var rune in plain.EnumerateRunes())
        {
            if (output.Length + rune.Utf16SequenceLength > 177) break;
            output.Append(rune.ToString());
        }
        return output + "…";
    }
    public const string Generating = "🎨 <b>Создаю картинку…</b>\nПришлю сюда, когда будет готово.";
    public const string Queued = "⏳ <b>Картинка в очереди</b>\nПришлю результат в этот чат.";
    public const string Duplicate = "Этот запрос уже принят. Подожди, пожалуйста.";
    public const string Denied = "👋 <b>Деревенька</b>\n🎅 В «Тайного Санту» можно играть по приглашению.\n\nДля чата с ИИ и картинок нажми «Запросить доступ» или отправь /request_access в личке. Свой ID можно узнать через /ai_id.";
    public const string MissingImage = "🖼 <b>Какую картинку меняем?</b>\nДобавь фото к /imagine или ответь этой командой на картинку.";
    public const string MissingPrompt = "💭 <b>Что нарисовать или изменить?</b>\nДобавь описание после /imagine.";
    public const string Reset = "🆕 <b>Можно начать заново</b>\nИстория разговора очищена. Для новой картинки напиши /imagine с описанием. Чтобы изменить старую, ответь на неё этой командой.";
    public const string Busy = "⏳ <b>Предыдущая картинка ещё готовится</b>\nДождись результата, чтобы изменить его. Для отдельной картинки используй /imagine с новым описанием.";
    public const string QueueFull = "🚦 <b>Очередь заполнена</b>\nПопробуй отправить запрос немного позже.";
    public const string Unavailable = "🕰 <b>Картинка недоступна</b>\nВозможно, срок хранения истёк или она находится в другом чате. Пришли исходник заново.";
    public const string InvalidFile = "📎 <b>Не получилось прочитать вложение</b>\nПришли фото или файл PNG, JPEG или WebP. В альбоме каждый файл должен быть изображением.";
    public const string IncompleteAlbum = "Получил только один снимок из альбома. Отправь фото вместе ещё раз с /imagine в подписи. Если это произошло в группе, можно прислать альбом в личку.";
    public const string LateAlbum = "Этот снимок пришёл после обработки альбома. Чтобы использовать все фото вместе, отправь альбом ещё раз с /imagine в подписи.";
    public const string ImagineInstead = "Для картинок теперь одна команда — <code>/imagine</code>. Напиши, например, <code>/imagine добавь снег</code> в подписи к фото или в ответ на него.";
    public static string TooManyImages(int max) => $"В одном запросе можно использовать до {max} изображений. Отправь выбранные вместе с /imagine. Чтобы собрать их по одному заново, сначала отправь /cancel.";
    public const string Failure = "😕 <b>Не получилось создать картинку</b>\nСервису не удалось выполнить запрос. Статистика доступна через /usage.";
    public static string ImageBlocked(string? code, bool alternative)
    {
        var reason = alternative ? "Сервис отклонил и новый сюжет." : code switch
        {
            ImageModeration.InputBlocked => "Сервис отклонил описание или вложение при проверке.",
            ImageModeration.OutputBlocked => "Сервис отклонил уже созданное изображение при проверке.",
            _ => "Сервис отклонил изображение по правилам модерации."
        };
        return reason + "\nМожно прислать другой сюжет через /imagine или приложить другое фото.";
    }
    public static string AlternativeQueued(string prompt) =>
        "Первый вариант отклонён модерацией. Нарисую отдельную иллюстрацию с нуля.\n\n" + Escape(prompt);
    public const string Unknown = "📡 <b>Сервис не вернул ответ</b>\nЗапрос мог выполниться, поэтому автоматически повторять его не буду. Учёт расходов доступен через /usage.";
    public const string Ready = "✨ <b>Картинка готова</b>";
    public const string Delivered = "✅ <b>Картинка отправлена</b>\nОна в сообщении ниже.";
    public const string Publishing = "📤 <b>Картинка готова — отправляю…</b>";
    public const string OwnerRequired = "🔐 <b>Это команда владельца</b>\nВыдавать и отзывать доступ может только владелец. Сверь свой UserId из /ai_id с <code>ImageGeneration.OwnerUserId</code> в настройках и перезапусти бота после изменения.";
    public const string AccessSyntax = "🤝 <b>Кому выдать доступ?</b>\n\n<b>Другу:</b> <code>/ai_allow 123456789</code>\nИли отправь /ai_allow в ответ на сообщение друга.\n\n<b>Всей группе:</b> <code>/ai_allow here</code>\n<b>Отозвать:</b> <code>/ai_revoke 123456789</code>\n<b>Группа по ID, в личке:</b> <code>/ai_allow chat -100123</code>\n\nИспользуй числовой ID, не @username. Список разрешений: /ai_access.";
    public const string ReplyUserUnavailable = "👤 <b>Не вижу ID этого человека</b>\nОтветь на обычное сообщение друга либо укажи числовой UserId: <code>/ai_allow 123456789</code>. Друг может узнать ID командой /ai_id.";
    public const string PrivateAccess = "🔐 <b>Разрешения — в личке</b>\nОткрой личный чат со мной и отправь /ai_access.";
    public const string AlreadyHandled = "👌 Эта команда уже выполнена.";
    public const string PromptExpired = "⌛ <b>Это сообщение уже неактуально</b>\nОткрой меню через /start и выбери действие ещё раз.";
    public const string OtherUserPrompt = "Эту подсказку открыл другой участник. Выбери своё действие в меню.";
    public const string InputCancelled = "↩️ <b>Ввод отменён</b>\nВыбери «Чат» или «Картинки».";
    public const string RemovePromptManually = "Если Telegram всё ещё предлагает ответить, удали у себя сообщение бота с этой подсказкой.";
    public const string UploadFirst = "📸 <b>Пришли фото</b>\nВ подписи напиши, что изменить. Можно отправить фото без подписи — тогда спрошу отдельно.\n\nОтмена: /cancel.";
    public const string UnexpectedId = "👤 <b>Похоже, это Telegram ID</b>\nЧтобы добавить друга, отправь <code>/ai_allow ID</code> или выбери «Управление доступом» → «Добавить друга».\n<i>Если это описание картинки, укажи его после /imagine.</i>";
    public const string RequestSent = "📨 <b>Заявка сохранена</b>\nПередам её владельцу. Как только он примет решение, сообщу здесь. Отправлять повторно не нужно.";
    public const string RequestAlreadySent = "⏳ <b>Твоя заявка уже на рассмотрении</b>\nПовторно отправлять её не нужно — сообщу, когда владелец ответит.";
    public const string RequestInPrivate = "💬 <b>Запроси доступ в личке</b>\nОткрой личный чат со мной и нажми «Запросить доступ» или отправь /request_access. Одобрение даст личный доступ тебе, а не всей группе.";
    public const string RequestsUnavailable = "🔧 <b>Заявки пока недоступны</b>\nВладелец ещё не настроен. Попроси администратора указать OwnerUserId.";
    public const string AlreadyAllowed = "✅ <b>У тебя уже есть доступ</b>\nОткрой /start и выбери «Чат» или «Картинки».";
    public const string RequestNotFound = "Эта заявка больше недоступна.";
    public const string RequestAlreadyReviewed = "По этой заявке уже принято решение. Старые кнопки не меняют доступ повторно.";
    public const string RequestApprovedToast = "✅ Заявка одобрена. Пользователь получит уведомление.";
    public const string RequestDeclinedToast = "❌ Заявка отклонена. Пользователь получит уведомление.";
    public static string AccessRequestCard(AccessRequest request)
    {
        var title = request.Status switch { AccessRequestStatus.Approved => "✅ Заявка одобрена", AccessRequestStatus.Declined => "❌ Заявка отклонена", _ => "📨 Запрос на доступ" };
        var name = Escape(string.IsNullOrWhiteSpace(request.DisplayName) ? "Пользователь" : request.DisplayName);
        var username = string.IsNullOrWhiteSpace(request.Username) ? "" : $"\n@{Escape(request.Username)}";
        return $"<b>{title}</b>\n\n👤 <a href=\"tg://user?id={request.Applicant.UserId}\">{name}</a>{username}\n🪪 ID: <code>{request.Applicant.UserId}</code>\n\n" +
            (request.Status == AccessRequestStatus.Pending ? "Дать этому человеку доступ к боту в личке и группах?" : "Решение сохранено. Проверить доступ: /ai_access.");
    }
    public static string AccessDecision(AccessRequest request) => request.Status == AccessRequestStatus.Approved
        ? "✅ <b>Доступ открыт</b>\nВыбери «Чат» или «Картинки» ниже."
        : "❌ <b>Твоя заявка отклонена</b>\nВладелец не выдал доступ по этой заявке. Если нужно, свяжись с ним лично.";
    public static string AccessInbox(IReadOnlyList<AccessRequest> requests) => "📥 <b>Заявки на доступ</b>\n\n" +
        (requests.Count == 0 ? "Новых заявок нет. ✨" :
            string.Join("\n", requests.Take(10).Select((x, i) => $"{i + 1}. {Escape(x.DisplayName)} · <code>{x.Applicant.UserId}</code>")) +
            "\n\nВыбери решение кнопками ниже." + (requests.Count > 10 ? $"\nПоказаны 10 из {requests.Count}. После обработки обнови список." : ""));
    public const string Help = """
        <h2>🏠 Главное меню · #деревенька</h2>
        <p>🎅 <b>Тайный Санта</b> — открой свои игры или введи код от организатора через /santa.</p>
        <p><b>💬 Чат</b> — задай вопрос и продолжай разговор через «Ответить».<br><b>🎨 Картинки</b> — напиши /imagine с описанием. Приложи фото или альбом, чтобы ИИ использовал их как исходники.</p>
        <details><summary>Примеры команд</summary>
        <p><code>/chat Когда следующее лунное затмение? Проверь дату и дай ссылку на источник.</code><br><code>/imagine Панорама деревни на рассвете</code><br>В подписи к фото или в ответ на картинку — <code>/imagine Добавь утренний туман</code>.</p>
        <p>/cancel отменяет текущий ввод. /reset очищает разговор и начинает новую сессию картинок.</p>
        </details>
        <footer>/usage — статистика · /ai_id — твой ID</footer>
        """;
    public const string ImagesHelp = """
        <h2>🎨 Картинки</h2>
        <p><b>С нуля</b> — <code>/imagine маяк на закате, акварель</code>.</p>
        <p><b>По изображениям</b> — добавь <code>/imagine сделай фон зимним</code> в подпись к фото или альбому. Можно сначала прислать фото, а затем команду. Чтобы изменить готовую картинку, ответь на неё командой /imagine.</p>
        """;
    public static string ImagesMenu(ImageOptions options)
    {
        var hint = options switch
        {
            { UseFakeProvider: true } => "Включён тестовый режим. Бот пришлёт зелёную картинку-образец.",
            { DefaultSize: "auto" } => "ИИ подберёт размер по описанию. Можно попросить, например, широкую панораму или вертикальную открытку.",
            _ => $"Размер оригинала по настройкам бота — {Escape(options.DefaultSize.Replace("x", " × "))} пикс."
        };
        return ImagesHelp + $"\n<p>В одном альбоме можно прислать до {options.MaxInputImages} изображений.</p>\n<footer>" + hint + "</footer>";
    }
    public const string AdminHelp = """

        <details><summary>🔑 Управление доступом</summary>
        <p><code>/ai_allow 123456789</code> — дать другу доступ по ID. Или ответь /ai_allow на его сообщение.</p>
        <p><code>/ai_allow here</code> — разрешить эту группу.</p>
        <p><code>/ai_revoke 123456789</code> — отозвать разрешение друга.</p>
        <p>/ai_access — список разрешений в личке. Разрешение человека и группы независимы.</p>
        </details>
        """;
    public static string Privacy(int retentionDays) => $"""
        <h2>🗂 История и данные</h2>
        <ul><li>У каждого человека своя история в каждом чате.</li>
        <li>В группе можно изменить только картинку из этой группы.</li>
        <li>Ответ на чужую картинку не открывает личную переписку её автора.</li>
        <li>Файлы доступны {retentionDays} дней. Удаление сообщения Telegram не удаляет серверный файл.</li></ul>
        <p>Кнопка «Начать заново» очищает историю разговора и начинает следующую картинку с нуля. Старые картинки сохраняются.</p>
        <footer>/usage показывает примерные расходы на картинки. Текстовые ответы оплачиваются отдельно.</footer>
        """;
    public static string Identity(Actor actor) => $"🪪 <b>Твои Telegram ID</b>\n\n👤 User ID: <code>{actor.UserId}</code>\n💬 Chat ID: <code>{actor.ChatId}</code>\n\n<i>Нажми на число, чтобы скопировать, или используй кнопку ниже.</i>";
    public static string DraftSaved(int minutes) => $"📸 <b>Вложения получены</b>\nВ течение {minutes} мин. отправь <code>/imagine сделай фон зимним</code> или опиши другую правку после команды. /cancel уберёт вложения.";
    public static string ReplyHint(Actor actor, bool requireReply = false)
    {
        var hint = requireReply || !actor.IsPrivate
            ? "Ответь на это сообщение."
            : "Напиши следующим сообщением.";
        return actor.IsPrivate ? hint : $"<a href=\"tg://user?id={actor.UserId}\">{hint}</a>";
    }
    public static string Prompt(string action, Actor actor) => (action switch
    {
        "chat" => "💬 <b>О чём поговорим?</b>\nМожно приложить скриншот к вопросу. Например, «Что означает ошибка на экране?»",
        "draw-edit" => "✏️ <b>Что поменять в описании?</b>\nНапример, «оставь маяк, но замени день на ночь». Пришлю обновлённый черновик.",
        "new" => "✨ <b>Что нарисовать?</b>\nОпиши сюжет, например «вертикальная открытка с маяком». Можешь приложить фото или альбом и написать в подписи, что изменить.",
        "allow" => "🤝 <b>Кому дать доступ?</b>\nПерешли сообщение человека или напиши его ID. Узнать свой ID можно через /ai_id.",
        "revoke" => "🔐 <b>У кого убрать доступ?</b>\nПерешли сообщение человека или напиши его ID.",
        _ => "✏️ <b>Что изменить?</b>\nНапример, «покрой крыши снегом, а небо оставь как есть»."
    }) + "\n\n" + ReplyHint(actor, action == "chat")
        + (action == "chat" ? " Или отправь <code>/chat свой вопрос</code>." : "")
        + (actor.IsPrivate ? "" : "\n/cancel — отменить ввод.");
}
