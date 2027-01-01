using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint flags);

    private const uint KLF_ACTIVATE = 0x00000001;
    private const uint KLF_SUBSTITUTE_OK = 0x00000002;

    [DllImport("PersianVoiceTypingTsf.dll", EntryPoint = "PVT_ActivateProfileForCurrentThread",
        ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    private static extern int ActivateTsfProfile();

    [STAThread]
    public static int Main()
    {
        var app = new Application();
        var editor = new TextBox
        {
            AcceptsReturn = true,
            FontSize = 22,
            Margin = new Thickness(20),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var window = new Window
        {
            Title = "Persian Voice Typing TSF integration test",
            Width = 600,
            Height = 260,
            Content = editor
        };
        window.Loaded += async (_, _) =>
        {
            var resultPath = Environment.GetEnvironmentVariable("PVT_TSF_TEST_RESULT")
                ?? Path.Combine(AppContext.BaseDirectory, "tsf-integration-result.txt");
            try
            {
                window.Activate();
                editor.Focus();
                Keyboard.Focus(editor);
                await Task.Delay(300);

                var pid = Environment.ProcessId;
                var tid = GetCurrentThreadId();
                var pipeName = $"PersianVoiceTyping-Tsf-{pid}-{tid}";
                await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                var connection = pipe.WaitForConnectionAsync();

                // Activate Persian as the current input language first; TSF rejects
                // ActivateLanguageProfile when its language is not currently active.
                var keyboard = LoadKeyboardLayout("00000429", KLF_ACTIVATE | KLF_SUBSTITUTE_OK);
                if (keyboard == IntPtr.Zero)
                    throw new InvalidOperationException("Persian keyboard layout could not be loaded. Win32=" + Marshal.GetLastWin32Error());

                var hr = ActivateTsfProfile();
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                await connection.WaitAsync(TimeSpan.FromSeconds(20));
                var hello = new byte[32];
                var helloCount = await pipe.ReadAsync(hello).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (!Encoding.ASCII.GetString(hello, 0, helloCount).StartsWith("READY", StringComparison.Ordinal))
                    throw new InvalidOperationException("TSF activation handshake was not received.");

                // Simulate live partial hypotheses: the second snapshot must replace
                // the first dictation range rather than append duplicate words.
                var commands = Encoding.UTF8.GetBytes("B\nUسلام\nUسلام دنیا\nE\n");
                await pipe.WriteAsync(commands);
                await pipe.FlushAsync();

                var expected = "سلام دنیا";
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline && editor.Text != expected)
                    await Task.Delay(25);
                if (editor.Text != expected)
                    throw new InvalidOperationException($"TSF live replacement failed. Expected '{expected}', actual '{editor.Text}'");

                File.WriteAllText(resultPath, "PASS: TSF connected, acknowledged activation, inserted a live hypothesis, replaced it with a revised hypothesis, and ended the session without duplicate text.");
                app.Shutdown(0);
            }
            catch (Exception ex)
            {
                try
                {
                    var nativeLog = Path.Combine(Path.GetTempPath(), "PersianVoiceTyping-TsfRegister-" + Environment.ProcessId + ".log");
                    var details = File.Exists(nativeLog) ? Environment.NewLine + File.ReadAllText(nativeLog) : Environment.NewLine + "Native TSF log not found: " + nativeLog;
                    File.WriteAllText(resultPath, "FAIL: " + ex + details);
                }
                catch { }
                app.Shutdown(1);
            }
        };
        return app.Run(window);
    }
}
