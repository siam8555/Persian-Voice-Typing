# Persian Voice Typing for Windows

A Windows desktop voice-typing utility intended to provide Persian and English speech-to-text in any focused text field.

## Planned behavior

- Global shortcut: `Ctrl + Alt + Space` to start/stop dictation.
- System-tray operation.
- Live transcription preview.
- Insert recognized text into the currently focused application.
- TinyASR (`en-fa`) as the speech-recognition engine.

## Important implementation notes

This repository is the application source, not a prebuilt or tested installer. The first implementation must verify the actual TinyASR web/API integration rather than assume page element IDs or undocumented browser behavior.

The target machine is Windows 10 (64-bit). Keep memory and CPU usage modest; the initial target hardware includes 12 GB RAM and an NVIDIA GeForce 940MX.

## Build status

Initial project setup. No release executable is published yet.

## References

- TinyASR source: https://github.com/dkaraush/tinyasr
- TinyASR model: https://huggingface.co/TelegramMessenger/TinyASR
- TinyASR integration notes: https://huggingface.co/TelegramMessenger/TinyASR/blob/main/INTEGRATION.md
