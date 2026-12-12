using System.Text.RegularExpressions;

namespace DerevenkaBot.Core.Application;

internal static class ImageModeration
{
    public const string Blocked = "moderation_blocked";
    public const string InputBlocked = "moderation_blocked_input";
    public const string OutputBlocked = "moderation_blocked_output";

    public static bool IsBlocked(string? code) => code is Blocked or InputBlocked or OutputBlocked;

    // Select a new scene from fixed descriptions. Only these descriptions go into the new image request.
    private static readonly (string Pattern, string Description)[] Scenes =
    [
        (@"\b(лес\b|леса\b|лесу\b|лесом\b|лесн|forest|woods\b)", "Тихая лесная тропа. Сквозь кроны видны полосы света и лёгкий туман."),
        (@"\b(космо|космич|орбит|зв[её]зд|space\b|galax|orbit)", "Космическая обсерватория над далёкой планетой. В стекле купола отражаются звёзды."),
        (@"\b(мор[еяю]\b|морск|океан|маяк|берег|sea\b|ocean|coast|lighthouse)", "Маяк на скалистом берегу. Свет скользит над волнами."),
        (@"\b(гор[аыу]\b|горах\b|горн|вершин|mountain|alpine)", "Горная долина на рассвете. Над вершинами медленно расходятся облака."),
        (@"\b(город|неон|нуар|киберпанк|улиц|city\b|urban|neon|noir|cyberpunk)", "Тихая городская улица после дождя. Свет вывесок отражается в мокрой мостовой."),
        (@"\b(деревн|сельск|village|countryside)", "Деревенская улица в сумерках. Из окон деревянных домов падает тёплый свет."),
        (@"\b(зам[ао]к|замке|рыцар|фэнтези|дракон|castle|fantasy|knight|dragon)", "Ворота сказочного замка на рассвете. Над пустым мостом развеваются цветные знамёна."),
        (@"\b(хоррор|ужас|готич|готик|жутк|страшн|триллер|horror|gothic|spooky|thriller)", "Пустая лестница старого особняка. Витраж отбрасывает длинные тени в лунном свете."),
        (@"\b(зим[ауы]\b|зимн|снег|снеж|winter|snow)", "Заснеженный парк. На дорожке мягкие тени, вдоль аллеи светятся фонари."),
        (@"\b(портрет|персонаж|модел[ьи]|девушк|женщин|мужчин|portrait|character|fashion)", "Портрет вымышленного взрослого художника в пальто. Мягкий боковой свет, на заднем плане мастерская.")
    ];

    private static readonly (string Pattern, string Description)[] Styles =
    [
        (@"\b(акварел|watercolou?r)", "Прозрачная акварель на фактурной бумаге."),
        (@"\b(аниме|anime)", "Рисунок в стиле аниме с чистыми контурами."),
        (@"\b(комикс|comic)", "Один кадр комикса с тушевыми контурами."),
        (@"\b(пиксел|pixel)", "Пиксельная графика с ограниченной палитрой."),
        (@"\b(плакат|постер|poster)", "Графический плакат с выразительным силуэтом."),
        (@"\b(фото|photo)", "Фотографическая композиция с естественным освещением.")
    ];

    private static readonly (string Pattern, string Description)[] Atmospheres =
    [
        (@"\b(мрачн|тревожн|зловещ|хоррор|нуар|жутк|eerie|gloomy|noir|horror)", "Холодная палитра и глубокие тени создают ощущение тревоги."),
        (@"\b(пастел|pastel)", "Мягкие пастельные тона."),
        (@"\b(монохром|monochrom)|ч[её]рно-бел|black and white", "Чёрно-белая палитра с тонкими переходами света.")
    ];

    public static string? Alternative(string prompt)
    {
        string? Find((string Pattern, string Description)[] choices) => choices.FirstOrDefault(choice =>
            Regex.IsMatch(prompt, choice.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).Description;

        var scene = Find(Scenes);
        var style = Find(Styles);
        var atmosphere = Find(Atmospheres);
        if (scene == null && style == null && atmosphere == null) return null;
        return string.Join(" ", new[] { scene ?? "Абстрактный этюд из геометрических форм и фактур.", style, atmosphere }
            .OfType<string>());
    }
}
