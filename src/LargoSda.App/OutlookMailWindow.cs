using System.Text.Json;
using System.Windows.Forms;
using LargoSda.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Drawing = System.Drawing;

namespace LargoSda.App;

/// <summary>Result of waiting for a code in the window: a code, a timeout, or "the window was closed".</summary>
internal readonly record struct MailWait(string? Code, bool Closed);

/// <summary>
/// The "Почта" window: Outlook on the web in a non-modal WebView2 form, one per mailbox, with a persistent browser profile
/// (mail-profiles\&lt;hash&gt;) so the next start is already signed in. The page script types the address and password and presses
/// the buttons itself (once per page); everything else (captcha, verification) is done by the person.
/// While SDA waits for a code, the window looks at the message list every 5 s, opens a Steam message that was not there before
/// and gives its text to <see cref="SteamMailCode"/>.
/// </summary>
internal sealed class OutlookMailWindow : Form
{
    private static readonly Dictionary<string, OutlookMailWindow> Windows = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _email;
    private readonly string? _password;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private readonly OutlookInbox _inbox = new();
    private readonly TaskCompletionSource _signedIn = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // State below is touched on the window's own thread only.
    private TaskCompletionSource<MailWait>? _wait;
    private SteamMailKind _kind;
    private ISet<string>? _used;
    private OutlookItem? _reading;
    private DateTime _readingSince;
    private string _view = OutlookViews.Inbox;   // where the page is now (Focused / Other / Junk / Inbox)
    private bool _hasTabs;
    private DateTime _lastGo = DateTime.MinValue;
    private bool _alive = true;

    private OutlookMailWindow(string email, string? password)
    {
        _email = email;
        _password = password;

        Text = string.IsNullOrEmpty(password) ? email : $"{email} — пароль почты скопирован, вставьте его: Ctrl+V";
        Width = 980;
        Height = 720;
        StartPosition = FormStartPosition.Manual;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Drawing.Rectangle(0, 0, 1280, 800);
        Location = new Drawing.Point(Math.Max(area.Left, area.Right - Width), area.Top + 20);
        BackColor = Drawing.Color.FromArgb(24, 24, 27);
        Controls.Add(_web);
        Controls.Add(BuildBar()); // добавлена последней — прижимается к верху первой, браузер занимает остальное

        Shown += async (_, _) => await InitAsync();
        _timer.Tick += async (_, _) => await TickAsync();
        FormClosed += (_, _) => OnClosed();
    }

