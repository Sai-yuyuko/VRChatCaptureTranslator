# VRChat Capture Translator

> **日本語概要**: VRChat（SteamVR / Virtual Desktop 経由の Quest 3）および Windows デスクトップ上で、日本語・英語のテキストを範囲選択して中国語（簡体字）に翻訳表示する軽量オーバーレイツールです。Windows OCR でローカル文字認識を行い、キャプチャ画面上に翻訳結果を直接重ねて表示します。

A Windows overlay for selecting Japanese or English text in VRChat and translating it into Simplified Chinese. It supports Quest 3 through Virtual Desktop and SteamVR, plus mouse selection on the Windows desktop.

## Requirements

- A 64-bit Windows 10 or 11 PC with .NET Framework 4.8 or later and Windows OCR for the source language.
- SteamVR and PC VRChat for the headset overlay. Launch VRChat through SteamVR when using Virtual Desktop. [Virtual Desktop PCVR setup](https://www.vrdesktop.net/)
- An internet connection for translation. MyMemory accepts anonymous requests and applies usage limits. [MyMemory usage limits](https://mymemory.translated.net/doc/usagelimits.php)

## Use the overlay

1. On the PC, run `VRChatCaptureTranslator.exe` and enable **Allow online translation**.
2. In VRChat, double-press **X on the left Quest controller**. Aim at the text with the right controller, hold the right trigger, drag a box, and release to translate.
3. Read the translation over the original text on the captured frame. You can select another region on the same frame, or double-press left **X** to close it and capture again.

Choose **SteamVR left eye**, **SteamVR right eye**, or **VRChat window** under **Headset source**. Keep the VRChat window restored when using window capture. Use **Panel size** to make the preview larger or smaller.

For desktop capture, use **Capture desktop** or double-press **X** on the keyboard, then drag with the mouse. Use **Ctrl+C** to copy the latest translation, or **Esc** or right-click to close the capture. Clear **Show translations on the captured image** to use the separate results view with the original OCR text.

## Install Japanese OCR

Open **Windows languages** from the app and add Japanese with its basic typing component. To install both required Windows capabilities directly, run these commands from an administrator Command Prompt. [Microsoft OCR installation guide](https://learn.microsoft.com/en-us/windows/powertoys/text-extractor#install-an-ocr-language-pack) · [Windows language features](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/features-on-demand-language-fod#ocr)

```cmd
DISM.exe /Online /Add-Capability /CapabilityName:Language.Basic~~~ja-JP~0.0.1.0
DISM.exe /Online /Add-Capability /CapabilityName:Language.OCR~~~ja-JP~0.0.1.0
```

Then select **Refresh OCR** in the app. Restart Windows first if DISM requests it. For English OCR, use `en-US` in place of `ja-JP`.

## Privacy

The app captures a frame when you open the overlay and runs OCR locally on the selected region. If online translation is enabled, the app sends the recognized text to MyMemory over HTTPS. It keeps the source and panel settings and translation preference in `%LOCALAPPDATA%\VRChatCaptureTranslator`.

## Build from source

Use Visual Studio 2019 or later, or a matching Visual Studio Build Tools release, with the **.NET desktop build tools** workload and the C# compiler. The build runs in 64-bit PowerShell. It searches stable Visual Studio installations first and falls back to Preview installations. Use `-CompilerPath` to supply a specific .NET Framework C# compiler.

From the repository root, run the build script.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

The execution policy applies to the PowerShell process started for the build.

The build writes `dist\VRChatCaptureTranslator.exe`. Use `-Output` to choose a different path. The executable includes the SteamVR bindings, the Valve OpenVR client library, and both license texts.

The build looks for the Windows Runtime metadata partitions in `%WINDIR%\System32\WinMetadata`. For a Windows build agent with a different layout, pass `-WinMetadataDirectory` with the directory containing `Windows.Foundation.winmd`, `Windows.Globalization.winmd`, `Windows.Graphics.winmd`, `Windows.Media.winmd`, and `Windows.Storage.winmd`.

## License

The project source and documentation are licensed under the [MIT License](LICENSE), copyright 2026 Saigyouji UUZ. The app's tray menu includes the project license.

The bundled Valve OpenVR SDK v2.12.14 files are covered by their own [BSD 3-Clause license](third_party/openvr/LICENSE.txt). The build checks the bundled Windows x64 DLL against the pinned SHA-256. The third-party documentation lists official upstream paths, checksums, and commands for independent verification. [OpenVR provenance](third_party/openvr/README.md)
