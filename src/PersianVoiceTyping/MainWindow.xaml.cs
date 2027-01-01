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

namespace PersianVoiceTyping;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x5056;
    private const uint ModControl = 0x0002, VkSpace = 0x20;
    private const int WmHotkey = 0x0312;
    private HwndSource? _source;
    private Forms.NotifyIcon? _tray;
    private bool _ready, _recording, _closing, _refreshInProgress;
    private string _lastText = "";
    private string _insertedStableText = "";
    private IntPtr _targetWindow = IntPtr.Zero;
    private uint _targetProcessId;
    private IntPtr _appWindow = IntPtr.Zero;
    private CancellationTokenSource? _pipeCts;
    private Task? _pipeServerTask;
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<string>> _tsfPendingText = new();
    private readonly ConcurrentDictionary<uint, Task> _tsfPipeTasks = new();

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
                    else if (kind == "model-ready")
                    {
                        StatusText.Text = "مدل فارسی آماده است؛ برای شروع دیکته در برنامه مقصد Ctrl+Space را بزنید.";
                    }
                }
                catch (Exception ex) { StatusText.Text = "خطا در دریافت رویداد موتور: " + ex.Message; }
            };
            TinyAsrView.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                _ready = args.IsSuccess;
                if (!_ready)
                {
                    StatusText.Text = "راه‌اندازی موتور آفلاین ناموفق بود؛ فایل‌های بسته را بررسی کنید.";
                    return;
                }

                // TinyASR renders three streams in #out: frozen words, revisable open words,
                // and the current tail hypothesis. Forward all three for a genuinely live preview;
                // only the frozen prefix is eligible for permanent insertion.
                await TinyAsrView.CoreWebView2.ExecuteScriptAsync(@"(() => {
                  const out = document.getElementById('out');
                  const status = document.getElementById('status');
                  if (!out || window.__pvtObserverInstalled) return;
                  window.__pvtObserverInstalled = true;
                  let lastLive = '', lastCommitted = '', preloadStarted = false;
                  const read = el => el && !el.classList.contains('empty') ? (el.innerText || el.textContent || '') : '';
                  const send = () => {
                    const frozen = read(out.children[0]);
                    const open = read(out.children[1]);
                    const tail = read(out.children[2]);
                    const live = frozen + open + tail;
                    if (live !== lastLive || frozen !== lastCommitted) {
                      lastLive = live; lastCommitted = frozen;
                      window.chrome.webview.postMessage({type:'live', text:live, committed:frozen});
                    }
                  };
                  new MutationObserver(send).observe(out, {subtree:true, childList:true, characterData:true});
                  if (status) new MutationObserver(() => {
                    if (!preloadStarted && /^Ready/.test(status.textContent.trim()) &&
                        typeof getModel === 'function') {
                      preloadStarted = true;
                      const model = document.getElementById('model');
                      const opt = model && [...model.options].find(o => /Persian/i.test(o.text));
                      if (opt) getModel(+opt.value).then(() =>
                        window.chrome.webview.postMessage({type:'model-ready'}));
                    }
                  }).observe(status, {childList:true, characterData:true, subtree:true});
                  send();
                })();");
                StatusText.Text = "موتور آفلاین TinyASR آماده است. برای شروع، در پنجره مقصد Ctrl+Space را بزنید.";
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

    private string TsfInstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PersianVoiceTyping", "Tsf");
    private string TsfInstallMarker => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PersianVoiceTyping", "tsf-installed.flag");
    private string TsfDeclinedMarker => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PersianVoiceTyping", "tsf-declined.flag");

    private async Task OfferTsfSetupIfNeededAsync()
    {
        if (File.Exists(TsfInstallMarker) || File.Exists(TsfDeclinedMarker)) return;
        await InstallTsfAsync();
    }

    private async Task InstallTsfAsync()
    {
        var answer = MessageBox.Show(
            "برای تایپ مستقیم در برنامه‌هایی مانند Word و Telegram، برنامه باید سرویس ورودی متن Windows (TSF) را برای حساب کاربری فعلی ثبت کند.\\n\\nاین کار معمولاً به دسترسی مدیر سیستم نیاز ندارد و اجازه کنترل عمومی رایانه نیست. برنامه‌های اجراشده با دسترسی بالاتر ممکن است همچنان محدود باشند.\\n\\nآیا اجازه می‌دهید؟",
            "فعال‌سازی تایپ در برنامه‌های دیگر", MessageBoxButton.YesNo, MessageBoxImage.Question);
        var markerDirectory = Path.GetDirectoryName(TsfInstallMarker)!;
        Directory.CreateDirectory(markerDirectory);
        if (answer != MessageBoxResult.Yes)
        {
            File.WriteAllText(TsfDeclinedMarker, DateTime.UtcNow.ToString("O"));
            StatusText.Text = "ثبت TSF انجام نشد؛ تایپ در برنامه‌های دیگر فعال نیست.";
            return;
        }

        try
        {
            var sourceX64 = Path.Combine(AppContext.BaseDirectory, "Tsf", "x64", "PersianVoiceTypingTsf.dll");
            var sourceX86 = Path.Combine(AppContext.BaseDirectory, "Tsf", "x86", "PersianVoiceTypingTsf.dll");
            if (!File.Exists(sourceX64) || !File.Exists(sourceX86))
                throw new FileNotFoundException("فایل‌های سرویس TSF در بسته برنامه پیدا نشدند.");
            Directory.CreateDirectory(TsfInstallDirectory);
            var targetX64 = Path.Combine(TsfInstallDirectory, "PersianVoiceTypingTsf-x64.dll");
            var targetX86 = Path.Combine(TsfInstallDirectory, "PersianVoiceTypingTsf-x86.dll");
            File.Copy(sourceX64, targetX64, true);
            File.Copy(sourceX86, targetX86, true);

            var regsvr64 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "regsvr32.exe");
            var regsvr32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "regsvr32.exe");
            await RegisterTsfDllAsync(regsvr64, targetX64);
            await RegisterTsfDllAsync(regsvr32, targetX86);
            File.WriteAllText(TsfInstallMarker, DateTime.UtcNow.ToString("O"));
            if (File.Exists(TsfDeclinedMarker)) File.Delete(TsfDeclinedMarker);
            StatusText.Text = "سرویس TSF برای این حساب ثبت شد. برای فعال‌شدن، از نوار زبان ویندوز صفحه‌کلید Persian Voice Typing را انتخاب کنید؛ ممکن است خروج و ورود مجدد به ویندوز لازم باشد.";
            MessageBox.Show("ثبت سرویس انجام شد. از نوار زبان ویندوز، صفحه‌کلید «Persian Voice Typing» را انتخاب کنید. ممکن است لازم باشد یک‌بار از حساب ویندوز خارج شوید و دوباره وارد شوید.", "ثبت TSF", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "فعال‌سازی TSF ناموفق بود: " + ex.Message;
            MessageBox.Show("فعال‌سازی سرویس تایپ ویندوز انجام نشد:\\n" + ex.Message, "خطا در فعال‌سازی TSF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static async Task RegisterTsfDllAsync(string regsvrPath, string dllPath)
    {
        if (!File.Exists(regsvrPath)) throw new FileNotFoundException("ابزار ثبت سرویس ویندوز پیدا نشد.", regsvrPath);
        var start = new ProcessStartInfo(regsvrPath, "/s \"" + dllPath + "\"") { UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("اجرای regsvr32 ناموفق بود.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException("ثبت یکی از نسخه‌های TSF ناموفق بود. کد خروج: " + process.ExitCode);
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

        // Capture the foreground application before any asynchronous WebView work.
        _targetWindow = GetForegroundWindow();
        GetWindowThreadProcessId(_targetWindow, out _targetProcessId);
        if (_targetWindow == _appWindow || _targetWindow == IntPtr.Zero)
        {
            StatusText.Text = "ابتدا در برنامه مقصد روی محل تایپ کلیک کنید و سپس Ctrl+Space را بزنید.";
            return;
        }
        try
        {
            // Keep the global-hotkey path short: select the configured language and
            // activate the microphone in one WebView round-trip. The previous fixed
            // 600 ms delay made every start feel sluggish.
            var startResult = await TinyAsrView.CoreWebView2.ExecuteScriptAsync(@"(() => {
              const model = document.getElementById('model');
              if (!model) return 'no-model-control';
              const opt = [...model.options].find(o => /Persian/i.test(o.text));
              if (!opt) return 'persian-model-not-found';
              model.value = opt.value;
              model.dispatchEvent(new Event('change', {bubbles:true}));
              const lang = document.getElementById('lang');
              if (lang) { lang.value = 'fa'; lang.dispatchEvent(new Event('change', {bubbles:true})); }
              const mic = document.getElementById('mic');
              if (!mic) return 'no-microphone-control';
              mic.click();
              return 'started';
            })();");
            if (!startResult.Contains("started", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "شروع ضبط انجام نشد: " + startResult;
                return;
            }
            _recording = true;
            _lastText = "";
            _insertedStableText = "";
            StartButton.Content = "توقف و درج متن";
            StatusText.Text = "در حال گوش‌دادن... متن تأییدشده به‌صورت تدریجی در برنامه مقصد درج می‌شود.";
        }
        catch (Exception ex) { StatusText.Text = "شروع ضبط ناموفق بود: " + ex.Message; }
    }

    private void HandleLiveText(string live, string stable)
    {
        _lastText = live;
        TranscriptBox.Text = live;
        TranscriptBox.ScrollToEnd();

        // Keep external insertion restricted to TinyASR's frozen prefix. Open/tail
        // hypotheses are revised by the recognizer and must not be appended as final text.
        if (string.IsNullOrEmpty(stable)) return;
        if (stable.StartsWith(_insertedStableText, StringComparison.Ordinal))
        {
            var delta = stable.Substring(_insertedStableText.Length);
            if (!string.IsNullOrEmpty(delta) && _targetWindow != IntPtr.Zero)
            {
                _ = SendTextToTsfAsync(delta);
                _insertedStableText = stable;
            }
        }
        else if (!string.IsNullOrEmpty(_insertedStableText))
        {
            StatusText.Text = "هشدار: موتور متن تأییدشده قبلی را اصلاح کرد؛ برای جلوگیری از متن تکراری، درج زنده متوقف شد.";
            _recording = false;
            StartButton.Content = "شروع دیکته";
        }
    }

    private async Task StopDictationAsync(bool insertText)
    {
        try { await TinyAsrView.CoreWebView2.ExecuteScriptAsync("document.getElementById('mic')?.click();"); } catch { }
        _recording = false;
        StartButton.Content = "شروع دیکته";
        await Task.Delay(150);
        // TinyASR sends its final committed events through WebMessageReceived on stop.
        // The transcript shown in the app is the committed text received from that stream.
        StatusText.Text = insertText
            ? "دیکته متوقف شد؛ متن نهایی ارسال شد."
            : "ضبط متوقف شد.";
    }

    private void EnsureTsfPipeServer(uint processId)
    {
        if (processId == 0 || _pipeCts is null) return;
        _tsfPipeTasks.GetOrAdd(processId, pid => Task.Run(() => TsfPipeServerLoopAsync(pid, _pipeCts.Token)));
    }

    private async Task TsfPipeServerLoopAsync(uint processId, CancellationToken token)
    {
        var queue = _tsfPendingText.GetOrAdd(processId, _ => new ConcurrentQueue<string>());
        var pipeName = $"PersianVoiceTyping-Tsf-{processId}";
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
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
                        await pipe.WriteAsync(new byte[] { 10 }, token).ConfigureAwait(false);
                        await pipe.FlushAsync(token).ConfigureAwait(false);
                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { if (token.IsCancellationRequested) break; }
            catch (IOException) { }
            catch (Exception ex) { await Dispatcher.InvokeAsync(() => StatusText.Text = "ارتباط سرویس TSF قطع شد: " + ex.Message); }
            finally { pipe?.Dispose(); }
        }
        _tsfPipeTasks.TryRemove(processId, out _);
    }

    private Task SendTextToTsfAsync(string text)
    {
        if (_targetProcessId == 0 || string.IsNullOrEmpty(text)) return Task.CompletedTask;
        var queue = _tsfPendingText.GetOrAdd(_targetProcessId, _ => new ConcurrentQueue<string>());
        queue.Enqueue(text.Replace("\r", "").Replace("\n", " "));
        EnsureTsfPipeServer(_targetProcessId);
        return Task.CompletedTask;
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