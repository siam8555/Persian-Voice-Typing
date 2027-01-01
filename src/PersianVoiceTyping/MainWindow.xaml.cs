using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using System.IO;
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
    private IntPtr _appWindow = IntPtr.Zero;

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
                    if (root.TryGetProperty("type", out var type) && type.GetString() == "committed" &&
                        root.TryGetProperty("text", out var textValue))
                        HandleCommittedText(textValue.GetString() ?? "");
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

                // Observe only TinyASR's frozen/committed span. Partial words remain inside
                // its open/tail spans and are deliberately not sent to the text input layer.
                await TinyAsrView.CoreWebView2.ExecuteScriptAsync(@"(() => {
                  const out = document.getElementById('out');
                  if (!out || window.__pvtObserverInstalled) return;
                  window.__pvtObserverInstalled = true;
                  let last = '';
                  const send = () => {
                    const frozen = out.children[0];
                    const text = frozen && !frozen.classList.contains('empty') ? (frozen.innerText || '') : '';
                    if (text !== last) {
                      last = text;
                      window.chrome.webview.postMessage({type:'committed', text});
                    }
                  };
                  new MutationObserver(send).observe(out, {subtree:true, childList:true, characterData:true});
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
        menu.Items.Add("خروج", null, (_, _) => ExitApplication());
        _tray = new Forms.NotifyIcon { Icon = Drawing.SystemIcons.Application, Text = "تایپ صوتی فارسی", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    private void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }

    private void ExitApplication()
    {
        _closing = true;
        if (_source is not null) UnregisterHotKey(_source.Handle, HotkeyId);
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
        if (_targetWindow == _appWindow || _targetWindow == IntPtr.Zero)
        {
            StatusText.Text = "ابتدا در برنامه مقصد روی محل تایپ کلیک کنید و سپس Ctrl+Space را بزنید.";
            return;
        }
        try
        {
            var selection = await TinyAsrView.CoreWebView2.ExecuteScriptAsync(@"(() => {
              const model = document.getElementById('model');
              if (!model) return 'no-model-control';
              const opt = [...model.options].find(o => /Persian/i.test(o.text));
              if (!opt) return 'persian-model-not-found';
              model.value = opt.value;
              model.dispatchEvent(new Event('change', {bubbles:true}));
              const lang = document.getElementById('lang');
              if (lang) { lang.value = 'fa'; lang.dispatchEvent(new Event('change', {bubbles:true})); }
              return 'selected';
            })();");
            await Task.Delay(600);
            await TinyAsrView.CoreWebView2.ExecuteScriptAsync("document.getElementById('mic')?.click();");
            _recording = true;
            _lastText = "";
            _insertedStableText = "";
            StartButton.Content = "توقف و درج متن";
            StatusText.Text = "در حال گوش‌دادن... متن پس از توقف در محل نشانگر برنامه مقصد درج می‌شود.";
        }
        catch (Exception ex) { StatusText.Text = "شروع ضبط ناموفق بود: " + ex.Message; }
    }

    private void HandleCommittedText(string stable)
    {
        _lastText = stable;
        TranscriptBox.Text = stable;
        TranscriptBox.ScrollToEnd();

        if (string.IsNullOrEmpty(stable)) return;
        if (stable.StartsWith(_insertedStableText, StringComparison.Ordinal))
        {
            var delta = stable.Substring(_insertedStableText.Length);
            if (!string.IsNullOrEmpty(delta) && _targetWindow != IntPtr.Zero)
            {
                PasteIntoTarget(delta, _targetWindow);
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
            ? "دیکته متوقف شد؛ متن تأییدشده هنگام صحبت و بخش پایانی هنگام توقف درج شد."
            : "ضبط متوقف شد.";
    }

    private void PasteIntoTarget(string text, IntPtr target)
    {
        if (string.IsNullOrEmpty(text) || !IsWindow(target)) return;
        try
        {
            uint targetPid;
            uint targetThread = GetWindowThreadProcessId(target, out targetPid);
            uint currentThread = GetCurrentThreadId();
            bool attached = false;
            try
            {
                if (targetThread != 0 && targetThread != currentThread)
                    attached = AttachThreadInput(currentThread, targetThread, true);

                // Foreground activation is restricted by Windows. Never inject text unless
                // the intended destination is verifiably the foreground window.
                bool activated = SetForegroundWindow(target);
                Thread.Sleep(180);
                IntPtr foreground = GetForegroundWindow();
                if (foreground != target)
                {
                    uint foregroundPid;
                    GetWindowThreadProcessId(foreground, out foregroundPid);
                    StatusText.Text =
                        $"درج ایمن متوقف شد: پنجره مقصد فعال نشد. مقصد PID={targetPid}، پنجره فعال PID={foregroundPid}، SetForegroundWindow={activated}.";
                    return;
                }

                // Send UTF-16 code units only after verifying the foreground target.
                // This diagnostic build intentionally avoids typing into an unintended window.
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
                    throw new InvalidOperationException(
                        $"ارسال ورودی یونیکد ناموفق بود (ارسال‌شده: {sent} از {inputs.Length}، کد خطا: {error}). " +
                        "سطح دسترسی برنامه مقصد را با برنامه تایپ صوتی یکسان کنید.");
                }
            }
            finally
            {
                if (attached) AttachThreadInput(currentThread, targetThread, false);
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