    /// <summary>Полоска над страницей: «Назад» и «К письмам» — встроенный браузер без своих кнопок.</summary>
    private Panel BuildBar()
    {
        var bar = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = Drawing.Color.FromArgb(24, 24, 27), Padding = new Padding(8, 5, 8, 5) };
        Button Make(string text, Action click)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                Dock = DockStyle.Left,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Drawing.Color.FromArgb(228, 228, 231),
                BackColor = Drawing.Color.FromArgb(39, 39, 42),
                Margin = new Padding(0, 0, 6, 0),
            };
            b.FlatAppearance.BorderColor = Drawing.Color.FromArgb(63, 63, 70);
            b.Click += (_, _) => click();
            return b;
        }
        var back = Make("← Назад", () =>
        {
            if (_web.CoreWebView2 is { CanGoBack: true } core) core.GoBack();
        });
        var mail = Make("К письмам", () => _web.CoreWebView2?.Navigate(OutlookScripts.InboxUrl));
        var gap = new Panel { Dock = DockStyle.Left, Width = 6 };
        // Dock=Left: последний добавленный встаёт левее — добавляем справа налево
        bar.Controls.Add(mail);
        bar.Controls.Add(gap);
        bar.Controls.Add(back);
        return bar;
    }

    /// <summary>Ссылки и всплывающие окна: Microsoft и Outlook — здесь, Steam — в обычном браузере, остальное (реклама) — никуда.</summary>
    private void OnNavigation(CoreWebView2 core, string url, Action cancel)
    {
        switch (MailHosts.Decide(url))
        {
            case MailLinkAction.Stay:
                return;
            case MailLinkAction.OpenOutside:
                cancel();
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception ex) { AppLog.Write($"Почта {_email}: ссылка Steam не открылась ({ex.GetType().Name})"); }
                return;
            default:
                cancel();
                AppLog.Write($"Почта {_email}: заблокирован переход на {SafeHost(url)}");
                return;
        }
    }

    private static string SafeHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "?";

    // ---------- Public (any thread) ----------

    public static string ProfilesRoot => Path.Combine(AppSettings.DataDir, "mail-profiles");

    public static string ProfilePath(string email) => Path.Combine(ProfilesRoot, MailProfile.FolderName(email));

    public bool IsOpen => _alive;

    /// <summary>Completes when the message list has been seen once (signed in); fails if the window is closed before that.</summary>
    public Task SignedIn => _signedIn.Task;

    /// <summary>The window of this mailbox: the open one, or a new one (the browser profile keeps the previous sign-in).</summary>
    public static Task<OutlookMailWindow> OpenAsync(string email, string? password)
    {
        email = email.Trim();
        lock (Windows)
            if (Windows.TryGetValue(email, out var open) && open._alive)
                return Task.FromResult(open);

        var ready = new TaskCompletionSource<OutlookMailWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            OutlookMailWindow? window = null;
            try
            {
                Application.EnableVisualStyles();
                window = new OutlookMailWindow(email, password);
                lock (Windows) Windows[email] = window;
                window.Shown += (_, _) => ready.TrySetResult(window);
                Application.Run(window);
            }
            catch (Exception ex)
            {
                ready.TrySetException(ex);
            }
            finally
            {
                lock (Windows)
                    if (window is not null && Windows.TryGetValue(email, out var w) && ReferenceEquals(w, window))
                        Windows.Remove(email);
            }
        })
        { IsBackground = true, Name = "OutlookMail" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    /// <summary>Closes every mail window except the one of <paramref name="email"/> (the list mode keeps one at a time).</summary>
    public static void CloseAllExcept(string? email)
    {
        OutlookMailWindow[] all;
        lock (Windows) all = Windows.Values.ToArray();
        foreach (var w in all)
            if (email is null || !string.Equals(w._email, email.Trim(), StringComparison.OrdinalIgnoreCase)) w.Post(w.Close);
    }

    /// <summary>"Выйти из почты": closes the window and deletes the browser profile of this mailbox.</summary>
    public static async Task SignOutAsync(string email)
    {
        email = email.Trim();
        OutlookMailWindow? w;
        lock (Windows) Windows.TryGetValue(email, out w);
        w?.Post(w.Close);

        var path = ProfilePath(email);
        await Task.Run(() =>
        {
            for (var attempt = 0; attempt < 12; attempt++)
            {
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                    return;
                }
                catch
                {
                    Thread.Sleep(500); // the browser process of the closed window may still be shutting down
                }
            }
        });
        AppLog.Write($"Почта {email}: профиль окна удалён");
    }

    /// <summary>Waits until a fresh Steam message of this kind is read. Each returned code is added to <paramref name="used"/>.</summary>
    public async Task<MailWait> WaitForCodeAsync(SteamMailKind kind, ISet<string> used, DateTimeOffset requestedAt, TimeSpan timeout,
        CancellationToken ct)
    {
        var result = new TaskCompletionSource<MailWait>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
            {
                _wait = result;
                _kind = kind;
                _used = used;
                _inbox.BeginWait(requestedAt.LocalDateTime);
                TryStartRead();
                _ = TickAsync();
            }))
            return new MailWait(null, true);

        try
        {
            var finished = await Task.WhenAny(result.Task, Task.Delay(timeout, ct));
            ct.ThrowIfCancellationRequested();
            return finished == result.Task ? result.Task.Result : new MailWait(null, false);
        }
        finally
        {
            Post(() =>
            {
                if (!ReferenceEquals(_wait, result)) return;
                _wait = null;
                _inbox.EndWait();
            });
        }
    }

    // ---------- Window thread ----------

    private bool Post(Action action)
    {
        if (!_alive || IsDisposed) return false;
        try
        {
            BeginInvoke(action);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // handle gone: the window is closing
        }
    }

    private async Task InitAsync()
    {
        try
        {
            Directory.CreateDirectory(ProfilePath(_email));
            var env = await CoreWebView2Environment.CreateAsync(null, ProfilePath(_email));
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true; // новых окон и вкладок нет
                var url = e.Uri;
                var stay = true;
                OnNavigation(core, url, () => stay = false);
                if (stay) core.Navigate(url);
            };
            core.NavigationStarting += (_, e) => OnNavigation(core, e.Uri, () => e.Cancel = true);
            // Почту скрипт вводит сам и жмёт «Далее»; пароль — в буфер обмена, его вставляет владелец (Ctrl+V) и сам жмёт «Войти».
            await core.AddScriptToExecuteOnDocumentCreatedAsync(OutlookScripts.Login(_email, null));
            if (!string.IsNullOrEmpty(_password))
            {
                try { System.Windows.Forms.Clipboard.SetText(_password); }
                catch (Exception ex) { AppLog.Write($"Почта {_email}: пароль не скопирован ({ex.GetType().Name})"); }
            }
            await core.AddScriptToExecuteOnDocumentCreatedAsync(OutlookScripts.Scan);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(OutlookScripts.Tidy);
            // Почте не нужны ни уведомления, ни геолокация, ни камера: любые запросы разрешений — сразу «нет», без окошка.
            core.PermissionRequested += (_, e) =>
            {
                e.State = CoreWebView2PermissionState.Deny;
                e.Handled = true;
            };
            core.Navigate(OutlookScripts.StartUrl(_email));
            _timer.Start();
            AppLog.Write($"Почта {_email}: окно открыто");
        }
        catch (Exception ex)
        {
            AppLog.Write($"Почта {_email}: окно не открылось ({ex.GetType().Name}: {ex.Message})");
            _signedIn.TrySetException(new MicrosoftAuthException(
                ex is WebView2RuntimeNotFoundException
                    ? "Не найден компонент Microsoft WebView2. Установите «WebView2 Runtime» с сайта Microsoft."
                    : "Не удалось открыть окно почты: " + ex.Message, "webview"));
            Close();
        }
    }

    private async Task TickAsync()
    {
        if (!_alive || _web.CoreWebView2 is null) return;
        try
        {
            // A message that did not show up in time is tried again (a few times), then dropped.
            if (_reading is { } stuck && DateTime.UtcNow - _readingSince > TimeSpan.FromSeconds(15))
            {
                _inbox.Retry(stuck);
                _reading = null;
            }
            await _web.CoreWebView2.ExecuteScriptAsync(OutlookScripts.CallList);
        }
        catch
        {
            // page is navigating: the next tick will do
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? json;
        try
        {
            json = e.TryGetWebMessageAsString();
        }
        catch
        {
            return;
        }

        switch (OutlookWebProtocol.Parse(json))
        {
            case OutlookListEvent list:
                var had = _inbox.HasBaseline;
                _inbox.Observe(list, DateTime.Now);
                if (list.HasList || list.Items.Count > 0)
                {
                    _view = list.View;
                    _hasTabs = list.HasTabs;
                }
                if (!had && _inbox.HasBaseline)
                {
                    AppLog.Write($"Почта {_email}: список писем виден ({list.Items.Count}), вход выполнен");
                    _signedIn.TrySetResult();
                }
                if (!TryStartRead()) StepRound();
                break;

            case OutlookMessageEvent message when _reading is { } item:
                OnMessage(item, message);
                break;
        }
    }

    /// <summary>Opens a waiting Steam message of the view we are in. False when there is nothing to open right now.</summary>
    private bool TryStartRead()
    {
        if (_wait is null || _reading is not null || _web.CoreWebView2 is null) return _reading is not null;
        if (_inbox.TakeNext(_view) is not { } item) return false;
        _reading = item;
        _readingSince = DateTime.UtcNow;
        AppLog.Write($"Почта {_email}: нашёл новое письмо Steam ({item.View}), открываю");
        _ = ReadAsync(item);
        return true;
    }

    /// <summary>One step of the round per tick while a code is awaited: Focused → Other → Junk (→ and again).</summary>
    private void StepRound()
    {
        if (_wait is null || _reading is not null || _web.CoreWebView2 is null) return;
        if (DateTime.UtcNow - _lastGo < TimeSpan.FromSeconds(3)) return; // the page is still switching
        var next = _inbox.PendingView ?? OutlookViews.Next(_view, _hasTabs);
        _ = GoAsync(next);
    }

    /// <summary>Clicks the tab / folder of the view; when the page has none, goes by address (Junk, Inbox) or skips the step.</summary>
    private async Task GoAsync(string view)
    {
        _lastGo = DateTime.UtcNow;
        try
        {
            var core = _web.CoreWebView2;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var answer = await core.ExecuteScriptAsync(OutlookScripts.CallGo(view));
                if (answer == "\"ok\"") return;
                if (view == OutlookViews.Junk) { core.Navigate(OutlookScripts.JunkUrl); return; }
                if (view is OutlookViews.Inbox or OutlookViews.Focused) { core.Navigate(OutlookScripts.InboxUrl); return; }
                view = OutlookViews.Next(view, true); // no such tab (Focused is off?): skip the step
            }
        }
        catch
        {
            // the page is navigating: the next tick tries again
        }
    }

    private async Task ReadAsync(OutlookItem item)
    {
        try
        {
            await _web.CoreWebView2.ExecuteScriptAsync(OutlookScripts.CallOpen(item.Key));
            await Task.Delay(2000);
            if (_alive && ReferenceEquals(_reading, item))
                await _web.CoreWebView2.ExecuteScriptAsync(OutlookScripts.CallRead);
        }
        catch
        {
            // handled by the 15 s timeout in TickAsync
        }
    }

    private void OnMessage(OutlookItem item, OutlookMessageEvent message)
    {
        if (message.Key is not null && message.Key != item.Key)
        {
            // The reading pane still shows another message: give it a moment and read again.
            _ = RereadAsync(item);
            return;
        }

        _reading = null;
        var (outcome, code) = OutlookCodeReader.Read(message, _kind, _used ?? new HashSet<string>());
        switch (outcome)
        {
            case OutlookCodeReader.Outcome.Code:
                AppLog.Write($"Почта {_email}: код взят из письма");
                _wait?.TrySetResult(new MailWait(code, false));
                _wait = null;
                _inbox.EndWait();
                if (_view != OutlookViews.Home(_hasTabs)) _ = GoAsync(OutlookViews.Home(_hasTabs)); // back to the inbox
                break;
            case OutlookCodeReader.Outcome.NoCode:
                AppLog.Write($"Почта {_email}: в письме «{Short(message.Subject)}» кода нет");
                _inbox.Retry(item);
                break;
            default:
                AppLog.Write($"Почта {_email}: письмо «{Short(message.Subject)}» пропущено ({outcome})");
                break;
        }
        TryStartRead();
    }

    private async Task RereadAsync(OutlookItem item)
    {
        try
        {
            await Task.Delay(1500);
            if (_alive && ReferenceEquals(_reading, item))
                await _web.CoreWebView2.ExecuteScriptAsync(OutlookScripts.CallRead);
        }
        catch
        {
            // the 15 s timeout covers it
        }
    }

    private static string Short(string s) => s.Length > 80 ? s[..80] : s;

    private void OnClosed()
    {
        _alive = false;
        _timer.Stop();
        _signedIn.TrySetException(new MicrosoftAuthException("Окно почты закрыто.", "cancelled"));
        _wait?.TrySetResult(new MailWait(null, true));
        _wait = null;
        _web.Dispose();
        AppLog.Write($"Почта {_email}: окно закрыто");
    }
}
