using System.Text.Json;

namespace LargoSda.App;

/// <summary>
/// All page scripts for the Outlook-in-a-window path, in one place. They run inside WebView2 and talk to the app
/// with window.chrome.webview.postMessage(JSON). Outlook's markup changes often, so every lookup has several variants
/// and a failure is silent: manual code entry always stays available.
/// </summary>
internal static class OutlookScripts
{
    /// <summary>Straight to the Microsoft sign-in page with the address filled in (nlp=1 skips the Outlook landing page);
    /// when the profile is already signed in, Outlook opens the mailbox.</summary>
    public const string InboxUrl = "https://outlook.live.com/mail/0/";

    public const string JunkUrl = "https://outlook.live.com/mail/0/junkemail";

    public static string StartUrl(string email) => "https://outlook.live.com/owa/?nlp=1&login_hint=" + Uri.EscapeDataString(email);

    /// <summary>Calls from the app (via ExecuteScriptAsync) into the scan script.</summary>
    public const string CallList = "window.__largoList && window.__largoList()";
    public const string CallRead = "window.__largoRead && window.__largoRead()";
    public static string CallGo(string view) => $"window.__largoGo && window.__largoGo({JsonSerializer.Serialize(view)})";
    public static string CallOpen(string key) => $"window.__largoOpen && window.__largoOpen({JsonSerializer.Serialize(key)})";

    /// <summary>
    /// Sign-in pages of Microsoft only: types the address, presses "Next", types the password, presses "Sign in".
    /// Each field and button is used once per page load, so a wrong password cannot make it loop.
    /// Captcha, "verify it's you", "stay signed in?" and "add a phone" are left to the person.
    /// </summary>
    public static string Login(string email, string? password) => $$"""
        (function () {
          var email = {{JsonSerializer.Serialize(email)}};
          var pw = {{JsonSerializer.Serialize(password ?? "")}};
          var hostOk = /(^|\.)(login\.live\.com|login\.microsoftonline\.com|login\.microsoft\.com)$/i;
          if (!hostOk.test(location.hostname)) return;
          // Passkey offer: creating a key is refused at once, Microsoft then goes on without it. credentials.get stays as is.
          try {
            if (navigator.credentials && navigator.credentials.create) {
              navigator.credentials.create = function () {
                return Promise.reject(new DOMException('The operation either timed out or was not allowed.', 'NotAllowedError'));
              };
            }
          } catch (e) {}
          if (window.top !== window) return;
          var skipText = /^(пропустить|не сейчас|skip for now|not now|maybe later|skip)$/i;
          var passkeyPage = /(ключ доступа|ключа доступа|passkey|windows hello|ускорьте вход|sign in faster|faster sign)/i;
          var done = {};
          var tries = 0;
          function visible(el) { return !!el && el.offsetParent !== null && !el.disabled; }
          function setValue(el, value) {
            var setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
            el.focus();
            setter.call(el, value);
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
          }
          function submitButton() {
            var b = document.querySelector('#idSIButton9, input[type="submit"], button[type="submit"]');
            return visible(b) ? b : null;
          }
          var timer = setInterval(function () {
            if (++tries > 1200) { clearInterval(timer); return; }
            var pwEl = document.querySelector('input[name="passwd"], input[type="password"]');
            var emEl = document.querySelector('input[name="loginfmt"], input[type="email"]');
            // The passkey / Windows Hello offer screen: press only the skip button, once per page.
            if (!done.skip && document.body && passkeyPage.test(document.body.innerText || '')) {
              var cands = document.querySelectorAll('button, a, [role="button"], input[type="button"], input[type="submit"]');
              for (var c = 0; c < cands.length; c++) {
                var label = (cands[c].innerText || cands[c].value || cands[c].getAttribute('aria-label') || '').trim();
                if (visible(cands[c]) && skipText.test(label)) { done.skip = 1; cands[c].click(); return; }
              }
            }
            if (visible(pwEl)) {
              if (!done.pw) {
                if (!pw) { done.pw = done.submit = 1; return; }
                setValue(pwEl, pw); done.pw = Date.now();
              } else if (!done.submit && Date.now() - done.pw > 400) {
                var b = submitButton();
                if (b) { done.submit = 1; b.click(); }
              }
              return;
            }
            if (visible(emEl)) {
              if (!done.em) {
                if (!emEl.value) setValue(emEl, email);
                done.em = Date.now();
              } else if (!done.next && Date.now() - done.em > 400) {
                var n = submitButton();
                if (n) { done.next = 1; n.click(); }
              }
            }
          }, 500);
        })();
        """;

