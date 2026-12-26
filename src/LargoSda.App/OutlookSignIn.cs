using System.Text.Json;
using System.Windows.Forms;
using LargoSda.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Drawing = System.Drawing;

namespace LargoSda.App;

/// <summary>
/// The "Войти" window for Microsoft mail: a modal-like WinForms form with WebView2 on its own UI thread.
/// The app only pre-fills the password field; the user presses "Sign in" and passes every check (captcha,
/// "verify it's you", "stay signed in?") themselves. The window closes when Microsoft redirects to the native-client address.
/// </summary>
internal static class OutlookSignIn
{
    /// <summary>The redirect address with the code, or null when the user closed the window.</summary>
    public static Task<Uri?> RunAsync(Uri authorizeUrl, string email, string? password, CancellationToken ct)
    {
        var done = new TaskCompletionSource<Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var profile = Path.Combine(Path.GetTempPath(), "LargoSDA-mail-" + Guid.NewGuid().ToString("N"));
            try
            {
                Application.EnableVisualStyles();
                using var form = new SignInForm(authorizeUrl, email, password, profile);
                using var registration = ct.Register(() =>
                {
                    try { form.BeginInvoke(new Action(form.Close)); } catch { /* window not open yet or already closed */ }
                });
                Application.Run(form);
                if (form.Failure is { } failure) done.TrySetException(new InvalidOperationException(failure));
                else done.TrySetResult(form.Result);
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
            finally
            {
                DeleteProfile(profile);
            }
        })
        { IsBackground = true, Name = "OutlookSignIn" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>Cookies of different mailboxes must never mix: the temporary profile is removed after sign-in.</summary>
    private static void DeleteProfile(string folder)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(500); // the WebView2 process may still be shutting down
            }
        }
    }

    private sealed class SignInForm : Form
    {
        private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
        private readonly Uri _url;
        private readonly string? _password;
        private readonly string _profile;

        public Uri? Result { get; private set; }
        public string? Failure { get; private set; }

        public SignInForm(Uri url, string email, string? password, string profile)
        {
            _url = url;
            _password = password;
            _profile = profile;

            Text = "Вход в почту " + email;
            Width = 520;
            Height = 720;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = true;
            BackColor = Drawing.Color.FromArgb(24, 24, 27);

            var hint = new Label
            {
                Dock = DockStyle.Top,
                Height = 52,
                Padding = new Padding(12, 8, 12, 6),
                ForeColor = Drawing.Color.FromArgb(212, 212, 216),
                BackColor = Drawing.Color.FromArgb(24, 24, 27),
                Text = "Пароль подставится сам. Нажмите «Войти» и пройдите проверки Microsoft (капча, подтверждение) вручную. "
                       + "Окно закроется само.",
            };
            Controls.Add(_web);
            Controls.Add(hint);

            Shown += async (_, _) => await InitAsync();
            FormClosed += (_, _) => _web.Dispose();
        }

        private async Task InitAsync()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, _profile);
                await _web.EnsureCoreWebView2Async(env);
                var core = _web.CoreWebView2;
                core.NavigationStarting += OnNavigationStarting;
                if (!string.IsNullOrEmpty(_password))
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(FillScript(_password));
                core.Navigate(_url.AbsoluteUri);
            }
            catch (Exception ex)
            {
                Failure = ex is WebView2RuntimeNotFoundException
                    ? "Не найден компонент Microsoft WebView2. Установите «WebView2 Runtime» с сайта Microsoft."
                    : "Не удалось открыть окно входа: " + ex.Message;
                Close();
            }
        }

        private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !MicrosoftOAuth.IsRedirect(uri)) return;
            e.Cancel = true;
            Result = uri;
            BeginInvoke(new Action(Close));
        }

        /// <summary>
        /// Fills the password field (native setter + input/change events, so React/Knockout see it) on Microsoft sign-in
        /// pages only; never presses the button. Runs on every page load and keeps looking, because the page switches steps without reloading.
        /// </summary>
        private static string FillScript(string password) => $$"""
            (function () {
              var pw = {{JsonSerializer.Serialize(password)}};
              var ok = /(^|\.)(login\.microsoftonline\.com|login\.live\.com|login\.microsoft\.com|account\.live\.com)$/i;
              if (window.top !== window || !ok.test(location.hostname)) return;
              var tries = 0;
              var timer = setInterval(function () {
                if (++tries > 1200) { clearInterval(timer); return; }
                var el = document.querySelector('input[name=passwd], input[type=password]');
                if (!el || el.dataset.largoFilled || el.offsetParent === null) return;
                var setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
                el.focus();
                setter.call(el, pw);
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
                el.dataset.largoFilled = '1';
              }, 400);
            })();
            """;
    }
}
