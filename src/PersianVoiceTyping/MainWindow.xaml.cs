using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using System.IO;
using System.IO.Pipes;
using System.Collections.Concurrent;
using System.Text;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;
using MessageBox = System.Windows.MessageBox;

namespace PersianVoiceTyping;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x5056;
    private const uint ModControl = 0x0002, VkSpace = 0x20;
    private const int WmHotkey = 0x0312;
    private HwndSource? _source;
    private Forms.NotifyIcon? _tray;
    private bool _ready, _recording, _closing;
    private string _lastText = "";
    private string _insertedStableText = "";
    private string _lastSentLiveText = "";
    private TaskCompletionSource<bool>? _dictationStopped;
    private IntPtr _targetWindow = IntPtr.Zero;
    private uint _targetProcessId;
    private uint _targetThreadId;
    private IntPtr _appWindow = IntPtr.Zero;
    private CancellationTokenSource? _pipeCts;
    private readonly ConcurrentDictionary<ulong, ConcurrentQueue<string>> _tsfPendingText = new();
    private readonly ConcurrentDictionary<ulong, Task> _tsfPipeTasks = new();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct GUITHREADINFO
    {
        public uint cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion { [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
        Closing += (_, e) => { if (!_closing) { e.Cancel = true; Hide(); } };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SetupTray();
        _pipeCts = new CancellationTokenSource();
        await OfferTsfSetupIfNeededAsync();
        _appWindow = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_appWindow);
        _source?.AddHook(WndProc);
        if (!RegisterHotKey(_appWindow, HotkeyId, ModControl, VkSpace))
            StatusText.Text = "ثبت میانبر ناموفق بود؛ ممکن است برنامه دیگری از آن استفاده کند.";
        try
        {
            await TinyAsrView.EnsureCoreWebView2Async();
            TinyAsrView.CoreWebView2.PermissionRequested += (_, args) =>
            {
                if (args.PermissionKind == CoreWebView2PermissionKind.Microphone)
                    args.State = CoreWebView2PermissionState.Allow;
            };
            TinyAsrView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            var tinyAsrRoot = Path.Combine(AppContext.BaseDirectory, "TinyASR");
            var localPage = Path.Combine(tinyAsrRoot, "web", "index.html");
            if (!File.Exists(localPage))
                throw new FileNotFoundException("فایل‌های موتور آفلاین TinyASR در بسته برنامه پیدا نشدند.", localPage);

            // Serve bundled files through a virtual HTTPS origin so WebAssembly, workers,
            // microphone access and model fetches work without contacting the Internet.
            TinyAsrView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "tinyasr.local", tinyAsrRoot, CoreWebView2HostResourceAccessKind.Allow);
            // TinyASR can use its multi-threaded WebAssembly build only in an
            // isolated origin. Serve bundled same-origin assets with COOP/COEP.
            TinyAsrView.CoreWebView2.AddWebResourceRequestedFilter(
                "https://tinyasr.local/*", CoreWebView2WebResourceContext.All);
            TinyAsrView.CoreWebView2.WebResourceRequested += (_, args) =>
            {
                try
                {
                    var uri = new Uri(args.Request.Uri);
                    var relative = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))
                        .Replace('/', Path.DirectorySeparatorChar);
                    var rootPath = Path.GetFullPath(tinyAsrRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    var filePath = Path.GetFullPath(Path.Combine(tinyAsrRoot, relative));
                    if (!filePath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath)) return;
                    var mime = Path.GetExtension(filePath).ToLowerInvariant() switch
                    {
                        ".html" => "text/html; charset=utf-8",
                        ".js" => "text/javascript; charset=utf-8",
                        ".wasm" => "application/wasm",
                        ".gz" => "application/gzip",
                        ".css" => "text/css; charset=utf-8",
                        _ => "application/octet-stream"
                    };
                    var headers = "Content-Type: " + mime + "\r\n" +
                        "Cross-Origin-Opener-Policy: same-origin\r\n" +
                        "Cross-Origin-Embedder-Policy: require-corp\r\n" +
                        "Cross-Origin-Resource-Policy: same-origin\r\n";
                    args.Response = TinyAsrView.CoreWebView2.Environment.CreateWebResourceResponse(
                        new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read), 200, "OK", headers);
                }
                catch (Exception ex) { Debug.WriteLine("TinyASR resource response: " + ex); }
            };
            TinyAsrView.CoreWebView2.WebMessageReceived += (_, args) =>
            {
                try
                {
                    using var message = System.Text.Json.JsonDocument.Parse(args.WebMessageAsJson);
                    var root = message.RootElement;
                    if (!root.TryGetProperty("type", out var type)) return;
                    var kind = type.GetString();
                    if (kind == "live" &&
                        root.TryGetProperty("text", out var liveValue))
                    {
                        var liveText = liveValue.GetString() ?? "";
                        var committedText = root.TryGetProperty("committed", out var committedValue)
                            ? committedValue.GetString() ?? "" : "";
                        HandleLiveText(liveText, committedText);
                    }
                    else if (kind == "engine-ready")
                    {
                        StatusText.Text = "موتور تشخیص گفتار راه‌اندازی شد؛ در حال بارگذاری مدل فارسی…";
                    }
                    else if (kind == "model-ready")
                    {
                        _ready = true;
                        var threads = root.TryGetProperty("threads", out var threadValue) ? threadValue.GetInt32() : 1;
                        StatusText.Text = "مدل فارسی آماده است (" + threads + " رشته پردازشی)؛ برای شروع دیکته Ctrl+Space را بزنید.";
                    }
                    else if (kind == "dictation-stopped")
                    {
                        _dictationStopped?.TrySetResult(true);
                    }
                    else if (kind == "model-error")
                    {
                        _ready = false;
                        StatusText.Text = "بارگذاری مدل فارسی ناموفق بود: " +
                            (root.TryGetProperty("error", out var errorValue) ? errorValue.GetString() : "خطای نامشخص");
                    }
                }
                catch (Exception ex) { StatusText.Text = "خطا در دریافت رویداد موتور: " + ex.Message; }
            };
            TinyAsrView.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                _ready = false;
                if (!args.IsSuccess)
                {
                    StatusText.Text = "راه‌اندازی موتور آفلاین ناموفق بود؛ فایل‌های بسته را بررسی کنید.";
                    return;
                }

                // TinyASR renders three streams in #out: frozen words, revisable open words,
                // and the current tail hypothesis. Forward all three for a genuinely live preview;
                // only the frozen prefix is eligible for permanent insertion.
                await TinyAsrView.CoreWebView2.ExecuteScriptAsync(@"(() => {
                  if (window.__pvtBootTimer || window.__pvtObserverInstalled) return;
                  let lastLive = '', lastCommitted = '', preloadStarted = false, attempts = 0, engineThreads = 1;
                  const post = message => window.chrome.webview.postMessage(message);
                  const read = el => el && !el.classList.contains('empty') ? (el.innerText || el.textContent || '') : '';
                  const attach = () => {
                    const out = document.getElementById('out');
                    const status = document.getElementById('status');
                    const model = document.getElementById('model');
                    if (!out || !status || !model || typeof getModel !== 'function') return false;
                    window.__pvtObserverInstalled = true;
                    const send = () => {
                      const frozen = read(out.children[0]);
                      const live = out.querySelector('.empty') ? '' : (out.innerText || out.textContent || '');
                      if (live !== lastLive || frozen !== lastCommitted) {
                        lastLive = live; lastCommitted = frozen;
                        post({type:'live', text:live, committed:frozen});
                      }
                    };
                    const preload = () => {
                      if (preloadStarted || !/^Ready/.test((status.textContent || '').trim())) return;
                      const readyMatch = (status.textContent || '').match(/^Ready(?: \((\d+) threads\))?/);
                      engineThreads = readyMatch ? Number(readyMatch[1] || 1) : 1;
                      if (!window.__pvtWorkerHooks && typeof worker !== 'undefined' && worker) {
                        window.__pvtWorkerHooks = true;
                        worker.addEventListener('message', ev => {
                          if (ev.data?.type === 'stopped') post({type:'dictation-stopped'});
                        });
                      }
                      const opt = [...model.options].find(o => /Persian/i.test(o.text));
                      if (!opt) return;
                      preloadStarted = true;
                      post({type:'engine-ready'});
                      Promise.resolve().then(() => getModel(+opt.value)).then(() => {
                        post({type:'model-ready', threads:engineThreads, isolated:!!window.crossOriginIsolated});
                      }).catch(err => post({type:'model-error', error:String(err && (err.stack || err.message) || err)}));
                    };
                    new MutationObserver(send).observe(out, {subtree:true, childList:true, characterData:true});
                    new MutationObserver(preload).observe(status, {childList:true, characterData:true, subtree:true});
                    preload();
                    send();
                    return true;
                  };
                  window.__pvtBootTimer = setInterval(() => {
                    attempts++;
                    if (attach()) { clearInterval(window.__pvtBootTimer); window.__pvtBootTimer = null; return; }
                    if (attempts === 200) post({type:'model-error', error:'TinyASR page controls did not appear (out/status/model/getModel missing).'});
                    if (attempts > 240) { clearInterval(window.__pvtBootTimer); window.__pvtBootTimer = null; }
                  }, 250);
                  attach();
                })();");
                StatusText.Text = "موتور تشخیص گفتار راه‌اندازی شد؛ در حال بارگذاری مدل فارسی…";
            };
            TinyAsrView.Source = new Uri("https://tinyasr.local/web/index.html");
        }
        catch (Exception ex) { StatusText.Text = "خطا در راه‌اندازی WebView2: " + ex.Message; }
    }

    private void SetupTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("نمایش برنامه", null, (_, _) => ShowWindow());
        menu.Items.Add("فعال‌سازی تایپ در برنامه‌های دیگر", null, async (_, _) => await InstallTsfAsync());
        menu.Items.Add("خروج", null, (_, _) => ExitApplication());
        _tray = new Forms.NotifyIcon { Icon = Drawing.SystemIcons.Application, Text = "تایپ صوتی فارسی", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    private string TsfInstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PersianVoiceTyping");
    private string TsfInstallMarker => Path.Combine(TsfInstallDirectory, "tsf-installed.flag");
    private string TsfDeclinedMarker => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PersianVoiceTyping", "tsf-declined.flag");

    private async Task OfferTsfSetupIfNeededAsync()
    {
        if (File.Exists(TsfInstallMarker) || File.Exists(TsfDeclinedMarker)) return;
        await InstallTsfAsync();
    }

    private async Task InstallTsfAsync()
    {
        var answer = MessageBox.Show(
            "برای تایپ مستقیم در برنامه‌هایی مانند Word و Telegram، باید سرویس ورودی متن Windows (TSF) نصب شود. ویندوز برای ثبت این سرویس درخواست دسترسی مدیر سیستم (UAC) نمایش می‌دهد.\n\nاین سرویس فقط متن دیکته‌شده را به محل تایپ فعال ارسال می‌کند؛ دسترسی عمومی به فایل‌ها یا کنترل رایانه درخواست نمی‌شود. برنامه‌های اجراشده با سطح دسترسی بالاتر ممکن است همچنان محدود باشند.\n\nآیا ادامه می‌دهید؟",
            "اجازه نصب سرویس تایپ ویندوز", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TsfDeclinedMarker)!);
            File.WriteAllText(TsfDeclinedMarker, DateTime.UtcNow.ToString("O"));
            StatusText.Text = "نصب TSF انجام نشد؛ تایپ در برنامه‌های دیگر فعال نیست.";
            return;
        }

        try
        {
            var script = Path.Combine(AppContext.BaseDirectory, "Install-Tsf.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("اسکریپت نصب TSF در بسته برنامه پیدا نشد.", script);
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(powershell, "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Confirmed")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("اجرای نصب‌کننده TSF ناموفق بود.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0 || !File.Exists(TsfInstallMarker))
                throw new InvalidOperationException("ثبت سرویس TSF کامل نشد. کد خروج: " + process.ExitCode + "\\nگزارش جزئیات: " + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PersianVoiceTyping", "Logs", "tsf-install.log"));
            if (File.Exists(TsfDeclinedMarker)) File.Delete(TsfDeclinedMarker);
            StatusText.Text = "سرویس TSF نصب شد. از نوار زبان ویندوز، صفحه‌کلید Persian Voice Typing را انتخاب کنید.";
            MessageBox.Show("سرویس تایپ ویندوز با موفقیت ثبت شد. از نوار زبان ویندوز، صفحه‌کلید «Persian Voice Typing» را انتخاب کنید. اگر در فهرست نبود، یک‌بار از حساب ویندوز خارج شوید و دوباره وارد شوید.", "نصب TSF", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            StatusText.Text = "درخواست دسترسی ویندوز لغو شد؛ سرویس TSF نصب نشد.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "نصب TSF ناموفق بود: " + ex.Message;
            MessageBox.Show("نصب سرویس تایپ ویندوز انجام نشد:\n" + ex.Message, "خطا در نصب TSF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    private void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }

    private void ExitApplication()
    {
        _closing = true;
        if (_source is not null) UnregisterHotKey(_source.Handle, HotkeyId);
        _pipeCts?.Cancel();
        if (_recording) _ = TinyAsrView.CoreWebView2.ExecuteScriptAsync("document.getElementById('mic')?.click();");
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        Close();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _ = ToggleDictationAsync();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e) => await ToggleDictationAsync();

    private async Task ToggleDictationAsync()
    {
        if (!_ready) { StatusText.Text = "TinyASR هنوز آماده نیست."; return; }
        if (_recording) { await StopDictationAsync(true); return; }

        // Resolve the actual focused child control, not just the top-level window.
        // Office can host the active text client in a child HWND/thread.
        _targetWindow = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(_targetWindow, out _targetProcessId);
        var focusInfo = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (foregroundThread != 0 && GetGUIThreadInfo(foregroundThread, ref focusInfo) && focusInfo.hwndFocus != IntPtr.Zero)
        {
            _targetWindow = focusInfo.hwndFocus;
            _targetThreadId = GetWindowThreadProcessId(_targetWindow, out _targetProcessId);
        }
        else _targetThreadId = foregroundThread;
        if (_targetWindow == IntPtr.Zero || _targetProcessId == (uint)Environment.ProcessId)
        {
            StatusText.Text = "ابتدا در برنامه مقصد روی محل تایپ کلیک کنید و سپس Ctrl+Space را بزنید.";
            return;
        }
        try
        {
            // Keep the global-hotkey path short: select the configured language and
            // activate the microphone in one WebView round-trip. The previous fixed
            // 600 ms delay made every start feel sluggish.
            _lastSentLiveText = "";
            QueueTsfCommand("B");
            var startResult = await TinyAsrView.CoreWebView2.ExecuteScriptAsync(@"(() => {
              const model = document.getElementById('model');
              if (!model) return 'no-model-control';
              const opt = [...model.options].find(o => /Persian/i.test(o.text));
              if (!opt) return 'persian-model-not-found';
              model.value = opt.value;
              model.dispatchEvent(new Event('change', {bubbles:true}));
              const lang = document.getElementById('lang');
              if (lang) { lang.value = 'fa'; lang.dispatchEvent(new Event('change', {bubbles:true})); }
              // Start each dictation as a fresh session. TinyASR otherwise keeps
              // earlier paragraphs in #out, and the host would resend their frozen
              // prefix when _insertedStableText is reset for the new target field.
              const clear = document.getElementById('clear');
              if (clear && !clear.disabled) clear.click();
              const mic = document.getElementById('mic');
              if (!mic) return 'no-microphone-control';
              mic.click();
              return 'started';
            })();");
            if (!startResult.Contains("started", StringComparison.OrdinalIgnoreCase))
            {
                QueueTsfCommand("E");
                StatusText.Text = "شروع ضبط انجام نشد: " + startResult;
                return;
            }
            _recording = true;
            _lastText = "";
            _insertedStableText = "";
            StartButton.Content = "توقف و درج متن";
            StatusText.Text = "در حال گوش‌دادن... متن زنده در برنامه مقصد درج و در صورت نیاز اصلاح می‌شود.";
        }
        catch (Exception ex)
        {
            _recording = false;
            QueueTsfCommand("E");
            StatusText.Text = "شروع ضبط ناموفق بود: " + ex.Message;
        }
    }

    private void HandleLiveText(string live, string stable)
    {
        _lastText = live;
        TranscriptBox.Text = live;
        TranscriptBox.ScrollToEnd();

        // Send the full current hypothesis. TSF replaces only the range created
        // by this dictation session, so revised partial words appear immediately
        // without duplicating prior text or disturbing text outside that range.
        if (_recording && _targetWindow != IntPtr.Zero && !string.IsNullOrEmpty(live) &&
            !string.Equals(live, _lastSentLiveText, StringComparison.Ordinal))
        {
            QueueTsfCommand("U" + live.Replace("\r", "").Replace("\n", " "));
            _lastSentLiveText = live;
        }
    }

    private async Task StopDictationAsync(bool insertText)
    {
        _dictationStopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await TinyAsrView.CoreWebView2.ExecuteScriptAsync("document.getElementById('mic')?.click();"); } catch { }
        StartButton.Content = "شروع دیکته";
        try { await _dictationStopped.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
        _recording = false;
        QueueTsfCommand("E");
        _dictationStopped = null;
        // TinyASR sends its final committed events through WebMessageReceived on stop.
        // The transcript shown in the app is the committed text received from that stream.
        StatusText.Text = insertText
            ? "دیکته متوقف شد؛ متن نهایی ارسال شد."
            : "ضبط متوقف شد.";
    }

    private void EnsureTsfPipeServer(uint processId, uint threadId)
    {
        if (processId == 0 || threadId == 0 || _pipeCts is null) return;
        ulong key = ((ulong)processId << 32) | threadId;
        _tsfPipeTasks.GetOrAdd(key, _ => Task.Run(() => TsfPipeServerLoopAsync(key, processId, threadId, _pipeCts.Token)));
    }

    private async Task TsfPipeServerLoopAsync(ulong key, uint processId, uint threadId, CancellationToken token)
    {
        var queue = _tsfPendingText.GetOrAdd(key, _ => new ConcurrentQueue<string>());
        var pipeName = $"PersianVoiceTyping-Tsf-{processId}-{threadId}";
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    if (_recording)
                        await Dispatcher.InvokeAsync(() => StatusText.Text = "سرویس TSF در پنجره مقصد فعال نیست؛ در همان برنامه با Win+Space گزینه Persian Voice Typing را انتخاب کن.");
                    continue;
                }
                // Read the complete READY line; a pipe read may return partial data.
                var helloBuffer = new byte[32];
                var helloTextBuilder = new StringBuilder();
                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));
                    while (!helloTextBuilder.ToString().Contains("\n", StringComparison.Ordinal))
                    {
                        int helloCount = await pipe.ReadAsync(helloBuffer.AsMemory(), handshakeCts.Token)
                            .ConfigureAwait(false);
                        if (helloCount == 0)
                            throw new IOException("TSF pipe closed before READY handshake.");
                        helloTextBuilder.Append(Encoding.ASCII.GetString(helloBuffer, 0, helloCount));
                        if (helloTextBuilder.Length > 128)
                            throw new IOException("TSF READY handshake exceeded 128 bytes.");
                    }
                }
                var helloText = helloTextBuilder.ToString();
                if (!helloText.StartsWith("READY\n", StringComparison.Ordinal))
                    throw new IOException("Unexpected TSF handshake: " + helloText.Replace("\r", "\\r").Replace("\n", "\\n"));
                if (_recording)
                    await Dispatcher.InvokeAsync(() => StatusText.Text = "سرویس TSF در برنامه مقصد فعال است؛ دیکته زنده در حال درج است.");
                while (pipe.IsConnected && !token.IsCancellationRequested)
                {
                    if (queue.TryDequeue(out var text))
                    {
                        var bytes = Encoding.UTF8.GetBytes(text + "\n");
                        try { await pipe.WriteAsync(bytes, token).ConfigureAwait(false); await pipe.FlushAsync(token).ConfigureAwait(false); }
                        catch { queue.Enqueue(text); throw; }
                    }
                    else
                    {
                        await Task.Delay(10, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { if (token.IsCancellationRequested) break; }
            catch (IOException ex)
            {
                await LogTsfDiagnosticAsync(processId, threadId, "IO", ex);
            }
            catch (Exception ex)
            {
                await LogTsfDiagnosticAsync(processId, threadId, "UNEXPECTED", ex);
                await Dispatcher.InvokeAsync(() => StatusText.Text =
                    "ارتباط سرویس TSF قطع شد: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally { pipe?.Dispose(); }
        }
        _tsfPipeTasks.TryRemove(key, out _);
    }

    private static async Task LogTsfDiagnosticAsync(uint processId, uint threadId, string category, Exception ex)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PersianVoiceTyping", "Logs");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "tsf-pipe.log");
            var entry = $"[{DateTime.Now:O}] {category} targetPid={processId} targetTid={threadId} " +
                $"type={ex.GetType().FullName} hresult=0x{ex.HResult:X8} message={ex.Message}{Environment.NewLine}" +
                ex.StackTrace + Environment.NewLine + Environment.NewLine;
            await File.AppendAllTextAsync(path, entry).ConfigureAwait(false);
        }
        catch { }
    }

    private void QueueTsfCommand(string command)
    {
        if (_targetProcessId == 0 || _targetThreadId == 0 || string.IsNullOrEmpty(command)) return;
        ulong key = ((ulong)_targetProcessId << 32) | _targetThreadId;
        var queue = _tsfPendingText.GetOrAdd(key, _ => new ConcurrentQueue<string>());
        queue.Enqueue(command.Replace("\r", "").Replace("\n", " "));
        EnsureTsfPipeServer(_targetProcessId, _targetThreadId);
    }
    private void PasteIntoTarget(string text, IntPtr target)
    {
        if (string.IsNullOrEmpty(text) || !IsWindow(target)) return;
        try
        {
            // Ctrl+Space is a registered global hotkey: it does not activate this app.
            // Therefore the destination should still own the foreground input queue.
            // Do not call SetForegroundWindow or AttachThreadInput here; Windows may
            // reject forced activation, and the old 180 ms wait stalled every update.
            IntPtr foreground = GetForegroundWindow();
            if (foreground != target)
            {
                uint foregroundPid;
                GetWindowThreadProcessId(foreground, out foregroundPid);
                StatusText.Text =
                    $"درج انجام نشد: پنجره مقصد دیگر فعال نیست (مقصد PID={GetWindowThreadProcessId(target, out uint targetPid)}، پنجره فعال PID={foregroundPid}).";
                return;
            }

            var inputs = new INPUT[text.Length * 2];
            for (int i = 0; i < text.Length; i++)
            {
                inputs[i * 2] = UnicodeKey(text[i], 0x0004);
                inputs[i * 2 + 1] = UnicodeKey(text[i], 0x0004 | 0x0002);
            }

            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (sent != inputs.Length)
            {
                int error = Marshal.GetLastWin32Error();
                StatusText.Text =
                    $"ارسال ورودی ناموفق بود (ارسال‌شده: {sent} از {inputs.Length}، کد خطا: {error}). " +
                    "بررسی سطح دسترسی برنامه مقصد لازم است.";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "درج متن در برنامه مقصد انجام نشد: " + ex.Message;
        }
    }

    private static INPUT UnicodeKey(char character, uint flags) =>
        new() { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = character, dwFlags = flags } } };


}