    /// <summary>
    /// Outlook on the web only: lists the rows of the message list, opens one on request and reads the reading pane.
    /// Nothing runs by itself; the app calls the three functions.
    /// </summary>
    /// <summary>
    /// Outlook on the web: removes what gets in the way. Cookie/ads consent — always "Reject" (the most private choice);
    /// Outlook's offers (Microsoft 365, the app, ad-free) — their own close button; "open email links" handler requests — ignored.
    /// Only buttons with these exact texts, inside a dialog/callout; nothing else is clicked.
    /// </summary>
    public const string Tidy = """
        (function () {
          if (window.top !== window) return;
          if (!/(^|\.)outlook\.(live|office|office365)\.com$/i.test(location.hostname)) return;
          try { navigator.registerProtocolHandler = function () {}; } catch (e) {}
          var REJECT = /^(reject|reject all|отклонить|отклонить все|отказаться)$/i;
          var CONSENT = /(third parties|третьи лица|сторонн|cookies|файлы cookie|personaliz|персонализ)/i;
          var PROMO = /(microsoft 365|premium|ad-free|без рекламы|get the app|приложение outlook|outlook app|new outlook|новый outlook|upgrade|улучшить)/i;
          var CLOSE = /^(close|закрыть|dismiss|not now|не сейчас|no thanks|нет, спасибо|maybe later|позже)$/i;
          var done = new WeakSet();
          function text(el) { return (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim(); }
          function label(b) { return (b.getAttribute('aria-label') || text(b) || b.getAttribute('title') || '').trim(); }
          function visible(el) { return !!el && el.offsetParent !== null; }
          function boxes() {
            return Array.prototype.slice.call(document.querySelectorAll('[role="dialog"], [role="alertdialog"], [aria-modal="true"], .ms-Callout, .ms-TeachingBubble'));
          }
          function sweep() {
            boxes().forEach(function (box) {
              if (done.has(box) || !visible(box)) return;
              var t = text(box);
              var buttons = Array.prototype.slice.call(box.querySelectorAll('button, [role="button"]')).filter(visible);
              var pick = null;
              if (CONSENT.test(t)) pick = buttons.filter(function (b) { return REJECT.test(label(b)); })[0];
              else if (PROMO.test(t)) pick = buttons.filter(function (b) { return CLOSE.test(label(b)); })[0];
              if (pick) { done.add(box); pick.click(); }
            });
          }
          setInterval(sweep, 1500);
        })();
        """;

