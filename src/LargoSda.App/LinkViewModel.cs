using System.Collections.ObjectModel;
using Avalonia.Media;
using LargoSda.Core;

namespace LargoSda.App;

public enum LinkStep { Choose, Credentials, EmailCode, Activation, Done, Batch, BatchRun }

public enum BatchState { Waiting, Working, Done, Failed }

/// <summary>One line of the batch queue with its own status.</summary>
public sealed class BatchRow(string login) : ObservableObject
{
    private string _status = "ждёт";
    private BatchState _state;

    public string Login { get; } = login;

    public string Status { get => _status; private set => Set(ref _status, value); }

    public BatchState State
    {
        get => _state;
        private set
        {
            if (Set(ref _state, value)) Raise(nameof(StatusBrush));
        }
    }

    // Цвет из палитры App.axaml для темы, которая сейчас стоит в Windows
    private static IBrush Themed(string key) =>
        Avalonia.Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var found) && found is IBrush brush
            ? brush
            : Brushes.Gray;

    public IBrush StatusBrush => State switch
    {
        BatchState.Done => Themed("Lamp"),
        BatchState.Failed => Themed("Danger"),
        BatchState.Working => Themed("Brand"),
        _ => Themed("TextMuted"),
    };

    public void Wait(string status) { State = BatchState.Waiting; Status = status; }
    public void Work(string status) { State = BatchState.Working; Status = status; }
    public void Finish(string status) { State = BatchState.Done; Status = status; }
    public void Fail(string status) { State = BatchState.Failed; Status = status; }
}

