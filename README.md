<h1 align="center">WAFluent</h1>

<h3 align="center">
  A native WhatsApp client for Windows 11<br>
  WinUI 3, no browser engine, &lt;250 MB of memory
</h3>

<p align="center">
  <img alt="version v0.1.0" src="https://img.shields.io/badge/version-v0.1.0-0969da">
  <img alt="memory under 250 MB" src="https://img.shields.io/badge/memory-%3C250%20MB-8250df">
  <img alt="platform Windows 11" src="https://img.shields.io/badge/platform-Windows%2011-db2777">
  <img alt="license MIT" src="https://img.shields.io/badge/license-MIT-e11d48">
</p>

<p align="center">
  <img alt="WAFluent with a chat open, dark theme" src="docs/screenshots/chat-dark.jpg">
</p>

<p align="center"><sub>Screenshots show the app's built-in sample chats, not a real account.</sub></p>

> [!WARNING]
> WAFluent is unofficial and not affiliated with WhatsApp or Meta. Unofficial clients can get accounts suspended;
> use a spare number while trying it.

## Install

1. Download the latest installer from [Releases](https://github.com/theduardomaciel/WAFluent/releases) — the file is `WAFluent-<version>-setup.exe` — and run it. Windows may show "Windows protected your PC" because the installer isn't signed; choose **More info → Run anyway**.
2. Open WAFluent and scan the QR code with your phone: **WhatsApp → Settings → Linked devices → Link a device**.

It installs for your user only, with no admin prompt, and needs nothing else installed. Requires Windows 10 version 2004 or later, 64-bit. No phone handy? Start it with `--sample` to open on placeholder chats. Updates arrive from inside the app: **Settings → About → Check for updates**.

## Features

- **Chats**: your real chats after linking with a QR code, with photos, videos, GIFs, stickers, voice notes, documents, polls and locations.
- **Messages**: reply, react, forward, pin, star, edit, delete and mention. Swipe a message to reply.
- **Calls**: voice and video calls with one person, call history, favourites and call links.
- **Status and Channels**: read your contacts' updates and the channels you follow.
- **Windows**: notifications you can reply from, a tray icon, light and dark themes.
- **Updates**: the app checks this fork's releases and installs the new version itself, with the notes of what changed
  (**Settings → About**), so a new version no longer means coming back here for the installer.

Group calls and posting your own status aren't supported yet.

## Memory

WAFluent uses **&lt;250 MB of RAM** at idle, app and backend together. WhatsApp Desktop can take up to 1.2 GB.

## Build

You need the .NET 10 SDK and Rust (`rustup`) on Windows 10 2004 or later.

```powershell
cd src
dotnet build -p:Platform=x64
.\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\WAFluent.exe
```

Add `--sample` to open the app on placeholder chats without linking a phone.

<details>
<summary>Optional files and the installer</summary>

Two optional files are not in the repo. The app builds and runs without them:

- `giphy.key`: your own [GIPHY API key](https://developers.giphy.com/) on one line, in `%LOCALAPPDATA%\WAFluent\`, next to `WAFluent.exe`, or — for now — built in from `src/giphy.key` (not in git). A release built with that file gives every copy the same key, which is why it is due to go; your own key always wins over it.
- `src/Assets/Fonts/AppleColorEmoji.ttf`: an emoji font of your choice saved under that name. Without it, Windows' emoji are used.

To make the installer (`dist\WAFluent-<version>-setup.exe`) you also need [Inno Setup 6](https://jrsoftware.org/isinfo.php):

```powershell
cd src
dotnet build -c Release -p:Platform=x64 --self-contained true -p:Version=0.1.0
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" ..\tools\installer.iss
```

</details>

## How it works

`src/` is the WinUI app you see. `core/` is a small Rust program, built on
[whatsapp-rust](https://crates.io/crates/whatsapp-rust), that handles pairing, encryption and the connection to WhatsApp.
The app starts the core and the two talk over JSON lines.

Your chats and the link to your phone stay on your PC in `%LOCALAPPDATA%\WAFluent`.
**Profile → Log out** unlinks the device and deletes them.

<details>
<summary>More screenshots</summary>

| Light theme | Calls |
|---|---|
| ![Light theme](docs/screenshots/chat-light.jpg) | ![Calls: favourites, recent calls and a contact's call history](docs/screenshots/calls.jpg) |
| **Channels** | **Status** |
| ![A channel's posts with reactions and forward counts](docs/screenshots/channels.jpg) | ![Status: your contacts' updates](docs/screenshots/status.jpg) |

</details>

## Credits

- [whatsapp-rust](https://crates.io/crates/whatsapp-rust): the WhatsApp connection.
- [emojibase](https://github.com/milesj/emojibase) (MIT): emoji names and shortcodes.
- [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon) (MIT): the tray icon.
- Chat wallpaper: WhatsApp's doodle tiles ([source](https://gist.github.com/abdurrahmanekr/2747d704edec93a06e454eba2653e0df)).
- Screenshot background: a photo by [Milad Fakurian](https://unsplash.com/@fakurian) on [Unsplash](https://unsplash.com/photos/E8Ufcyxz514).

## License

[MIT](LICENSE). The copy of whatsapp-rust in `core/vendor` is MIT too, under its own [licence](core/vendor/whatsapp-rust/LICENSE).
WhatsApp's name and artwork belong to their owners and are not covered by this licence.