    public const string Scan = """
        (function () {
          if (window.top !== window) return;
          if (!/(^|\.)outlook\.(live|office|office365)\.com$/i.test(location.hostname)) return;
          function post(o) { try { window.chrome.webview.postMessage(JSON.stringify(o)); } catch (e) {} }
          function rowsOf() {
            var sels = ['[role="listbox"] [role="option"]', 'div[role="option"][data-convid]', '[data-convid]', '[role="option"]'];
            for (var i = 0; i < sels.length; i++) {
              var n = document.querySelectorAll(sels[i]);
              if (n.length) return Array.prototype.slice.call(n);
            }
            return [];
          }
          function labelOf(r) {
            return (r.getAttribute('aria-label') || r.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 300);
          }
          function keyOf(r) {
            var k = r.getAttribute('data-convid') || r.getAttribute('data-item-id') || r.getAttribute('data-unique-id') || r.id;
            if (k) return k;
            return labelOf(r).replace(/^(unread|непрочитан\S*)\s+/i, '').slice(0, 160);
          }
          var FOCUSED = /^\s*(focused|отсортированн)/i, OTHER = /^\s*(other|другие)/i;
          function tabsOf() {
            var res = { focused: null, other: null };
            var tabs = document.querySelectorAll('[role="tab"]');
            for (var i = 0; i < tabs.length; i++) {
              var t = (tabs[i].innerText || tabs[i].getAttribute('aria-label') || '').trim();
              if (FOCUSED.test(t)) res.focused = tabs[i];
              else if (OTHER.test(t)) res.other = tabs[i];
            }
            return res;
          }
          function clickEl(el) {
            ['mousedown', 'mouseup', 'click'].forEach(function (t) {
              el.dispatchEvent(new MouseEvent(t, { bubbles: true, cancelable: true, view: window }));
            });
          }
          function currentView(tabs) {
            if (/\/junkemail/i.test(location.pathname)) return 'junk';
            if (!tabs.focused && !tabs.other) return 'inbox';
            if (tabs.other && tabs.other.getAttribute('aria-selected') === 'true') return 'other';
            return 'focused';
          }
          function folderItem(re) {
            var items = document.querySelectorAll('[role="treeitem"]');
            for (var i = 0; i < items.length; i++) {
              var t = (items[i].getAttribute('aria-label') || items[i].innerText || '').trim();
              if (re.test(t)) return items[i];
            }
            return null;
          }
          window.__largoList = function () {
            var rows = rowsOf().slice(0, 30);
            var has = !!document.querySelector('[role="listbox"], [data-convid]');
            var tabs = tabsOf();
            post({ type: 'list', hasList: has, view: currentView(tabs), hasTabs: !!(tabs.focused || tabs.other),
                   items: rows.map(function (r) { return { key: keyOf(r), label: labelOf(r) }; }) });
          };
          // Switches the view; 'ok' when something was clicked, 'no' when there is nothing to click (the app then navigates by address).
          window.__largoGo = function (view) {
            var tabs = tabsOf();
            if (view === 'junk') {
              var j = folderItem(/(junk|нежелательн|spam|спам)/i);
              if (!j) return 'no';
              clickEl(j); return 'ok';
            }
            if (/\/junkemail/i.test(location.pathname)) {
              var inb = folderItem(/^(inbox|входящие)/i);
              if (!inb) return 'no';
              clickEl(inb); return 'ok';
            }
            var tab = view === 'other' ? tabs.other : view === 'focused' ? tabs.focused : null;
            if (!tab) return view === 'inbox' ? 'ok' : 'no';
            if (tab.getAttribute('aria-selected') !== 'true') clickEl(tab);
            return 'ok';
          };
          window.__largoOpen = function (key) {
            var rows = rowsOf();
            for (var i = 0; i < rows.length; i++) {
              if (keyOf(rows[i]) !== key) continue;
              rows[i].scrollIntoView({ block: 'nearest' });
              ['mousedown', 'mouseup', 'click'].forEach(function (t) {
                rows[i].dispatchEvent(new MouseEvent(t, { bubbles: true, cancelable: true, view: window }));
              });
              return true;
            }
            return false;
          };
          // Открытое письмо. Панель навигации и список писем — не письмо (раньше брался заголовок «Navigation pane»).
          // Письмо грузится не сразу: ждём его тело до 8 секунд, потом отдаём что есть.
          function notNav(el) {
            for (var n = el; n; n = n.parentElement) {
              var l = (n.getAttribute && n.getAttribute('aria-label')) || '';
              if (/navigation|навигац|message list|список сообщений|folder|папк/i.test(l)) return false;
              if (n.getAttribute && (n.getAttribute('role') === 'navigation' || n.getAttribute('role') === 'listbox' || n.getAttribute('role') === 'tree')) return false;
            }
            return true;
          }
          function pick(sels, minLen) {
            for (var i = 0; i < sels.length; i++) {
              var list = document.querySelectorAll(sels[i]);
              for (var j = 0; j < list.length; j++) {
                var el = list[j];
                if (el.offsetParent !== null && notNav(el) && (el.innerText || '').trim().length >= minLen) return el;
              }
            }
            return null;
          }
          var BODY = ['[aria-label*="Message body" i]', '[aria-label*="Тело сообщения" i]', '[aria-label*="Текст сообщения" i]',
                      '#ReadingPaneContainerId [role="document"]', '[aria-label*="Reading pane" i] [role="document"]',
                      '[aria-label*="Область чтения" i] [role="document"]', '[role="main"] [role="document"]', '[role="document"]'];
          var PANE = ['#ReadingPaneContainerId', '[aria-label*="Reading pane" i]', '[aria-label*="Область чтения" i]'];
          var SUBJECT = ['#ReadingPaneContainerId [role="heading"]', '[aria-label*="Reading pane" i] [role="heading"]',
                         '[aria-label*="Область чтения" i] [role="heading"]', '[role="main"] [role="heading"]'];
          window.__largoRead = function () {
            var tries = 0;
            (function attempt() {
              var el = pick(BODY, 5);
              if (!el && ++tries < 16) { setTimeout(attempt, 500); return; }
              if (!el) el = pick(PANE, 5);
              var head = pick(SUBJECT, 2);
              var sel = document.querySelector('[role="option"][aria-selected="true"], [data-convid][aria-selected="true"]');
              post({ type: 'message', key: sel ? keyOf(sel) : null, subject: head ? head.innerText : '',
                     body: el ? el.innerHTML.slice(0, 300000) : '' });
            })();
          };
        })();
        """;
}
