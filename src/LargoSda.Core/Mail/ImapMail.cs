using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace LargoSda.Core;

/// <summary>Ошибка чтения почты по IMAP с готовым русским текстом для окна.</summary>
public sealed class ImapMailException(string message, Exception? inner = null) : Exception(message, inner)
{
    public bool IsAuth => InnerException is AuthenticationException;
}

public static class ImapErrors
{
    public const string AppPasswordHint =
        "У почты выключен IMAP или нужен пароль приложения (Gmail, Яндекс, Mail.ru, Yahoo) — " +
        "включите IMAP и создайте пароль приложения в настройках почты.";

    /// <summary>Переводит исключения MailKit и сети в понятный русский текст (без англоязычных деталей).</summary>
    public static ImapMailException Translate(Exception ex, string host)
    {
        if (ex is ImapMailException already) return already;
        var text = ex switch
        {
            AuthenticationException => "Не удалось войти в почту: неверный логин или пароль. " + AppPasswordHint,
            SslHandshakeException => $"Не удалось установить защищённое соединение с {host}.",
            ImapProtocolException => $"Почтовый сервер {host} ответил непонятно или разорвал соединение.",
            ImapCommandException => $"Почтовый сервер {host} отклонил запрос. " + AppPasswordHint,
            ServiceNotAuthenticatedException or ServiceNotConnectedException => "Вход в почту не выполнен. " + AppPasswordHint,
            TimeoutException or OperationCanceledException => $"Почтовый сервер {host} не отвечает (время ожидания вышло).",
            SocketException or IOException or HttpRequestException => $"Нет связи с почтовым сервером {host}.",
            _ => $"Ошибка почты ({host}): {ex.GetType().Name}.",
        };
        return new ImapMailException(text, ex);
    }
}

/// <summary>Подключение к почте по IMAP: SSL на порту 993, вход по почте и паролю.</summary>
public static class ImapConnection
{
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(30);

    public static async Task<ImapClient> OpenAsync(string host, int port, string email, string password, CancellationToken ct)
    {
        var client = new ImapClient { Timeout = (int)NetworkTimeout.TotalMilliseconds };
        try
        {
            await client.ConnectAsync(host, port, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, password, ct);
            return client;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            client.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw ImapErrors.Translate(ex, host);
        }
    }

    /// <summary>Проверка логина и пароля без чтения писем.</summary>
    public static async Task VerifyAsync(string host, int port, string email, string password, CancellationToken ct)
    {
        using var client = await OpenAsync(host, port, email, password, ct);
        try { await client.DisconnectAsync(true, ct); } catch { /* уже вошли — выход не важен */ }
    }
}

/// <summary>Ждёт письмо Steam с кодом через IMAP: опрашивает «Входящие» и «Спам», берёт только письма Steam не старше нужного времени.</summary>
public sealed class ImapSteamMailWaiter(string host, int port, string email, string password)
{
    private const int MaxMessagesPerFolder = 15;

    public Action<string>? Log { get; init; }
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Коды, уже выданные для этой почты. Возвращённый код добавляется сюда.</summary>
    public ISet<string>? Used { get; init; }

    /// <summary>Null, если подходящего письма не пришло за отведённое время.</summary>
    public async Task<string?> WaitForCodeAsync(SteamMailKind wanted, DateTimeOffset since, CancellationToken ct = default)
    {
        var from = since - TimeSpan.FromSeconds(60);
        var deadline = DateTime.UtcNow + Timeout;
        var logged = new HashSet<string>();
        ImapClient? client = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (client is not { IsConnected: true, IsAuthenticated: true })
                    {
                        client?.Dispose();
                        client = await ImapConnection.OpenAsync(host, port, email, password, ct);
                    }

                    foreach (var folder in await FoldersAsync(client, ct))
                    {
                        var code = await ScanAsync(folder, wanted, from, logged, ct);
                        if (code is not null) return code;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var translated = ImapErrors.Translate(ex, host);
                    // Неверный пароль повтором не лечится; обрыв связи — пробуем снова до конца времени.
                    if (translated.IsAuth) throw translated;
                    Log?.Invoke(translated.Message);
                    client?.Dispose();
                    client = null;
                }

                if (DateTime.UtcNow + Interval > deadline) return null;
                await Task.Delay(Interval, ct);
            }
        }
        finally
        {
            client?.Dispose();
        }
    }

    private static async Task<List<IMailFolder>> FoldersAsync(ImapClient client, CancellationToken ct)
    {
        var list = new List<IMailFolder> { client.Inbox };
        IMailFolder? junk = null;
        try
        {
            junk = client.GetFolder(SpecialFolder.Junk);
        }
        catch (Exception)
        {
            // у почты нет отмеченной папки спама — ищем по названию
        }

        if (junk is null)
        {
            try
            {
                var names = new[] { "junk", "spam", "спам", "нежелательная почта", "bulk mail", "junk email" };
                var personal = client.GetFolder(client.PersonalNamespaces[0]);
                foreach (var f in await personal.GetSubfoldersAsync(false, ct))
                {
                    if (names.Contains(f.Name.ToLowerInvariant())) { junk = f; break; }
                }
            }
            catch (Exception)
            {
                // нет папки спама — читаем только «Входящие»
            }
        }

        if (junk is not null) list.Add(junk);
        return list;
    }

    private async Task<string?> ScanAsync(IMailFolder folder, SteamMailKind wanted, DateTimeOffset from,
        HashSet<string> logged, CancellationToken ct)
    {
        var isInbox = folder.Attributes.HasFlag(FolderAttributes.Inbox) || folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase);
        try
        {
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            var query = SearchQuery.FromContains("steampowered.com")
                .And(SearchQuery.DeliveredAfter(from.UtcDateTime.Date.AddDays(-1)));
            var uids = await folder.SearchAsync(query, ct);

            foreach (var uid in uids.Reverse().Take(MaxMessagesPerFolder))
            {
                var message = await folder.GetMessageAsync(uid, ct);
                var sender = message.From.Mailboxes.FirstOrDefault()?.Address;
                if (!SteamMailWaiter.IsFromSteam(sender)) continue;
                if (message.Date < from) continue;

                var body = message.HtmlBody ?? message.TextBody ?? "";
                var found = SteamMailCode.Parse(message.Subject ?? "", body);
                if (found is null)
                {
                    if (logged.Add((message.Subject ?? "") + message.Date)) Log?.Invoke($"Письмо Steam без кода: «{message.Subject}»");
                    continue;
                }
                if (Used?.Contains(found.Code) == true) continue;
                if (found.Kind == SteamMailKind.Unknown || found.Kind == wanted)
                {
                    Used?.Add(found.Code);
                    return found.Code;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!isInbox)
        {
            // папка спама может быть недоступна — главное «Входящие»
            Log?.Invoke($"Папка «{folder.Name}» не читается: {ImapErrors.Translate(ex, host).Message}");
        }
        return null;
    }
}
