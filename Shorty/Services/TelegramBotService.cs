using Shorty.Dal.Entities;
using Shorty.Dal.Repositories.Abstractions;
using Shorty.Domain.Services.Abstractions;
using System.Net;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Shorty.Services;

public class TelegramBotService(IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<TelegramBotService> logger) : BackgroundService
{
    private const string CommandStart = "/start";
    private const string CommandHelp = "/help";
    private const string CommandShort = "/short";
    private const string CommandMy = "/my";

    private string BaseUrl => configuration["TelegramBot:BaseUrl"]?.TrimEnd('/') ?? "http://localhost:62570";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var token = configuration["TelegramBot:Token"];
        if (string.IsNullOrWhiteSpace(token))
        {
            logger.LogWarning("Telegram bot token is not configured (TelegramBot:Token). Bot is disabled.");
            return;
        }

        var bot = new TelegramBotClient(token, httpClientFactory.CreateClient("TelegramBot"));
        var offset = 0;

        logger.LogInformation("Telegram bot polling started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            Update[] updates;
            try
            {
                updates = await bot.GetUpdates(offset, timeout: 30, cancellationToken: stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Telegram polling error, retrying in 3 seconds.");
                try { await Task.Delay(3000, stoppingToken); } catch (OperationCanceledException) { break; }
                continue;
            }

            foreach (var update in updates)
            {
                offset = update.Id + 1;
                try
                {
                    await HandleUpdateAsync(bot, update, stoppingToken);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Telegram update {Id} handling failed.", update.Id);
                }
            }
        }
    }

    private async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
    {
        if (update.Message is not { } message || message.Type != MessageType.Text || string.IsNullOrWhiteSpace(message.Text))
            return;

        var chatId = message.Chat.Id;
        var text = message.Text.Trim();

        if (text.StartsWith(CommandStart) || text.StartsWith(CommandHelp))
        {
            await bot.SendMessage(chatId,
                "Shorty bot — URL shortener.\n\n" +
                "Commands:\n" +
                "/short <url> [hours] — create a short link (optional expiry in hours, default 48)\n" +
                "/my — list your short links\n" +
                "Or just send a URL to shorten it.",
                cancellationToken: ct);
            return;
        }

        if (text.StartsWith(CommandMy, StringComparison.OrdinalIgnoreCase))
        {
            await SendMyLinksAsync(bot, chatId, ct);
            return;
        }

        var payload = text.StartsWith(CommandShort, StringComparison.OrdinalIgnoreCase)
            ? text[CommandShort.Length..].Trim()
            : text;

        if (payload.Length == 0)
        {
            await bot.SendMessage(chatId, "Usage: /short <url> [hours]", cancellationToken: ct);
            return;
        }

        var parts = payload.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var url = parts[0];

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            await bot.SendMessage(chatId, "Invalid URL. Example: /short https://example.com 24", cancellationToken: ct);
            return;
        }

        int? hours = null;
        if (parts.Length > 1)
        {
            if (!int.TryParse(parts[1], out var parsed) || parsed <= 0)
            {
                await bot.SendMessage(chatId, "Expiry hours must be a positive number.", cancellationToken: ct);
                return;
            }
            hours = parsed;
        }

        using var scope = scopeFactory.CreateScope();
        var user = await GetOrCreateUserAsync(scope.ServiceProvider, message, ct);
        var urlService = scope.ServiceProvider.GetRequiredService<IUrlService<ShortyEntity>>();

        try
        {
            var shorty = await urlService.CreateShortAsync(uri.ToString(), user.Id, hours);
            var link = $"{BaseUrl}/s/{shorty.ShortCode}";

            await bot.SendMessage(
                chatId,
                $"<a href=\"{WebUtility.HtmlEncode(link)}\">{WebUtility.HtmlEncode(link)}</a>",
                parseMode: ParseMode.Html,
                cancellationToken: ct);
        }
        catch (ArgumentException ex)
        {
            await bot.SendMessage(chatId, $"Could not create short link: {ex.Message}", cancellationToken: ct);
        }
    }

    private async Task SendMyLinksAsync(ITelegramBotClient bot, long chatId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();

        var repository = scope.ServiceProvider.GetRequiredService<IShortyUrlRepository<ShortyEntity>>();
        var email = GetEmail(chatId);
        var shorties = await repository.GetByUserEmailAsync(email);

        if (shorties.Count == 0)
        {
            await bot.SendMessage(
                chatId,
                "You have no short links yet. Send a URL to create one.",
                cancellationToken: ct);
            return;
        }

        var lines = shorties.Select(s =>
        {
            var link = $"{BaseUrl}/s/{s.ShortCode}";
            var status = s.IsActive && s.ExpiredAt > DateTime.UtcNow ? "✅" : "❌";

            return $"{status} <a href=\"{WebUtility.HtmlEncode(link)}\">{WebUtility.HtmlEncode(s.ShortCode)}</a> → {WebUtility.HtmlEncode(s.Url)}";
        });

        await bot.SendMessage(
            chatId,
            "Your short links:\n" + string.Join('\n', lines),
            parseMode: ParseMode.Html,
            cancellationToken: ct);
    }

    private static string GetEmail(long chatId) => $"tg{chatId}@telegram.user";

    private static async Task<UserEntity> GetOrCreateUserAsync(IServiceProvider services, Message message, CancellationToken ct)
    {
        var userRepository = services.GetRequiredService<IUserRepository<UserEntity>>();
        var email = GetEmail(message.Chat.Id);
        var user = await userRepository.GetUserByEmailAsync(email);
        if (user != null)
            return user;

        var name = message.From?.Username is { Length: > 0 } username
            ? username
            : $"TelegramUser{message.Chat.Id}";

        user = new UserEntity
        {
            Name = name,
            Email = email,
            IsAdmin = false
        };
        await userRepository.AddUserAsync(user);
        return user;
    }
}