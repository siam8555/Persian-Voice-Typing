# Persian Voice Typing for Windows

Offline Persian/English speech-to-text for Windows. The application uses TinyASR for recognition and a native Windows Text Services Framework (TSF) text service for insertion into the focused text context.

## Current architecture

- Global shortcut: `Ctrl + Space` starts/stops dictation.
- System-tray operation.
- Live hypothesis preview in the app window.
- Stable/committed recognition segments are sent to the focused application through TSF.
- Separate x86 and x64 TSF components are built for 32-bit and 64-bit host applications.
- TinyASR runtime and Persian/VAD models are bundled for offline recognition.

## First-run installation and Windows permissions

The Windows Setup installer requests administrator approval through the standard UAC prompt during installation, then places the native components under Program Files and registers both architectures. If using the portable build instead, the app asks for consent on first launch and then requests UAC approval. TSF registration is machine-wide; it is not a blanket permission to control other applications.

This is not a blanket permission to control every application. The TSF service inserts text into the active TSF document context. Applications using non-TSF/custom text controls may not accept TSF insertion. Windows integrity-level restrictions can also prevent interaction with elevated applications when the voice-typing app is not elevated.

After registration, select **Persian Voice Typing** from the Windows input-language/keyboard indicator. A sign-out/sign-in may be required before the profile appears. If setup was declined, use the tray menu item **فعال‌سازی تایپ در برنامه‌های دیگر** to try again.

To remove the native TSF registration, run `Uninstall-Tsf.ps1` from an elevated PowerShell window in the published package.

## Build

GitHub Actions builds:
1. The native TSF service for x64 and Win32.
2. The self-contained .NET 8 WPF app for Windows x64.
3. A package containing the offline TinyASR engine, models, TSF libraries, and setup scripts.

A successful CI build verifies compilation and package contents. It does not by itself prove text insertion in every third-party application; real-device testing is still required.

## References

- [TinyASR source](https://github.com/dkaraush/tinyasr)
- [TinyASR model](https://huggingface.co/TelegramMessenger/TinyASR)
- [Microsoft TSF text-service registration](https://learn.microsoft.com/en-us/windows/win32/tsf/text-service-registration)
- [Microsoft TSF 64-bit considerations](https://learn.microsoft.com/en-us/windows/win32/tsf/64-bit-platform-considerations)
