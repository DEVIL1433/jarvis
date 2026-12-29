<div align="center">

# 🔵 JARVIS

### A native Windows holographic AI assistant

Voice · 3D holograms · memory · agents · defensive cyber tools

[![Release](https://img.shields.io/github/v/release/DEVIL1433/jarvis?color=00b7ff&label=release)](https://github.com/DEVIL1433/jarvis/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/DEVIL1433/jarvis/total?color=00b7ff)](https://github.com/DEVIL1433/jarvis/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078d4)](#install)
[![.NET](https://img.shields.io/badge/.NET-10-512bd4)](#build-from-source)
[![UI](https://img.shields.io/badge/UI-WinUI%203-00b7ff)](#architecture)
[![License](https://img.shields.io/badge/license-all%20rights%20reserved-lightgrey)](LICENSE)

### [⬇️ Download Jarvis for Windows](https://github.com/DEVIL1433/jarvis/releases/latest)

*User-scope installer, no admin needed. The installer is unsigned, so Windows SmartScreen may show a warning — choose “More info → Run anyway” only if you downloaded it from this repository.*

![Jarvis hologram interface](docs/screenshot.png)

</div>

Jarvis is a **native Windows desktop assistant** — not a web app. There is no
browser, Electron, Tauri or WebView. It runs as a floating-glass hologram
interface with a blue energy core, live agenda / memory / system cards, a
glass chat panel, voice control and an interactive 3D hologram stage.

Say **“Jarvis, show me a car”** and a detailed 3D model builds itself from
particles above the platform. Ask for something Jarvis does not have, and it
searches curated free 3D libraries, downloads a validated model, shows it,
and keeps it in its own library for instant offline use next time.

| Sports car — Realistic mode | Normal man — shirt + pant |
| --- | --- |
| ![Sports car hologram](docs/car.png) | ![Human hologram](docs/human.png) |

## ✨ Features

| Area | What Jarvis does |
| --- | --- |
| **Hologram UI** | Blue (default) and orange glass themes, floating Agenda / Memory / System / Clock cards, glass chat panel with bubbles, timestamps and scroll, window mode with `F11` fullscreen toggle, tray icon, `Ctrl+Space` show/hide from any app |
| **Brain** | All AI keys: pick **Gemini, OpenAI, Claude (Anthropic), Groq, OpenRouter, DeepSeek, Mistral** or any **custom OpenAI-compatible** endpoint in Settings/first-run wizard — per-provider encrypted (DPAPI) key + model, custom base URL, Test brain, delete key, real token streaming, vision only on supported provider/model. Local Ollama (`llama3.2:3b`) + offline knowledge fallback, local intents first, last-12-turn history in SQLite. Questions never run tools; real web search via `search online …` |
| **Understanding** | Typo-tolerant commands, broken grammar and roman Bengali/Hindi mix (`seting open karo`, `sho me a care`), general object intent for any visual ask (`how iroman look like, show me a diagram`, `elefant dekhao`) with honest X-style fallback for copyrighted characters, showing “Understood as: …” while keeping remembered facts and passwords verbatim |
| **Voice** | Wake word (“Jarvis, …”), push-to-talk, local Whisper speech recognition, Piper text-to-speech replies with barge-in. **Call Mode** (📞 button or `call mode` / `baat karo`): continuous Hindi/English/Roman conversation with VAD turn-taking, barge-in, short spoken replies and visible Listening/Thinking/Speaking state; corrections/preferences/names are saved to memory + rules + mistake notebook and applied next time (the local model does not retrain live — an API key makes the brain smarter) |
| **3D holograms** | 62 built-in objects + web model library (unknown object → generic online search → validated `.glb` → show → cache offline, 500 MB / 60-model LRU cap in Settings, dedupe, `library size` / `clear model cache`). Premium GLB car and normal man/woman, Hologram and Realistic modes, drag rotate / wheel zoom / right-drag pan, front/back/left/right/top/bottom views, wireframe, colour and size commands, model info panel, adaptive LOD for smooth rotation on integrated GPUs |
| **System control** | Full PC control, approval-gated: open any installed app, windows/type/click/media, file ops, Gmail read/summarize/send (prepare → confirm), visit/read/summarize websites, Facebook/Instagram post (prepare → confirm), market quotes + watchlist + paper trade (real trade prepare-only, no broker = no order). Permission Safe/Normal/Full, emergency stop `Ctrl+Shift+Esc` / `stop all`, audit log. Shell/admin blocked |
| **Windows tools** | App/folder opening, system status, volume, reminders, notes, file search — with an approval policy: risky actions need Approve/Deny, shell is blocked, every tool call is audit-logged |
| **Agents & memory** | `remember that …`, memory search, chat search, multi-step agents with per-step approval, routines and JSON skills |
| **Defensive cyber mode** | Security status, listening ports, startup programs, WiFi info, scope-gated localhost/LAN checks with approval, hash/password/encode/JWT tools, tutor and quiz. Defensive and authorised use only |
| **Files & screen** | Drop a file/photo/PDF to have it explained; “what is on my screen” asks approval every time and never saves the capture |
| **Production** | First-run setup, health check, backup export (never including AI provider keys), autostart toggle (off by default), safe mode, user-scope no-admin installer with uninstaller |

## 🚀 Install

1. Download **`JarvisNew-Setup-v5.9.7.exe`** from the
   [latest release](https://github.com/DEVIL1433/jarvis/releases/latest).
2. Run it — it installs for your user only, no admin password needed.
3. Open **Jarvis** from the Desktop shortcut.
4. First-run wizard (or `settings` anytime): pick your AI provider —
   Gemini, OpenAI, Claude, Groq, OpenRouter, DeepSeek, Mistral, or a custom
   OpenAI-compatible base URL + model — and paste its API key. Or choose
   local brain auto setup (Ollama) / offline only. Keys are stored encrypted
   (DPAPI) per provider on your PC, never in backups or logs. **Never paste
   API keys anywhere except the Jarvis Settings/wizard screen.**

Requirements: Windows 10/11 x64. Voice models are bundled in the installer,
so speech works offline after install.

## 🗣️ Quick commands

```text
Jarvis, show me a car        realistic mode        rotate 360
show a human look like       show a woman          front view
search online cyber news     remember that ...     morning briefing
security status              list objects          model info
settings                     theme orange          core
call mode                    call band karo        call notebook
system control help          gmail inbox           price AAPL
paper buy AAPL 2             stop all              audit log
brain health                 brain regression      error notebook
show solar system            select saturn         pause / rotate / reset solar
memory clean                 router decision ...   bad answer because ...
```

Spelling mistakes are fine — Jarvis works out what you meant.

## 🏗️ Architecture

```text
Voice / text ──► Understanding (fuzzy, roman Bengali, intent routing)
                      │
        ┌─────────────┼──────────────────┐
        ▼             ▼                  ▼
   Brain          Tool policy        3D engine
   Gemini main    L0 read            procedural meshes
   Ollama backup  L1 safe            web GLB library (validated, cached)
   local intents  L2 approve/deny    PBR-style shading, adaptive LOD
                  L3 blocked         Hologram / Realistic modes
        │             │                  │
        └─────────────┴──────────────────┘
                      ▼
        WinUI 3 glass UI · SQLite memory · audit log
```

- **Language / UI:** C# / .NET 10 / WinUI 3 + XAML
- **Rendering:** Win2D GPU canvas with a custom 3D pipeline (smooth normals,
  metallic/roughness-style shading, embedded glTF textures, skinning)
- **Models:** GLB / glTF, downloaded only from an https allowlist, size and
  triangle capped, external references refused, licence recorded
- **Voice:** local Whisper (speech-to-text) + Piper (text-to-speech)
- **Storage:** SQLite for chats, memory, reminders, tasks and audit log
- **IPC:** Named Pipes between the UI and the core process — no local web server

Source layout:

```text
src/Jarvis.App/     the application (UI, brain, voice, tools, 3D, cyber)
src/Jarvis.Core/    shared contracts
installer/          user-scope GUI installer source
scripts/            build, voice setup and asset-generation scripts
docs/               screenshots and asset notes
```

## 🔨 Build from source

Requirements: Windows 10/11 x64 and the **.NET 10 SDK**.

```powershell
dotnet publish src\Jarvis.App\Jarvis.App.csproj -c Release -r win-x64 --self-contained
```

Notes:

- Binary scene/icon assets are generated locally and are not committed;
  see [docs/ASSETS.md](docs/ASSETS.md) and the scripts in `scripts/`.
- Voice models are downloaded by `scripts/setup-voice.ps1`, not committed.
- Downloaded 3D models are cached at runtime under
  `%LOCALAPPDATA%\JarvisNew\models\library` with source/licence metadata.
- `scripts/build.ps1` is the maintainer's full build + installer script;
  review its paths before running it on another machine.

## 🔒 Privacy and safety

- No API keys, chat history, memory, agenda or personal data are in this
  repository. Runtime data stays in `%LOCALAPPDATA%\JarvisNew` on the PC.
- The Gemini key is entered in the app Settings only and stored
  DPAPI-encrypted on the PC — never in chat, code or backups.
- File/screen reading asks approval, dropped files are never executed, and
  sensitive replies (passwords, JWTs) are never saved, spoken or exported.
- Cyber features are defensive/authorised only, with explicit scope
  approval for any network check beyond localhost. There are no exploit,
  brute-force or credential-capture features.
- See [SECURITY.md](SECURITY.md) for reporting security issues.

## 🗺️ Roadmap

- [ ] Weather / news / calendar morning briefing with real data
- [ ] Bengali voice replies
- [ ] Phone control
- [ ] Code helper with copy/run-safe actions
- [ ] Study mode (networking lessons + quiz)
- [ ] More premium 3D models in the library
- [ ] Signed installer

## 🤝 Contributing

Bug reports and ideas are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md).
Please never include API keys, chat history or personal data in an issue.

## 📄 License

All rights reserved — published for viewing and personal use. See
[LICENSE](LICENSE). Third-party components keep their own licences
(Microsoft Windows App SDK / Win2D / Microsoft.Data.Sqlite, NAudio,
Whisper.net, SixLabors.ImageSharp, OpenAI Whisper MIT, rhasspy/piper, and
runtime-downloaded 3D models such as Khronos glTF Sample Assets CC0/CC-BY
and three.js examples, whose source and licence are stored next to each
cached model).

<div align="center">

Made with 💙 by [DEVIL1433](https://github.com/DEVIL1433)

</div>
