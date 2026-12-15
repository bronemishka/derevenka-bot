using DerevenkaBot.Core.Application;
using DerevenkaBot.Core.Infrastructure;
using DerevenkaBot.Core.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Telegram.Bot;

namespace DerevenkaBot.Core;

public static class DependencyInjection
{
    public static IServiceCollection AddImageGeneration(this IServiceCollection services, ImageOptions options, TelegramOptions telegram,
        ChatOptions? chat = null)
    {
        chat ??= new();
        chat.Validate();
        options.Validate();
        SafetySaltStore.Initialize(options);
        services.AddTelegramAccessProfiles(options, telegram);
        services.AddSingleton(chat);
        services.AddSingleton<ChatService>();
        services.AddSingleton<IChatProvider>(_ => options.UseFakeProvider ? new FakeChatProvider() :
            new OpenAiChatProvider(new HttpClient { BaseAddress = new Uri("https://api.openai.com/v1/"),
                Timeout = TimeSpan.FromSeconds(chat.TimeoutSeconds) }, options, chat));
        services.AddSingleton<IImageAssetStore, LocalAssetStore>();
        services.AddSingleton<ImageJobService>();
        services.AddSingleton<ImageAccessService>();
        services.AddSingleton<AccessRequestService>();
        services.AddSingleton<IImageJobService>(sp => sp.GetRequiredService<ImageJobService>());
        services.AddSingleton<ImageUpdateHandler>();
        services.AddSingleton<TelegramGateway>();
        services.AddSingleton<ITelegramGateway>(sp => sp.GetRequiredService<TelegramGateway>());
        services.AddSingleton<IImageGenerationProvider>(_ => options.UseFakeProvider ? new FakeImageProvider() :
            new OpenAiImageProvider(new HttpClient { BaseAddress = new Uri("https://api.openai.com/v1/"), Timeout = TimeSpan.FromMinutes(5) }, options));
        services.AddHostedService<TelegramCommandMenu>();
        services.AddHostedService(sp => sp.GetRequiredService<TelegramAccessProfiles>());
        services.AddHostedService<AccessRequestWorker>();
        services.AddHostedService<SantaMailWorker>();
        services.AddHostedService<ChannelCommentWorker>();
        services.AddHostedService<ChatJobWorker>();
        services.AddHostedService<ImageJobWorker>();
        services.AddHostedService<PromptCleanupWorker>();
        if (telegram.EnablePolling) services.AddHostedService<TelegramPollingWorker>();
        return services;
    }

    public static IServiceCollection AddTelegramAccessProfiles(this IServiceCollection services, ImageOptions options, TelegramOptions telegram)
    {
        services.AddSingleton(options).AddSingleton(telegram).AddSingleton<ImageDatabase>().AddSingleton<TelegramAccessProfiles>();
        services.TryAddSingleton<ITelegramBotClient>(_ =>
        {
            var handler = new HttpClientHandler();
            if (!string.IsNullOrWhiteSpace(telegram.ProxyUrl))
                handler.Proxy = new System.Net.WebProxy(telegram.ProxyUrl);
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            return new TelegramBotClient(new TelegramBotClientOptions(telegram.Token) { RetryCount = 0 }, http);
        });
        return services;
    }
}
