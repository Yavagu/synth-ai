<table>
<tr>
<td width="38%" valign="middle">
  <h3>Synth</h3>
  <p><strong>Ask about what’s on your screen.</strong></p>
  <p>Synth is a Windows AI assistant. Hold a shortcut, ask a question out loud, and Synth shares the active window with your chosen assistant.</p>
  <p>Use ChatGPT, Gemini, or your own OmniRoute setup.</p>
</td>
<td width="62%" align="right" valign="middle">
  <img src="docs/readme/synth-hero.png" alt="The Synth rabbit beside a screen selection and a sound wave" width="560">
</td>
</tr>
</table>

<div align="center">

[![Download Synth](https://img.shields.io/badge/Download-Synth-F1AD79?labelColor=23272A&logo=github&style=for-the-badge)](https://github.com/Yavagu/synth-ai/releases/latest) [![Windows x64](https://img.shields.io/badge/Windows-x64-F1AD79?labelColor=23272A&style=for-the-badge)](#install-on-windows) [![License GPLv3](https://img.shields.io/badge/License-GPLv3-F1AD79?labelColor=23272A&style=for-the-badge)](LICENSE)

</div>

<p><img src="docs/readme/features-banner.png" alt="" width="100%"></p>

# Main features

- **Ask about a window** – *Hold a shortcut and speak. Synth sends your question with a screenshot of the active window.*
- **Select part of the screen** – *Share just the menu, error, or other detail you want to ask about.*
- **Type or talk** – *Type a message, attach an image, or use the microphone in the chat box. Synth can also read replies aloud.*
- **Dictate into other apps** – *Use Voiceline to speak into the app you’re typing in.*
- **Keep chats handy** – *Open past chats from the sidebar and choose whether to save new chats and images.*
- **Bring the rabbit along** – *Show the desktop pet while you ask a question, or turn it off in Settings.*

<img src="docs/readme/divider-peach.png" alt="" width="100%">

## Install on Windows

Open the [latest release](https://github.com/Yavagu/synth-ai/releases/latest) and choose a download for 64-bit Windows.

| Download | How to use it |
| --- | --- |
| **Full installer** | Run `synth-…-full-installer.exe` and open **Synth** from the Start menu. |
| **Mini installer** | Run `synth-…-mini-installer.exe`. It downloads and runs the full installer. |
| **Portable ZIP** | Extract `synth-…-portable-x64.zip` and open `Synth.exe` from the extracted folder. |

### Connect an assistant

**ChatGPT or Gemini**

1. Install Google Chrome if you need it. In Synth, select **Connect accounts** and then **Start setup**.
2. Follow the guide in Synth’s Chrome window. If the extension does not load on its own, turn on **Developer mode**, select **Load unpacked**, and choose the folder shown in Synth.
3. Sign in to ChatGPT and use **Give permission** to allow the microphone. You can add Gemini during setup or later with **Settings → Services & accounts → Set up Gemini**.
4. Pick **ChatGPT** or **Gemini** from the assistant menu at the top of Synth.

**OmniRoute**

In **Settings → Services & accounts**, select **OmniRoute**. Enter your **OmniRoute base URL**, choose a **Vision model ID** that accepts images, and add your **API key** if your server needs one. To turn speech into text on your PC, set up **Local Whisper** under **Settings → Voice & audio**.

<img src="docs/readme/divider-peach.png" alt="" width="100%">

## Try it

| What you want to do | Default shortcut |
| --- | --- |
| Ask about the window you’re using | Hold <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>Space</kbd>, speak, and release to ask. |
| Ask about part of the screen | Press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>S</kbd>, select an area, speak, and press <kbd>Left Shift</kbd> to ask. |
| Dictate into another app | Place the cursor in a text field. Hold <kbd>Right Shift</kbd>, speak, and release. |

Try asking **“What does this error mean?”** or **“Where do I click to change this setting?”**

For Voiceline, select a connected browser service in **Settings → Voiceline**.

### History and updates

- Open **Settings → Privacy & history** to choose what Synth saves. To clear past chats, use the trash button beside **History**.
- Screen questions send the capture to the assistant you selected. With **Local Whisper** in OmniRoute mode, Synth turns the audio into text on your PC and sends the text and image.
- Open **Settings → Updates → Check for updates**. If you use the portable ZIP, download a new copy from [Releases](https://github.com/Yavagu/synth-ai/releases).

<img src="docs/readme/divider-peach.png" alt="" width="100%">

## Build from source

Use Windows and the .NET 10 SDK. Run these commands from the root of your clone.

```powershell
dotnet build Synth.sln
dotnet run --project src/Synth.App/Synth.App.csproj
```

The desktop app is in [`src/Synth.App`](src/Synth.App), and the Chrome extension is in [`extension`](extension). If you find a bug, [open an issue](https://github.com/Yavagu/synth-ai/issues) with the steps to reproduce it.

## License

Synth uses the [GNU General Public License v3](LICENSE). See the [third-party notices](THIRD-PARTY-NOTICES.txt) for bundled components.
