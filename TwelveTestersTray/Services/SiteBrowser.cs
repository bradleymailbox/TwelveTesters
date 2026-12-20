using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using System.Windows.Interop;

namespace TwelveTestersTray.Services;

/// <summary>Site automation hosted by a controller on a never-shown native window.</summary>
public sealed class SiteBrowser : IDisposable
{
    public const string Base = "https://www.twelvetesters.com";
    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    readonly SemaphoreSlim busy = new(1, 1);
    /// <summary>Sessions whose Play package couldn't be found, and when (not retried for a few hours).</summary>
    readonly Dictionary<string, DateTime> unresolved = new();
    readonly HashSet<string> linksTried = new();
    private sealed record SessionLinks(string? Group, string? OptIn, string? Play);
    private Task<CoreWebView2Environment>? environmentTask;
    public Task<CoreWebView2Environment> EnvironmentTask => environmentTask ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.Dir, "WebView2"));
    private HwndSource? host;
    private CoreWebView2Controller? controller;
    private CoreWebView2 core = null!;
    private Task? initialization;
    private bool disposed;
    public bool IsSignInOpen { get; set; }
    public Task InitAsync()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (initialization?.IsFaulted == true || initialization?.IsCanceled == true)
        {
            controller?.Close();
            controller = null;
            host?.Dispose();
            host = null;
            if (environmentTask?.IsFaulted == true || environmentTask?.IsCanceled == true) environmentTask = null;
            initialization = null;
        }
        return initialization ??= InitializeAsync();
    }
    private async Task InitializeAsync()
    {
        var environment = await EnvironmentTask;
        if (disposed) throw new ObjectDisposedException(nameof(SiteBrowser));
        // Must count as visible or WebView2 suspends rendering and the client-side site never fills in (0 sessions).
        // Like the old form: a real popup parked far off-screen, hidden from the taskbar, never activated.
        host = new HwndSource(new HwndSourceParameters("Twelve Testers site browser")
        {
            Width = 1500, Height = 950, PositionX = -30000, PositionY = -30000,
            WindowStyle = unchecked((int)0x90000000),           // WS_POPUP | WS_VISIBLE
            ExtendedWindowStyle = 0x00000080 | 0x08000000        // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        });
        var created = await environment.CreateCoreWebView2ControllerAsync(host.Handle);
        if (disposed) { created.Close(); throw new ObjectDisposedException(nameof(SiteBrowser)); }
        controller = created;
        controller.Bounds = new System.Drawing.Rectangle(0, 0, 1500, 950);
        controller.IsVisible = true;
        core = controller.CoreWebView2;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.ScriptDialogOpening += (_, e) => { if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload) e.Accept(); };
    }
    public void Dispose()
    {
        disposed = true;
        controller?.Close();
        host?.Dispose();
    }
    // ---------------------------------------------------------------- scraping

    /// <param name="getLogin">Returns saved credentials to auto-sign-in with, or null to skip.</param>
    /// <param name="packageCache">Session URL → package; read and filled in here.</param>
    public async Task<Snapshot> ScrapeAsync(Func<(string Email, string Password)?> getLogin,
                                            Dictionary<string, string> packageCache,
                                            Dictionary<string, SessionMeta> metaCache)
    {
        await InitAsync();
        var snap = new Snapshot { At = DateTime.Now };
        await busy.WaitAsync();
        try
        {
            var dash = await LoadDashboardAsync();
            if (dash == null || !dash.LoggedIn)
            {
                var creds = getLogin();
                if (creds == null) return snap;

                snap.LoginError = await LoginAsync(creds.Value.Email, creds.Value.Password);
                if (snap.LoginError != null) return snap;

                dash = await LoadDashboardAsync();
                if (dash == null || !dash.LoggedIn)
                {
                    Log.Write("Login: accepted, but /dashboard still not signed in. URL now: " + core.Source);
                    snap.LoginError = "Logged in, but the dashboard still asks to sign in (email verification needed?).";
                    return snap;
                }
                Log.Write("Login: success, dashboard loaded");
            }

            snap.SignedIn = true;
            snap.Credits = dash.Credits;
            snap.DueToday = dash.DueToday ?? 0;
            snap.FeedbackIn = dash.FeedbackIn ?? 0;

            if (await LoadAsync("/dashboard/sessions") == "ready")
            {
                snap.Sessions = await EvalAsync<List<SessionInfo>>(SessionsJs) ?? new();
                var list = await EvalAsync<CheckinList>(SessionsCheckinJs);
                snap.SiteCheckinDue = list?.Due.ToHashSet() ?? new();
                snap.SiteCheckinDone = list?.Done.ToHashSet() ?? new();
                snap.CheckinsDue = snap.SiteCheckinDue.Count;
            }

            // Work out which Play package each session is for (needed for phone checks).
            // Each uncached session costs several seconds, so a scrape only spends a limited time on them
            // (the rest are picked up by later checks) and ones that came up empty aren't retried for a while.
            var budget = System.Diagnostics.Stopwatch.StartNew();
            foreach (var x in snap.Sessions)
            {
                if (packageCache.TryGetValue(x.Url, out var cached)) x.Package = cached;
                if (metaCache.TryGetValue(x.Url, out var meta))
                {
                    x.MyApp = meta.MyApp; x.MyIcon = meta.MyIcon;
                    x.GroupUrl = meta.GroupUrl; x.OptInUrl = meta.OptInUrl ?? x.OptInUrl; x.PlayUrl = meta.PlayUrl ?? x.PlayUrl;
                }
                var linksRead = metaCache.TryGetValue(x.Url, out var cachedMeta) && cachedMeta.GroupUrl != null;
                if (x.Package != null && metaCache.ContainsKey(x.Url) && (linksRead || linksTried.Contains(x.Url))) continue;
                if (unresolved.TryGetValue(x.Url, out var failedAt) && DateTime.Now - failedAt < TimeSpan.FromHours(6)) continue;
                if (budget.Elapsed > TimeSpan.FromSeconds(45)) { Log.Write("Package lookup: time budget used, the rest wait for the next check"); break; }
                if (!Uri.TryCreate(x.Url, UriKind.Absolute, out var u)) continue;
                if (await LoadAsync(u.AbsolutePath) != "ready") continue;
                // Your own app in this swap ("YOUR APP" on the session page) — read once, then cached.
                for (var attempt = 0; attempt < 6 && !metaCache.ContainsKey(x.Url); attempt++)
                {
                    if (attempt > 0) await Task.Delay(500);
                    var found = await EvalAsync<SessionMeta?>(MetaJs);
                    if (found != null && !string.IsNullOrEmpty(found.MyApp)) { metaCache[x.Url] = found; x.MyApp = found.MyApp; x.MyIcon = found.MyIcon; }
                }
                // The text can be settled before the "Copy link" handlers are attached, so retry for a few seconds.
                // The Play links are often behind a toggle (see ShowJoinLinksJs). Once it has opened, its label
                // becomes "Hide … links", so pressing it on each try never closes it again.
                // (Don't fall back to /dashboard/check-in/today?start=…: it shows whichever app is due, not this one.)
                for (var attempt = 0; attempt < 8 && string.IsNullOrEmpty(x.Package); attempt++)
                {
                    if (attempt > 0) await Task.Delay(700);
                    x.Package = await EvalAsync<string?>(PackageJs);
                    if (string.IsNullOrEmpty(x.Package) && attempt >= 1) await EvalAsync<bool>(ShowJoinLinksJs);
                }
                // The links Twelve Testers provides: read from the "Copy link" buttons only (nothing is pressed that
                // changes the session's progress). Tried once per run; the "Show join links" toggle reveals them.
                if (linksTried.Add(x.Url) && !linksRead)
                {
                    SessionLinks? links = null;
                    for (var attempt = 0; attempt < 5 && links?.Group == null; attempt++)
                    {
                        if (attempt > 0) await Task.Delay(600);
                        links = await EvalAsync<SessionLinks>(LinksJs);
                        if (links?.Group == null) await EvalAsync<bool>(ShowJoinLinksJs);
                    }
                    if (links != null && (links.Group != null || links.OptIn != null || links.Play != null))
                    {
                        var m = metaCache.TryGetValue(x.Url, out var existing) ? existing : (metaCache[x.Url] = new SessionMeta { MyApp = x.MyApp, MyIcon = x.MyIcon });
                        m.GroupUrl = links.Group; m.OptInUrl = links.OptIn ?? m.OptInUrl; m.PlayUrl = links.Play ?? m.PlayUrl;
                        x.GroupUrl = m.GroupUrl; x.OptInUrl = m.OptInUrl ?? x.OptInUrl; x.PlayUrl = m.PlayUrl ?? x.PlayUrl;
                    }
                    Log.Write($"Session {x.App}: links group={(x.GroupUrl != null)} optin={links?.OptIn != null} play={links?.Play != null}");
                }
                if (!string.IsNullOrEmpty(x.Package)) { packageCache[x.Url] = x.Package!; unresolved.Remove(x.Url); }
                else unresolved[x.Url] = DateTime.Now;
                Log.Write($"Session {x.App}: package {x.Package ?? "(not found)"}");
            }

            if (await LoadAsync("/dashboard/requests") == "ready")
                snap.Requests = await EvalAsync<List<RequestInfo>>(RequestsJs) ?? new();

            return snap;
        }
        finally
        {
            // Park on a blank page so the site isn't kept open (and polling) in the background.
            if (!IsSignInOpen) core?.Navigate("about:blank");
            busy.Release();
        }
    }

    // ---------------------------------------------------------------- feedback

    /// <summary>
    /// Fills in and submits the site's "submit report" form for one app, including screenshots.
    /// Returns null on success, else an error message.
    /// </summary>
    public async Task<string?> SubmitFeedbackAsync(SessionInfo session, FeedbackDraft d)
    {
        await InitAsync();
        if (IsSignInOpen) return "Close the sign-in window first.";
        await busy.WaitAsync();
        try
        {
            var path = new Uri(session.FeedbackUrl).AbsolutePath;
            if (await LoadAsync(path) == "login") return "Not signed in to Twelve Testers.";

            int before = await EvalAsync<int>(ReportCountJs);
            Log.Write($"Feedback: submitting to {session.App} ({d.Files.Count} screenshots), reports before: {before}");

            var files = d.Files.Select(f => new
            {
                name = Path.GetFileName(f),
                type = Path.GetExtension(f).ToLowerInvariant() switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png"
                },
                b64 = Convert.ToBase64String(File.ReadAllBytes(f))
            }).ToList();
            var data = JsonSerializer.Serialize(new
            {
                type = d.Type, severity = d.Severity, title = d.Title, description = d.Description, files
            });

            await core.ExecuteScriptAsync(FeedbackFillJs.Replace("__DATA__", data));

            ApiLoginResult? res = null; // same {ok, message} shape
            for (int i = 0; i < 80 && res == null; i++)
            {
                await Task.Delay(250);
                res = await EvalAsync<ApiLoginResult>("window.__ttFb ? { status: 0, ok: window.__ttFb.ok, message: window.__ttFb.msg } : null");
            }
            if (res == null) return "The feedback form didn't respond.";
            if (!res.Ok) { Log.Write("Feedback: " + res.Message); return res.Message; }

            // Wait for the site to save it (screenshots upload on save).
            for (int i = 0; i < 90; i++)
            {
                await Task.Delay(1000);
                int now = await EvalAsync<int>(ReportCountJs);
                if (now > before)
                {
                    Log.Write($"Feedback: saved ({now} reports now)");
                    return null;
                }
                var err = await EvalAsync<string>(FormErrorJs);
                if (!string.IsNullOrWhiteSpace(err))
                {
                    Log.Write("Feedback: site error: " + err);
                    return "The site said: " + err;
                }
            }
            return "Timed out waiting for the report to save — check the app's feedback page before resending.";
        }
        finally
        {
            if (!IsSignInOpen) core?.Navigate("about:blank");
            busy.Release();
        }
    }

    // ------------------------------------------------------- install check-in

    /// <summary>True between a successful "Check screenshot" and Confirm/Cancel (the browser is held).</summary>
    public bool CheckinHeld { get; private set; }

    /// <summary>
    /// Day 1 install check-in, part 1: on the session page press "I joined the test" (only if
    /// <paramref name="pressJoined"/>), then "I installed it — upload screenshot", attach the screenshot
    /// and press "Check screenshot". Returns the site's verdict. Nothing is final until
    /// <see cref="ConfirmInstallCheckinAsync"/>; call <see cref="CancelInstallCheckin"/> otherwise.
    /// </summary>
    public async Task<InstallCheckResult> BeginInstallCheckinAsync(SessionInfo session, string file,
                                                                   DateTime capturedAt, bool pressJoined)
    {
        await InitAsync();
        if (IsSignInOpen) return new() { Message = "Close the sign-in window first." };
        if (CheckinHeld) CancelInstallCheckin();
        await busy.WaitAsync();
        bool keep = false;
        try
        {
            if (await LoadAsync(new Uri(session.Url).AbsolutePath) == "login")
                return new() { Message = "Not signed in to Twelve Testers." };

            Log.Write($"Install check-in: {session.App}, file {Path.GetFileName(file)} captured {capturedAt:HH:mm:ss}, pressJoined={pressJoined}");
            var data = JsonSerializer.Serialize(new
            {
                name = Path.GetFileName(file),
                type = Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png",
                b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(file)),
                // The site's freshness check reads the file's timestamp: use the real capture time.
                lastModified = new DateTimeOffset(capturedAt).ToUnixTimeMilliseconds(),
                pressJoined
            });
            await core.ExecuteScriptAsync(InstallCheckinJs.Replace("__DATA__", data));

            InstallCheckResult? res = null;
            for (int i = 0; i < 360 && res == null; i++) // up to 90 s (upload + server-side check)
            {
                await Task.Delay(250);
                res = await EvalAsync<InstallCheckResult>("window.__ttIc || null");
            }
            res ??= new() { Message = "The session page didn't respond in time." };
            Log.Write($"Install check-in: ok={res.Ok} stage={res.Stage} confidence={res.Confidence} canConfirm={res.CanConfirm} msg={res.Message}");
            keep = res.CanConfirm;
            return res;
        }
        catch (Exception ex)
        {
            Log.Write("Install check-in failed: " + ex);
            return new() { Message = ex.Message };
        }
        finally
        {
            if (keep) CheckinHeld = true; // hold the page (and the browser) until Confirm/Cancel
            else
            {
                if (!IsSignInOpen) core?.Navigate("about:blank");
                busy.Release();
            }
        }
    }

    /// <summary>
    /// Daily check-in, using the same requests the check-in page makes: start it (the site's 10-minute
    /// timer), run <paramref name="capture"/>, upload the screenshot, then submit it. The page's text isn't used: it also shows the partner's "Checked in today".
    /// </summary>
    public async Task<InstallCheckResult> BeginDailyCheckinAsync(SessionInfo session,
        Func<Task<(string? File, DateTime At, string? Error)>> capture)
    {
        await InitAsync();
        if (IsSignInOpen) return new() { Message = "Close the sign-in window first." };
        if (CheckinHeld) CancelInstallCheckin();
        await busy.WaitAsync();
        try
        {
            if (await LoadAsync("/dashboard/check-in/today?start=" + session.Id) == "login")
                return new() { Message = "Not signed in to Twelve Testers." };

            var id = JsonSerializer.Serialize(session.Id);
            var res = await RunDailyAsync(DailyStartJs.Replace("__SUBMIT__", SubmitReviewJs).Replace("__ID__", id));
            Log.Write($"Daily check-in: {session.App}, start ok={res.Ok} stage={res.Stage} msg={res.Message}");
            if (!res.Ok || res.Stage == "done") return res;
            var checkinId = res.Details;

            var (file, at, err) = await capture(); // the 10-minute timer is running now
            if (err != null || file == null) return new() { Message = err ?? "No screenshot was taken." };

            var data = JsonSerializer.Serialize(new
            {
                sessionId = session.Id,
                checkinId,
                name = Path.GetFileName(file),
                type = Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png",
                b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(file)),
                lastModified = new DateTimeOffset(at).ToUnixTimeMilliseconds()
            });
            res = await RunDailyAsync(DailyUploadJs.Replace("__SUBMIT__", SubmitReviewJs).Replace("__DATA__", data));
            Log.Write($"Daily check-in: ok={res.Ok} stage={res.Stage} confidence={res.Confidence} msg={res.Message}");
            return res;
        }
        catch (Exception ex)
        {
            Log.Write("Daily check-in failed: " + ex);
            return new() { Message = ex.Message };
        }
        finally
        {
            if (!IsSignInOpen) core?.Navigate("about:blank");
            busy.Release();
        }
    }

    async Task<InstallCheckResult> RunDailyAsync(string js)
    {
        await core.ExecuteScriptAsync(js);
        for (int i = 0; i < 360; i++) // up to 90 s (upload + server-side check)
        {
            await Task.Delay(250);
            var res = await EvalAsync<InstallCheckResult>("window.__ttDc || null");
            if (res != null) return res;
        }
        return new() { Message = "The site didn't respond in time — check the check-in page before retrying." };
    }

    /// <summary>Part 2: press "Confirm check-in" and wait for "Done today". Null on success, else an error.</summary>
    public async Task<string?> ConfirmInstallCheckinAsync()
    {
        await InitAsync();
        if (!CheckinHeld) return "Nothing to confirm — run the screenshot check again.";
        Confirming = true;
        try
        {
            await core.ExecuteScriptAsync(ConfirmCheckinJs);
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(500);
                var state = await EvalAsync<string>(CheckinStateJs);
                if (state == "done") { Log.Write("Install check-in: confirmed (Done today)"); return null; }
                if (state != null && state.StartsWith("error:")) return "The site said: " + state[6..];
            }
            return "Didn't see \"Done today\" — open the session page to check before trying again.";
        }
        catch (Exception ex) { return ex.Message; }
        finally { Confirming = false; ReleaseCheckin(); }
    }

    /// <summary>True while a confirm runs (it continues in the background; leaving the page must not cancel it).</summary>
    public bool Confirming { get; private set; }

    /// <summary>Leave without confirming (the unconfirmed upload is simply discarded).</summary>
    public void CancelInstallCheckin()
    {
        if (!CheckinHeld || Confirming) return;
        Log.Write("Install check-in: cancelled before confirming");
        ReleaseCheckin();
    }

    void ReleaseCheckin()
    {
        if (!CheckinHeld) return;
        CheckinHeld = false;
        if (!IsSignInOpen) core?.Navigate("about:blank");
        busy.Release();
    }

    async Task<DashboardInfo?> LoadDashboardAsync()
    {
        if (await LoadAsync("/dashboard") == "login") return null;
        return await EvalAsync<DashboardInfo>(DashboardJs);
    }

    /// <summary>
    /// Signs in the same way the site's own login page does: POST JSON {email, password}
    /// to /api/auth/login from the site's origin so the session cookie is stored.
    /// Falls back to filling in the form if that endpoint isn't there.
    /// Returns null on success, else an error message.
    /// </summary>
    async Task<string?> LoginAsync(string email, string password)
    {
        await NavigateAsync("/login");
        Log.Write("Login: posting to /api/auth/login");

        var start = ApiLoginJs
            .Replace("__EMAIL__", JsonSerializer.Serialize(email))
            .Replace("__PASS__", JsonSerializer.Serialize(password));
        await core.ExecuteScriptAsync(start);

        ApiLoginResult? res = null;
        for (int i = 0; i < 60 && res == null; i++)
        {
            await Task.Delay(250);
            res = await EvalAsync<ApiLoginResult>("window.__ttLogin || null");
        }

        if (res == null)
        {
            Log.Write("Login: no response from /api/auth/login after 15s");
            return "No response from the Twelve Testers login (timed out).";
        }

        Log.Write($"Login: HTTP {res.Status}, message: {res.Message}");
        if (res.Ok) return null;
        if (res.Status == 404 || res.Status == 405) return await LoginViaFormAsync(email, password);
        if (res.Status == 0) return "Couldn't reach Twelve Testers: " + res.Message;

        return string.IsNullOrWhiteSpace(res.Message)
            ? $"Login rejected (HTTP {res.Status}) — check your email and password."
            : $"Login rejected: {res.Message}";
    }

    async Task<string?> LoginViaFormAsync(string email, string password)
    {
        Log.Write("Login: falling back to filling in the form");
        await NavigateAsync("/login");

        bool formFound = false;
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(250);
            if (await EvalAsync<bool>("!!document.querySelector('#auth-email') && !!document.querySelector('#auth-password')"))
            {
                formFound = true;
                break;
            }
            if ((await EvalAsync<string>("location.pathname") ?? "").StartsWith("/dashboard"))
                return null; // already signed in
        }
        if (!formFound) return "Couldn't find the login form (the site may have changed).";

        // JSON-encode the values so any character in the password is passed safely.
        var js = FillLoginJs
            .Replace("__EMAIL__", JsonSerializer.Serialize(email))
            .Replace("__PASS__", JsonSerializer.Serialize(password));
        var result = await EvalAsync<string>(js);
        if (result != "submitted") return $"Couldn't submit the login form ({result}).";

        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            var path = await EvalAsync<string>("location.pathname") ?? "";
            if (path != "/login") return null;
        }

        var msg = await EvalAsync<string>(LoginErrorJs);
        return string.IsNullOrWhiteSpace(msg) ? "Login didn't go through — check your email and password." : msg;
    }

    async Task NavigateAsync(string path)
    {
        var core = this.core ?? throw new InvalidOperationException("Browser not initialised.");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = Base + path;
        ulong? myId = null;
        // Only react to *this* navigation: a previous one (e.g. parking on about:blank) can still complete
        // — as cancelled — after we start, which used to be mistaken for "couldn't load (offline?)".
        void Starting(object? s, CoreWebView2NavigationStartingEventArgs e)
        {
            if (myId == null && e.Uri.StartsWith(target, StringComparison.OrdinalIgnoreCase)) myId = e.NavigationId;
        }
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (myId == e.NavigationId) tcs.TrySetResult(e.IsSuccess);
        }

        core.NavigationStarting += Starting;
        core.NavigationCompleted += Handler;
        try
        {
            core.Navigate(target);
            if (await Task.WhenAny(tcs.Task, Task.Delay(30000)) != tcs.Task)
                throw new TimeoutException($"Timed out loading {path}");
            if (!tcs.Task.Result)
                throw new InvalidOperationException($"Couldn't load {path} (offline?)");
        }
        finally
        {
            core.NavigationStarting -= Starting;
            core.NavigationCompleted -= Handler;
        }
    }

    async Task<string> LoadAsync(string path)
    {
        await NavigateAsync(path);
        return await WaitForRenderAsync();
    }

    async Task<string> WaitForRenderAsync()
    {
        // The site renders client-side: wait until the page text stops changing.
        string prev = "";
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(700);
            var state = await EvalAsync<string>(ReadyJs) ?? "wait";
            if (state == "login") return "login";
            if (state.StartsWith("ready:"))
            {
                if (state == prev) return "ready";
                prev = state;
            }
            else prev = "";
        }
        return "ready"; // best effort
    }

    async Task<T?> EvalAsync<T>(string js)
    {
        var json = await core.ExecuteScriptAsync(js);
        return JsonSerializer.Deserialize<T>(json, JsonOpts);
    }

    // ------------------------------------------------------------ page scripts

    const string ReadyJs = """
        (() => {
          if (!location.pathname.startsWith('/dashboard')) return 'login';
          const m = document.querySelector('main');
          if (!m) return 'wait';
          const t = m.innerText || '';
          if (/Loading/.test(t)) return 'wait';
          return 'ready:' + t.length;
        })()
        """;

    // ExecuteScriptAsync doesn't await promises, so the result is parked on window and polled.
    const string ApiLoginJs = """
        (() => {
          window.__ttLogin = null;
          fetch('/api/auth/login', {
            method: 'POST',
            credentials: 'include',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ email: __EMAIL__, password: __PASS__ })
          }).then(async r => {
            let msg = '';
            try {
              const t = await r.text();
              try { const j = JSON.parse(t); msg = j.error || j.message || j.detail || ''; }
              catch { msg = t.slice(0, 200); }
            } catch {}
            window.__ttLogin = { status: r.status, ok: r.ok, message: String(msg || '') };
          }).catch(e => { window.__ttLogin = { status: 0, ok: false, message: String(e) }; });
          return 'started';
        })()
        """;

    // React-controlled inputs: set the value via the native setter and fire input events.
    const string FillLoginJs = """
        (() => {
          const em = document.querySelector('#auth-email');
          const pw = document.querySelector('#auth-password');
          if (!em || !pw) return 'no-form';
          const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
          const set = (el, v) => {
            el.focus();
            setter.call(el, v);
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
          };
          set(em, __EMAIL__);
          set(pw, __PASS__);
          const form = em.closest('form');
          const btn = [...(form || document).querySelectorAll('button')].find(b => /^\s*Log in\s*$/i.test(b.innerText));
          if (btn) { btn.click(); return 'submitted'; }
          if (form) { form.requestSubmit(); return 'submitted'; }
          return 'no-button';
        })()
        """;

    const string LoginErrorJs = """
        (() => {
          const a = document.querySelector('[role="alert"], .auth-error, .error');
          if (a && a.innerText.trim()) return a.innerText.trim().slice(0, 200);
          const t = (document.querySelector('main') || document.body).innerText;
          const m = t.match(/[^\n]*(invalid|incorrect|wrong|not found|too many|verify|failed)[^\n]*/i);
          return m ? m[0].trim().slice(0, 200) : '';
        })()
        """;

    const string DashboardJs = """
        (() => {
          const t = (document.querySelector('main') || document.body).innerText;
          const num = re => { const m = t.match(re); return m ? parseInt(m[1], 10) : null; };
          return {
            credits:    num(/(\d+)\s*\n\s*credits/i),
            dueToday:   num(/(\d+)\s*\n\s*Apps to check in/i) ?? num(/(\d+)\s+still due today/i),
            feedbackIn: num(/(\d+)\s*\n\s*Feedback in/i),
            requestsIn: num(/(\d+)\s*\n\s*Requests in/i),
            // textContent (not innerText) so it works even when the menu is collapsed/hidden.
            loggedIn:   location.pathname.startsWith('/dashboard') &&
                        (/Log out/i.test(document.body.textContent) ||
                         !!document.querySelector('a[href="/dashboard/sessions"]'))
          };
        })()
        """;

    // Site redesign: one <article class="sc-row"> per session (two links inside: the card and a "›").
    const string SessionsJs = """
        (() => {
          const out = [], seen = new Set();
          for (const art of document.querySelectorAll('main article.sc-row')) {
            const a = art.querySelector('a[href*="/dashboard/sessions/"]');
            if (!a || seen.has(a.href)) continue;
            seen.add(a.href);
            const l = art.innerText.split('\n').map(s => s.trim()).filter(Boolean);
            const di =l.findIndex(x => /^Day \d+ of \d+/i.test(x));
            const iy = l.indexOf('You'), it = l.indexOf('Them');
            const block = (from, to) => from < 0 ? [] : l.slice(from + 1, to > from ? to : undefined).filter(x => x.length > 2);
            const mine = block(iy, it), theirs = block(it, -1);
            const due = !!art.querySelector('a[href*="/dashboard/check-in/today?start="]');
            let my = mine[0] || '';
            if (/Join the test/i.test(mine.join(' '))) my = 'Join the test';
            else if (/Get started/i.test(mine.join(' '))) my = 'Get started';
            else if (due || /^not checked in/i.test(my)) my = 'Check in today';
            out.push({
              url: a.href,
              app: l[0] || '',
              daysLeft: di >= 0 ? l[di] : '',
              partner: di >= 0 ? (l[di + 1] || '') : '',
              state: '',
              myStatus: my,
              partnerStatus: /Get started/i.test(theirs.join(' ')) ? 'Get started' : (theirs[0] || ''),
              icon: (art.querySelector('img') || {}).src || ''
            });
          }
          return out;
        })()
        """;

    // Per-session check-in state, read from the same session cards: due = has a "Check in today" link,
    // done = "You" block says "Checked in today".
    const string SessionsCheckinJs = """
        (() => {
          const due = [], done = [];
          for (const art of document.querySelectorAll('main article.sc-row')) {
            const a = art.querySelector('a[href*="/dashboard/sessions/"]');
            if (!a) continue;
            const id = a.getAttribute('href').split('?')[0].split('/').filter(Boolean).pop();
            const l = art.innerText.split('\n').map(s => s.trim()).filter(Boolean);
            const iy = l.indexOf('You'), it = l.indexOf('Them');
            const mine = iy < 0 ? '' : l.slice(iy + 1, it > iy ? it : undefined).join(' ');
            if (art.querySelector('a[href*="/dashboard/check-in/today?start="]')) { if (!due.includes(id)) due.push(id); }
            else if (/^checked in/i.test(mine.trim()) || /(^|\s)Checked in today/i.test(mine) && !/Not checked in/i.test(mine)) { if (!done.includes(id)) done.push(id); }
          }
          return { due, done };
        })()
        """;

    const string RequestsJs = """
        (() => [...document.querySelectorAll('main button')]
          .filter(b => /Accept/i.test(b.innerText))
          .map(b => {
            let c = b;
            while (c && c !== document.body && !/THEY OFFERED/i.test(c.innerText)) c = c.parentElement;
            const t = c ? c.innerText : '';
            const l = t.split('\n').map(s => s.trim()).filter(Boolean);
            const oi = l.findIndex(x => /^THEY OFFERED$/i.test(x));
            const fm = t.match(/From\s+(.+?)\s+·/);
            return { from: fm ? fm[1] : (l[0] && !/^(PENDING|NEW USER|THEY)/i.test(l[0]) ? l[0] : ''), theirApp: oi >= 0 ? (l[oi + 1] || '') : '' };
          }))()
        """;

    // The redesigned session page has no Play URL in its markup: each link sits behind a "Copy link" button.
    // Press those with the clipboard write intercepted (synchronously, so nothing reaches the real clipboard).
    const string MetaJs = """
        (() => {
          const l = (document.querySelector('main') || document.body).innerText.split('\n').map(s => s.trim()).filter(Boolean);
          const i = l.indexOf('YOUR APP');
          if (i < 0 || !l[i + 1]) return null;
          const name = l[i + 1];
          const img = [...document.querySelectorAll('main img')].find(m => m.alt === name);
          return { myApp: name, myIcon: img ? img.src : '' };
        })()
        """;

    const string PackageJs = """
        (() => {
          const re = /play\.google\.com\/(?:store\/apps\/details\?id=|apps\/testing\/)([A-Za-z0-9_.]+)/;
          const main = document.querySelector('main') || document.body;
          const m = main.innerText.match(re);
          if (m) return m[1];
          for (const a of main.querySelectorAll('a[href]')) {
            const h = a.getAttribute('href').match(re);
            if (h) return h[1];
          }
          const copied = [], c = navigator.clipboard;
          if (c) {
            const orig = c.writeText;
            c.writeText = t => { copied.push(String(t)); return Promise.resolve(); };
            try {
              for (const b of main.querySelectorAll('button'))
                if (/^Copy link$/i.test((b.innerText || '').trim())) b.click();
            } finally { c.writeText = orig; }
          }
          for (const t of copied) { const h = t.match(re); if (h) return h[1]; }
          // Current site: the links are step buttons that call window.open(playUrl). Catch that call (nothing opens)
          // and press the Play Store / opt-in steps; never the "Join Google Group" one.
          const opened = [], oo = window.open;
          window.open = u => { opened.push(String(u)); return null; };
          const stop = e => { const a = e.target.closest && e.target.closest('a[href]'); if (a) e.preventDefault(); };
          document.addEventListener('click', stop, true);
          try {
            for (const label of [/^Install from Play Store$/i, /^Opt in on the web$/i])
              for (const b of main.querySelectorAll('button'))
                if (label.test((b.innerText || '').trim())) b.click();
          } finally { window.open = oo; document.removeEventListener('click', stop, true); }
          for (const u of opened) { const h = u.match(re); if (h) return h[1]; }
          return null;
        })()
        """;

    // Collects the links the site provides by pressing only "Copy link" buttons with the clipboard write intercepted,
    // then sorts them: Google Group, Play opt-in (apps/testing) and Play Store page.
    const string LinksJs = """
        (() => {
          const main = document.querySelector('main') || document.body;
          const found = [], c = navigator.clipboard;
          for (const a of main.querySelectorAll('a[href]')) found.push(a.href);
          if (c) {
            const orig = c.writeText;
            c.writeText = t => { found.push(String(t)); return Promise.resolve(); };
            try {
              for (const b of main.querySelectorAll('button'))
                if (/^Copy link$/i.test((b.innerText || '').trim())) b.click();
            } finally { c.writeText = orig; }
          }
          const pick = re => found.find(u => re.test(u)) || null;
          return {
            group: pick(/^https:\/\/groups\.google\.com\//),
            optIn: pick(/^https:\/\/play\.google\.com\/apps\/testing\//),
            play: pick(/^https:\/\/play\.google\.com\/store\/apps\/details\?id=/)
          };
        })()
        """;

    // Reveals the hidden join/install links: "Need another link?" (step 1, join group), "Show join links"
    // (step 2, install), "Need to install X again?" (after setup). Each becomes "Hide … links" once open.
    const string ShowJoinLinksJs = """
        (() => {
          const main = document.querySelector('main') || document.body;
          const b = [...main.querySelectorAll('button')].find(b => /^Show join links$|^Need another link\?$|install .* again\?/i.test((b.innerText || '').trim()));
          if (!b) return false;
          b.click();
          return true;
        })()
        """;

    const string ReportCountJs = """
        (() => {
          const m = (document.querySelector('main') || document.body).innerText.match(/(\d+)\s*REPORTS?\b/i);
          return m ? parseInt(m[1], 10) : -1;
        })()
        """;

    const string FormErrorJs = """
        (() => {
          const a = document.querySelector('main [role="alert"], main .error, main [class*="error"]');
          return a && a.innerText.trim() ? a.innerText.trim().slice(0, 200) : '';
        })()
        """;

    // Async work; result parked on window.__ttFb and polled (ExecuteScriptAsync doesn't await promises).
    const string FeedbackFillJs = """
        (() => {
          window.__ttFb = null;
          const D = __DATA__;
          (async () => {
            const wait = ms => new Promise(r => setTimeout(r, ms));
            const m = document.querySelector('main');
            const setVal = (el, v) => {
              let p = Object.getPrototypeOf(el), d;
              while (p && !(d = Object.getOwnPropertyDescriptor(p, 'value'))) p = Object.getPrototypeOf(p);
              d.set.call(el, v);
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
            };
            const sels = m.querySelectorAll('select');
            if (sels.length < 2) { window.__ttFb = { ok: false, msg: 'Feedback form not found (the site may have changed).' }; return; }
            setVal(sels[0], D.type); await wait(250);
            setVal(sels[1], D.severity); await wait(250);

            const inputs = [...m.querySelectorAll('input')];
            const ti = inputs.find(i => i.type === 'text');
            const fi = inputs.find(i => i.type === 'file');
            const ta = m.querySelector('textarea');
            if (!ti || !ta) { window.__ttFb = { ok: false, msg: 'Title/description fields not found.' }; return; }
            setVal(ti, D.title); await wait(200);
            setVal(ta, D.description); await wait(200);

            if (D.files.length) {
              if (!fi) { window.__ttFb = { ok: false, msg: 'Screenshot upload field not found.' }; return; }
              const dt = new DataTransfer();
              for (const f of D.files) {
                const bin = atob(f.b64); const u = new Uint8Array(bin.length);
                for (let i = 0; i < bin.length; i++) u[i] = bin.charCodeAt(i);
                dt.items.add(new File([u], f.name, { type: f.type }));
              }
              fi.files = dt.files;
              fi.dispatchEvent(new Event('change', { bubbles: true }));
              let n = 0;
              for (let i = 0; i < 30; i++) {
                await wait(300);
                const mm = m.innerText.match(/SCREENSHOTS[^\n]*?(\d)\s*\/\s*4/i);
                n = mm ? +mm[1] : 0;
                if (n >= D.files.length) break;
              }
              if (n < D.files.length) { window.__ttFb = { ok: false, msg: `The form only accepted ${n} of ${D.files.length} screenshots.` }; return; }
            }

            const btn = [...m.querySelectorAll('button')].find(b => /Submit report/i.test(b.innerText));
            if (!btn) { window.__ttFb = { ok: false, msg: 'Submit button not found.' }; return; }
            btn.click();
            window.__ttFb = { ok: true, msg: 'submitted' };
          })().catch(e => { window.__ttFb = { ok: false, msg: String(e) }; });
          return 'started';
        })()
        """;

    // Session page: (I joined the test) → "I installed it — upload screenshot" → file → "Check screenshot".
    // Result parked on window.__ttIc and polled.
    const string InstallCheckinJs = """
        (() => {
          window.__ttIc = null;
          const D = __DATA__;
          const done = (ok, message, extra) => { window.__ttIc = Object.assign({ ok, message, stage: '', confidence: '', details: '', canConfirm: false }, extra || {}); };
          (async () => {
            const wait = ms => new Promise(r => setTimeout(r, ms));
            const m = document.querySelector('main');
            const txt = () => m.innerText || '';
            const btn = re => [...m.querySelectorAll('button')].find(b => re.test((b.innerText || '').trim()));
            const until = async (fn, ms) => { for (let t = 0; t < ms; t += 300) { const v = fn(); if (v) return v; await wait(300); } return null; };

            if (/Done today/i.test(txt())) return done(false, 'Already checked in today for this app.', { stage: 'done' });

            const joined = btn(/^I joined the test$/i);
            if (joined) {
              if (!D.pressJoined) return done(false, 'The site still shows step 1, "I joined the test".', { stage: 'join' });
              joined.click();
            }

            const inst = await until(() => btn(/I installed it/i), 15000);
            if (!inst) return done(false, 'Couldn\'t find "I installed it — upload screenshot" on the session page (the site may have changed, or the app isn\'t at the install step).');
            inst.click();

            const fi = await until(() => m.querySelector('input[type="file"]'), 10000);
            if (!fi) return done(false, 'Screenshot upload field not found.');
            const bin = atob(D.b64); const u = new Uint8Array(bin.length);
            for (let i = 0; i < bin.length; i++) u[i] = bin.charCodeAt(i);
            const dt = new DataTransfer();
            dt.items.add(new File([u], D.name, { type: D.type, lastModified: D.lastModified }));
            fi.files = dt.files;
            fi.dispatchEvent(new Event('input', { bubbles: true }));
            fi.dispatchEvent(new Event('change', { bubbles: true }));

            const check = await until(() => { const b = btn(/^Check screenshot$/i); return b && !b.disabled ? b : null; }, 15000);
            if (!check) return done(false, 'The site didn\'t accept the screenshot ("Check screenshot" stayed disabled).');
            check.click();

            const outcome = await until(() => btn(/^Confirm check-in$/i) || btn(/^Try another screenshot$/i), 75000);
            await wait(500);
            const t = txt();
            const conf = (t.match(/\b(High|Medium|Low|Very low)\s+confidence\b/i) || [''])[0];
            let s = t.indexOf('Check the result below'); if (s < 0) s = t.search(/RESULT/);
            let e = t.indexOf('TAP TO ZOOM', s); if (e < 0) e = t.indexOf('Confirm check-in', s);
            const details = s >= 0 ? t.slice(s, e > s ? e : s + 1500).trim() : '';
            if (!outcome) return done(false, 'No result from the screenshot check (timed out).', { confidence: conf, details });
            const can = !!btn(/^Confirm check-in$/i);
            done(can, can ? 'checked' : 'The site rejected this screenshot.', { confidence: conf, details, canConfirm: can });
          })().catch(e => done(false, String(e)));
          return 'started';
        })()
        """;

    const string ConfirmCheckinJs = """
        (() => {
          const m = document.querySelector('main');
          const b = [...m.querySelectorAll('button')].find(b => /^Confirm check-in$/i.test((b.innerText || '').trim()));
          if (!b) return 'no-button';
          b.click();
          return 'clicked';
        })()
        """;

    const string CheckinStateJs = """
        (() => {
          const m = document.querySelector('main');
          if (!m) return 'wait';
          if (/Done today/i.test(m.innerText)) return 'done';
          const a = m.querySelector('[role="alert"]');
          return a && a.innerText.trim() ? 'error:' + a.innerText.trim().slice(0, 200) : 'wait';
        })()
        """;

    // Daily check-in requests. Results are parked on window.__ttDc and polled.
    // An upload only puts the check-in into REVIEW; this is the page's submit button. Weak results are left for you.
    const string SubmitReviewJs = """
            const submitReview = async (url, c) => {
              const conf = c.confidence ? c.confidence + ' confidence' : '';
              const details = (c.result && c.result.summary) || '';
              if (!/^(high|medium)$/i.test(c.confidence || ''))
                return done(false, 'Uploaded but not submitted (' + (conf || 'no confidence') + ') — open the check-in page to submit or delete it.', { confidence: conf, details });
              const p = await fetch(`${url}/${c.id}/submit`, { method: 'POST' });
              const s = await p.json().catch(() => ({}));
              if (!p.ok) return done(false, s.error || `Couldn't submit the check-in (HTTP ${p.status}).`, { confidence: conf, details });
              return done(true, 'submitted', { stage: 'done', confidence: conf, details });
            };
        """;

    const string DailyStartJs = """
        (() => {
          window.__ttDc = null;
          const id = __ID__;
          const done = (ok, message, extra) => { window.__ttDc = Object.assign({ ok, message, stage: '', confidence: '', details: '', canConfirm: false }, extra || {}); };
          (async () => {
            const url = `/api/sessions/${id}/check-in`;
            const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
            const r = await fetch(`${url}?timeZone=${encodeURIComponent(timeZone)}`);
            const state = await r.json().catch(() => ({}));
            if (!r.ok) return done(false, state.error || `Couldn't read the check-in status (HTTP ${r.status}).`);
            if (state.todayDone) return done(true, 'Already checked in on the site today.', { stage: 'done' });

            __SUBMIT__
            const waiting = state.checkIn;
            if (waiting && waiting.status === 'REVIEW' && waiting.uploadedAt) return submitReview(url, waiting);

            // Reuse a timer that is still running and has no upload yet.
            let c = state.checkIn;
            if (!c || c.status !== 'OPEN' || c.uploadedAt || !(Date.parse(c.expiresAt) > Date.now() + 30000)) {
              const p = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ timeZone }) });
              const s = await p.json().catch(() => ({}));
              if (!p.ok) return done(false, s.error || `Couldn't start the check-in (HTTP ${p.status}).`);
              if (s.alreadyDone) return done(true, s.message || 'Already checked in today.', { stage: 'done' });
              c = s.checkIn;
            }
            if (!c || !c.id) return done(false, 'The site didn\'t start a check-in (it may have changed).');
            done(true, 'started', { details: c.id });
          })().catch(e => done(false, String(e)));
          return 'started';
        })()
        """;

    const string DailyUploadJs = """
        (() => {
          window.__ttDc = null;
          const D = __DATA__;
          const done = (ok, message, extra) => { window.__ttDc = Object.assign({ ok, message, stage: '', confidence: '', details: '', canConfirm: false }, extra || {}); };
          (async () => {
            const url = `/api/sessions/${D.sessionId}/check-in`;
            __SUBMIT__
            const bin = atob(D.b64); const u = new Uint8Array(bin.length);
            for (let i = 0; i < bin.length; i++) u[i] = bin.charCodeAt(i);
            const form = new FormData();
            form.set('file', new File([u], D.name, { type: D.type, lastModified: D.lastModified }));
            form.set('fileLastModified', String(D.lastModified));
            form.set('clientNow', String(Date.now()));
            const p = await fetch(`${url}/${D.checkinId}/upload`, { method: 'POST', body: form });
            const up = await p.json().catch(() => ({}));
            if (!p.ok) return done(false, up.error || `Upload failed (HTTP ${p.status}).`);

            const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
            const r = await fetch(`${url}?timeZone=${encodeURIComponent(timeZone)}`);
            const state = await r.json().catch(() => ({}));
            const c = state.checkIn || up.checkIn || {};
            const conf = c.confidence ? c.confidence + ' confidence' : '';
            const details = (c.result && c.result.summary) || '';
            if (c.status === 'REVIEW' && c.uploadedAt) return submitReview(url, c);
            const saved = state.todayDone || (!!c.uploadedAt && c.status === 'SUBMITTED');
            if (saved) return done(true, 'saved', { stage: 'done', confidence: conf, details });
            done(false, details || 'The screenshot was uploaded but the site didn\'t accept it — open the check-in page to look.', { confidence: conf, details });
          })().catch(e => done(false, String(e)));
          return 'started';
        })()
        """;

    const string CheckinJs = """
        (() => {
          const m = (document.querySelector('main') || document.body).innerText.match(/(\d+)\s*due today/i);
          return m ? parseInt(m[1], 10) : 0;
        })()
        """;
}

static class WebViewSettingsExtensions
{
    public static void SetDefaultScriptDialogsEnabled(this CoreWebView2Settings s, bool enabled) =>
        s.AreDefaultScriptDialogsEnabled = enabled;
}