/// <summary>
/// Add-account wizard: choose (login+password, .maFile or a list) →
/// log in → (email code) → create authenticator, show R-code → activation code → done.
/// With an Outlook/Hotmail mailbox the email codes are fetched automatically; manual entry always stays available.
/// </summary>
public sealed class LinkViewModel(HttpClient http, SteamTime time, string folder, Action<LinkViewModel> onClose,
    MailCodeService? mail = null) : ObservableObject
{
    private const int BatchPauseSeconds = 30;

    private readonly SteamAuth _auth = new(http);
    private readonly AuthenticatorLinker _linker = new(http, time);

    private LinkStep _step = LinkStep.Choose;
    private string _login = "";
    private string _password = "";
    private bool _rememberPassword = true;
    private string _code = "";
    private string _error = "";
    private bool _busy;
    private string _revocationCode = "";
    private string _activationHint = "";
    private string _guardCode = "";

    private string _mailAddress = "";
    private string _mailPassword = "";
    private string _mailStatus = "";
    private bool _mailWaiting;
    private bool _mailActive;
    private DateTime _waitStartedUtc;
    private DateTimeOffset _loginStartedAt;
    private CancellationTokenSource? _waitCts;
    private readonly CancellationTokenSource _lifetime = new();

    private string _batchText = "";
    private string _batchSummary = "";
    private CancellationTokenSource? _batchCts;
    private int _batchAdded;

    private TaskCompletionSource<string>? _emailCode;
    private SteamTokens? _tokens;
    private PendingAuthenticator? _pending;

    public string? CreatedFile => _pending?.MaFile.FilePath;
    public string? LinkedAccountName => _pending?.MaFile.AccountName;

    /// <summary>Shown above the code cells, like Steam's own "Аккаунт: name".</summary>
    public string AccountLabel => LinkedAccountName ?? Login.Trim();

    public bool IsSms => _pending?.Channel == ActivationChannel.Sms;

    /// <summary>How many accounts the list run linked (the account list must reload when it is more than zero).</summary>
    public int BatchAdded => _batchAdded;

    public LinkStep Step
    {
        get => _step;
        private set
        {
            if (!Set(ref _step, value)) return;
            Raise(nameof(IsChoose), nameof(IsCredentials), nameof(IsEmailCode), nameof(IsActivation), nameof(IsDone),
                nameof(IsBatch), nameof(IsBatchRun), nameof(CanCancel), nameof(AccountLabel), nameof(IsSms), nameof(Title));
        }
    }

    public bool IsChoose => Step == LinkStep.Choose;
    public bool IsCredentials => Step == LinkStep.Credentials;
    public bool IsEmailCode => Step == LinkStep.EmailCode;
    public bool IsActivation => Step == LinkStep.Activation;
    public bool IsDone => Step == LinkStep.Done;
    public bool IsBatch => Step == LinkStep.Batch;
    public bool IsBatchRun => Step == LinkStep.BatchRun;

    public string Title => IsChoose ? "Добавить аккаунт" : IsBatch || IsBatchRun ? "Список аккаунтов" : "Привязка мобильного Guard";

    /// <summary>"Войти по логину и паролю" on the choice screen.</summary>
    public void ChooseLogin() => Step = LinkStep.Credentials;

    /// <summary>"Списком" on the choice screen.</summary>
    public void ChooseBatch() => Step = LinkStep.Batch;

    public bool CanCancel => Step != LinkStep.Done;

    public string Login { get => _login; set => Set(ref _login, value); }
    public string Password { get => _password; set => Set(ref _password, value); }
    public bool RememberPassword { get => _rememberPassword; set => Set(ref _rememberPassword, value); }
    public string Code { get => _code; set => Set(ref _code, value); }
    public string RevocationCode { get => _revocationCode; private set => Set(ref _revocationCode, value); }
    public string ActivationHint { get => _activationHint; private set => Set(ref _activationHint, value); }
    public string GuardCode { get => _guardCode; private set => Set(ref _guardCode, value); }

    // ---------- Mail (Outlook / Hotmail) ----------

    public bool MailAvailable => mail is not null;
    public bool MailUnavailable => !MailAvailable;
    public string MailUnavailableText => MailCodeService.UnavailableText;

    public string MailAddress { get => _mailAddress; set => Set(ref _mailAddress, value); }
    public string MailPassword { get => _mailPassword; set => Set(ref _mailPassword, value); }

    public string MailStatus
    {
        get => _mailStatus;
        private set
        {
            if (Set(ref _mailStatus, value)) Raise(nameof(HasMailStatus));
        }
    }

    public bool HasMailStatus => MailStatus.Length > 0;

    public bool MailWaiting
    {
        get => _mailWaiting;
        private set => Set(ref _mailWaiting, value);
    }

    // ---------- List mode ----------

    public string BatchText { get => _batchText; set => Set(ref _batchText, value); }
    public string BatchSummary { get => _batchSummary; private set => Set(ref _batchSummary, value); }
    public ObservableCollection<BatchRow> Rows { get; } = [];

    public string Error
    {
        get => _error;
        private set
        {
            if (Set(ref _error, value)) Raise(nameof(HasError));
        }
    }

    public bool HasError => Error.Length > 0;

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (Set(ref _busy, value)) Raise(nameof(NotBusy));
        }
    }

    public bool NotBusy => !Busy;

    public void Tick(long now)
    {
        if (_pending is not null && Step != LinkStep.BatchRun) GuardCode = _pending.MaFile.GenerateCode(now);
        if (MailWaiting)
        {
            var elapsed = DateTime.UtcNow - _waitStartedUtc;
            MailStatus = $"Жду письмо от Steam… {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
        }
    }

#if DEBUG
    /// <summary>Design preview without Steam: LARGO_SDA_PREVIEW_LINK=choose|email|activation|done|batch.</summary>
    internal void Preview(string step)
    {
        Login = "vx3138187";
        RevocationCode = "R76930";
        ActivationHint = "Введите код из письма Steam";
        if (step == "batch")
        {
            Rows.Add(new BatchRow("vx3138187"));
            Rows[0].Finish("готово");
            Rows.Add(new BatchRow("acc_two"));
            Rows[1].Work("жду письмо от Steam… 0:42");
            Rows.Add(new BatchRow("acc_three"));
            Rows.Add(new BatchRow("acc_four"));
            Rows[3].Fail("ошибка: Steam просит код из SMS");
        }
        if (step is "email" or "activation")
        {
            MailWaiting = true;
            MailStatus = "Жду письмо от Steam… 0:42";
        }
        Step = step switch
        {
            "choose" => LinkStep.Choose,
            "email" => LinkStep.EmailCode,
            "done" => LinkStep.Done,
            "batch" => LinkStep.BatchRun,
            _ => LinkStep.Activation,
        };
    }
