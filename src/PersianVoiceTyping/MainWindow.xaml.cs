using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PersianVoiceTyping;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0x5056;
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const uint VkSpace = 0x20;
    private const string TinyAsrUrl = "https://dkaraush.github.io/tinyasr/web/";
    private HwndSource? _source;
    private bool _recording;
    private string _lastTranscript = "";
    private CoreWebView2? _web;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            if (_source is not null) UnregisterHotKey(_source.Handle, HotkeyId);
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            _source = HwndSource.FromHwnd(handle);
            _source.AddHook(WndProc);
            if (!RegisterHotKey(handle, HotkeyId, ModControl | ModAlt, VkSpace))
                StatusText.Text = "ثبت میانبر ناموفق بود؛ احتمالاً برنامه دیگری از آن استفاده می‌کند.";

            var environment = await CoreWebView2Environment.CreateAsync();
            // WebView2 is initialized in a dedicated hidden control in the next integration milestone.
            // Keep this failure explicit rather than pretending speech recognition is already connected.
            StatusText.Text = "پوسته ویندوز آماده است. مرحله اتصال WebView2 و موتور TinyASR در حال تکمیل است.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "راه‌اندازی ناموفق: " + ex.Message;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmHotkey = 0x0312;
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _ = ToggleRecordingAsync();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private async Task ToggleRecordingAsync()
    {
        if (_web is null)
        {
            StatusText.Text = "اتصال TinyASR هنوز آماده نیست؛ این میانبر پس از تکمیل موتور فعال می‌شود.";
            return;
        }
        var script = _recording
            ? "document.getElementById('mic')?.click();"
            : "document.getElementById('mic')?.click();";
        await _web.ExecuteScriptAsync(script);
        _recording = !_recording;
        StatusText.Text = _recording ? "در حال گوش‌دادن..." : "ضبط متوقف شد.";
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var data = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            if (data.RootElement.TryGetProperty("text", out var text))
            {
                _lastTranscript = text.GetString() ?? "";
                Dispatcher.Invoke(() => TranscriptBox.Text = _lastTranscript);
            }
        }
        catch { /* Ignore malformed bridge messages. */ }
    }
}