#endif

    /// <summary>Main button of the current step.</summary>
    public async Task NextAsync()
    {
        if (Busy) return;
        switch (Step)
        {
            case LinkStep.Credentials:
                await StartAsync();
                break;
            case LinkStep.EmailCode:
                if (string.IsNullOrWhiteSpace(Code)) return;
                Busy = true;
                _waitCts?.Cancel(); // typed by hand: stop reading the mailbox
                MailWaiting = false;
                _emailCode?.TrySetResult(Code);
                break;
            case LinkStep.Activation:
                await FinalizeAsync();
                break;
            case LinkStep.Batch:
                await RunBatchAsync();
                break;
            case LinkStep.Done:
            case LinkStep.BatchRun:
                onClose(this);
                break;
        }
    }

    /// <summary>"Ввести вручную": stop waiting for the email and type the code.</summary>
    public void EnterManually()
    {
        _waitCts?.Cancel();
        MailWaiting = false;
        MailStatus = "Введите код вручную.";
    }

    public void Cancel()
    {
        if (Step == LinkStep.BatchRun && Busy)
        {
            _batchCts?.Cancel(); // the queue stops; the window stays to show the result
            BatchSummary = "Останавливаю…";
            return;
        }
        if (Busy && Step != LinkStep.EmailCode) return;

        _waitCts?.Cancel();
        _lifetime.Cancel();
        _emailCode?.TrySetCanceled();

        // Not activated yet: Guard is not enabled on the account, so the file is useless in the list.
        // Keep it aside (not deleted) in case Steam still finishes the activation.
        if (Step == LinkStep.Activation && _pending?.MaFile.FilePath is { } path && File.Exists(path))
        {
            File.Move(path, path + ".unfinished", overwrite: true);
            _pending = null;
        }
        onClose(this);
    }

    private async Task StartAsync()
    {
        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrEmpty(Password)) return;
        Error = "";
        MailStatus = "";
        Busy = true;
        try
        {
            await ConnectMailAsync();
            _loginStartedAt = DateTimeOffset.UtcNow;
            _tokens = await _auth.LoginAsync(Login.Trim(), Password, AskCodeAsync, _lifetime.Token);

            var addStarted = DateTimeOffset.UtcNow;
            _pending = await _linker.AddAsync(_tokens, folder, _lifetime.Token);
            if (MailAddress.Trim().Length > 0)
                MailStore.Shared.LinkAccount(_pending.MaFile.AccountName, MailAddress, MailPassword);

            RevocationCode = _pending.MaFile.RevocationCode ?? "";
            ActivationHint = _pending.Channel == ActivationChannel.Email
                ? "Введите код из письма Steam"
                : $"Введите код из SMS на номер {_pending.PhoneHint ?? "аккаунта"}";
            Code = "";
            Tick(time.Now);
            Step = LinkStep.Activation;

            if (_mailActive && _pending.Channel == ActivationChannel.Email)
                _ = AutoFillFromMailAsync(SteamMailKind.Authenticator, addStarted);
            else if (_mailActive)
                MailStatus = "Код придёт в SMS — введите его вручную.";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || _emailCode?.Task.IsCanceled == true)
        {
            // Wizard closed while waiting for the email code.
        }
        catch (Exception ex)
        {
            Step = LinkStep.Credentials;
            Error = MainViewModel.Describe(ex);
        }
        finally
        {
            Busy = false;
        }
    }

    private Task<string> AskCodeAsync(GuardCodeKind kind, string? error)
    {
        if (kind == GuardCodeKind.Device)
            throw new SteamApiException("На аккаунте уже включён мобильный Guard. Сначала удалите его (R-код), затем привяжите заново.");

        _emailCode = new TaskCompletionSource<string>();
        Code = "";
        Error = error ?? "";
        Busy = false;
        Step = LinkStep.EmailCode;

        if (_mailActive && error is null)
            _ = AutoFillFromMailAsync(SteamMailKind.Login, _loginStartedAt);
        else if (_mailActive)
            MailStatus = "Код из письма не подошёл — введите вручную.";
        return _emailCode.Task;
    }

    /// <summary>Signs in to the mailbox when one was entered and the feature is available; any failure falls back to manual codes.</summary>
    private async Task ConnectMailAsync()
    {
        _mailActive = false;
        var email = MailAddress.Trim();
        if (email.Length == 0) return;

        var provider = ImapHosts.ProviderFor(email);
        if (provider == MailProvider.Unknown)
        {
            MailStatus = MailCodeService.UnknownMailText;
            return;
        }
        if (mail is null || !mail.AvailableFor(email))
        {
            MailStatus = MailCodeService.UnavailableText;
            return;
        }

        MailStatus = "Открываю почту…";
        try
        {
            await mail.EnsureSignedInAsync(email, MailPassword, _lifetime.Token);
            _mailActive = true;
            MailStatus = "Почта подключена.";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Write($"Почта {email}: не подключена ({ex.GetType().Name}: {ex.Message})");
            MailStatus = "Почта не подключена: " + DescribeMail(ex) + " Коды введёте вручную.";
        }
    }

    /// <summary>Waits for the Steam code in the mailbox and types it in; on any trouble leaves the manual field.</summary>
    private async Task AutoFillFromMailAsync(SteamMailKind kind, DateTimeOffset since)
    {
        _waitCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _waitCts = cts;
        _waitStartedUtc = DateTime.UtcNow;
        MailWaiting = true;
        MailStatus = "Жду письмо от Steam… 0:00";
        var step = Step;
        try
        {
            var code = await mail!.WaitForCodeAsync(MailAddress, kind, since, cts.Token);
            if (!ReferenceEquals(cts, _waitCts) || cts.IsCancellationRequested || Step != step) return;

            MailWaiting = false;
            if (code is null)
            {
                MailStatus = "Письмо не пришло. Проверьте «Спам» и введите код вручную.";
                return;
            }
            MailStatus = "Код получен из письма.";
            Code = code;
            await NextAsync();
        }
        catch (OperationCanceledException)
        {
            // manual entry chosen, or the window was closed
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(cts, _waitCts)) return;
            AppLog.Write($"Почта {MailAddress}: чтение не удалось ({ex.GetType().Name}: {ex.Message})");
            MailWaiting = false;
            MailStatus = "Почта не отвечает: " + DescribeMail(ex) + " Введите код вручную.";
        }
    }

    internal static string DescribeMail(Exception ex) => ex switch
    {
        MicrosoftAuthException m => m.Message,
        ImapMailException i => i.Message,
        HttpRequestException or TaskCanceledException => "нет связи с Microsoft.",
        _ => ex.Message,
    };

    private async Task FinalizeAsync()
    {
        if (_pending is null || _tokens is null || string.IsNullOrWhiteSpace(Code)) return;
        Error = "";
        Busy = true;
        _waitCts?.Cancel(); // a code is being sent: no more waiting for the email
        MailWaiting = false;
        try
        {
            if (await _linker.FinalizeAsync(_pending, _tokens.AccessToken, Code))
            {
                MailStatus = "";
                Step = LinkStep.Done;
            }
            else
            {
                Error = "Код не подошёл. Проверьте и введите ещё раз.";
                Code = "";
            }
        }
        catch (Exception ex)
        {
            Error = MainViewModel.Describe(ex);
        }
        finally
        {
            Busy = false;
        }
    }

    // ---------- List mode ----------

    private async Task RunBatchAsync()
    {
        var lines = new List<(BatchRow Row, BatchLine? Line)>();
        foreach (var raw in BatchText.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var line = BatchLine.Parse(raw);
            var row = new BatchRow(line?.Login ?? raw.Trim().Split(':')[0]);
            if (line is null) row.Fail("не разобрал строку — нужен вид логин:пароль");
            lines.Add((row, line));
        }
        if (lines.Count == 0)
        {
            Error = "Вставьте строки вида логин:пароль или логин:пароль:почта:пароль почты — по одной в строке.";
            return;
        }

        Error = "";
        Rows.Clear();
        foreach (var (row, _) in lines) Rows.Add(row);
        _batchAdded = 0;
        _batchCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _batchCts.Token;
        Step = LinkStep.BatchRun;
        Busy = true;

        try
        {
            var first = true;
            foreach (var (row, line) in lines)
            {
                if (line is null) continue;
                if (ct.IsCancellationRequested)
                {
                    row.Wait("пропущен");
                    continue;
                }

                if (!first && !await PauseAsync(row, ct))
                {
                    row.Wait("пропущен");
                    continue;
                }
                first = false;

                try
                {
                    await LinkOneAsync(row, line, ct);
                }
                catch (OperationCanceledException)
                {
                    row.Fail("остановлено");
                }
                catch (Exception ex)
                {
                    AppLog.Write($"Список: {line.Login}: {ex.GetType().Name}: {ex.Message}");
                    row.Fail("ошибка: " + (ex is MicrosoftAuthException ? DescribeMail(ex) : MainViewModel.Describe(ex)));
                }
            }
        }
        finally
        {
            var done = Rows.Count(r => r.State == BatchState.Done);
            var failed = Rows.Count(r => r.State == BatchState.Failed);
            BatchSummary = $"Готово: {done}, с ошибкой: {failed}" + (ct.IsCancellationRequested ? " (очередь остановлена)" : "");
            Busy = false;
        }
    }

    /// <summary>30 seconds between accounts so Steam does not see a burst. False when cancelled.</summary>
    private static async Task<bool> PauseAsync(BatchRow row, CancellationToken ct)
    {
        for (var left = BatchPauseSeconds; left > 0; left--)
        {
            row.Wait($"ждёт, пауза {left} с");
            try
            {
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return true;
    }

    private async Task LinkOneAsync(BatchRow row, BatchLine line, CancellationToken ct)
    {
        // 1. Mailbox (optional).
        var email = line.Email?.Trim();
        var mailOk = false;
        var mailNote = "";
        if (!string.IsNullOrEmpty(email))
        {
            if (ImapHosts.ProviderFor(email) == MailProvider.Unknown) mailNote = "не знаю IMAP-сервер этой почты";
            else if (mail is null || !mail.AvailableFor(email)) mailNote = "чтение почты не настроено";
            else
            {
                row.Work("вход в почту… откроется окно почты");
                mail.CloseOtherWindows(email); // windows of the previous accounts are not needed any more
                try
                {
                    await mail.EnsureSignedInAsync(email, line.EmailPassword, ct);
                    mailOk = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Write($"Почта {email}: не подключена ({ex.GetType().Name}: {ex.Message})");
                    mailNote = "почта не подключена: " + DescribeMail(ex);
                }
            }
        }

        // 2. Steam login; the email code comes from the mailbox, a batch cannot ask a person.
        row.Work("вход в Steam");
        var loginStarted = DateTimeOffset.UtcNow;
        var tokens = await _auth.LoginAsync(line.Login, line.Password, async (kind, error) =>
        {
            if (kind == GuardCodeKind.Device)
                throw new SteamApiException("на аккаунте уже включён мобильный Guard");
            if (!mailOk)
                throw new SteamApiException("Steam просит код из письма, " + (mailNote.Length > 0 ? mailNote : "почта не указана"));
            if (error is not null)
                throw new SteamApiException("код из письма не подошёл");

            row.Work("жду письмо со входом…");
            return await mail!.WaitForCodeAsync(email!, SteamMailKind.Login, loginStarted, ct)
                   ?? throw new SteamApiException("письмо со входом не пришло");
        }, ct);

        // 3. Create the authenticator (maFile is saved at once).
        row.Work("привязка Guard");
        var addStarted = DateTimeOffset.UtcNow;
        var pending = await _linker.AddAsync(tokens, folder, ct);
        var name = pending.MaFile.AccountName;
        if (!string.IsNullOrEmpty(email)) MailStore.Shared.LinkAccount(name, email, line.EmailPassword);

        string? failure = null;
        if (pending.Channel != ActivationChannel.Email)
            failure = "код придёт по SMS — в списке так нельзя";
        else if (!mailOk)
            failure = "нужен код из письма, " + (mailNote.Length > 0 ? mailNote : "почта не указана");

        if (failure is null)
        {
            try
            {
                row.Work("жду письмо с кодом привязки…");
                var code = await mail!.WaitForCodeAsync(email!, SteamMailKind.Authenticator, addStarted, ct);
                if (code is null) failure = "письмо с кодом привязки не пришло";
                else
                {
                    row.Work("подтверждаю Guard");
                    if (!await _linker.FinalizeAsync(pending, tokens.AccessToken, code, ct))
                        failure = "Steam не принял код из письма";
                }
            }
            catch (OperationCanceledException)
            {
                failure = "остановлено";
            }
        }

        if (failure is not null)
        {
            // Not activated: Guard is not on yet. Keep the file aside, like in the single mode, and show the R-code.
            if (pending.MaFile.FilePath is { } path && File.Exists(path))
                File.Move(path, path + ".unfinished", overwrite: true);
            AppLog.Write($"Список: {name}: не привязан ({failure}); файл сохранён как .unfinished");
            row.Fail($"{failure}. R-код: {pending.MaFile.RevocationCode}");
            return;
        }

        PasswordStore.Load(folder).Set(name, line.Password);
        _batchAdded++;
        row.Finish("готово");
    }
}
