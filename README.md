# Jarvis Hologram

A native Windows holographic AI assistant built with **C# / .NET 10 / WinUI 3**.

Jarvis runs as a floating-glass hologram interface with a blue energy core,
live agenda / memory / system cards, a glass chat panel, voice control and a
3D hologram stage. It is a personal desktop assistant, not a web app: no
browser, Electron, Tauri or WebView.

![Jarvis hologram interface](docs/screenshot.png)

> Screenshot placeholder: add `docs/screenshot.png` from a local run. Binary
> scene assets are not committed to this repository (see
> [docs/ASSETS.md](docs/ASSETS.md)).

## Features

- **Hologram UI** — blue (default) and orange glass themes, floating
  Agenda / Memory / System / Clock cards, glass chat panel with bubbles,
  timestamps and mouse-wheel scroll, window mode with `F11` fullscreen toggle,
  tray icon and `Ctrl+Space` show/hide from any app.
- **Brain** — Gemini main with local Ollama (`llama3.2:3b`) backup, local
  intents first, last-12-turn chat history in SQLite. The Gemini key is
  pasted by the user in Settings only and stored DPAPI-encrypted on the PC.
  Questions never run tools; real web search via `search online ...`.
- **Understanding** — typo-tolerant commands, broken grammar and roman
  Bengali/Hindi mix (`seting open karo`, `sho me a care`), showing
  "Understood as: ..." while keeping arguments such as remembered facts and
  passwords verbatim.
- **Voice** — wake word ("Jarvis, ..."), push-to-talk, local Whisper speech
  recognition, Piper text-to-speech replies with barge-in.
- **3D holograms** — 50 built-in procedural objects plus a web model library:
  an unknown object is searched on curated free glTF sources, downloaded as a
  validated `.glb`, shown, and cached in the local library for instant
  offline use. Premium GLB models for car and normal man/woman, Hologram and
  Realistic modes, drag rotate / wheel zoom / right-drag pan, front/back/
  left/right/top/bottom views, wireframe, colour and size commands, model
  info panel, adaptive LOD for smooth rotation on integrated GPUs.
- **Windows tools with policy** — app/folder opening, system status, volume,
  reminders, notes, file search; risky actions need Approve/Deny, shell is
  blocked, every tool call is audit-logged.
- **Agents and memory** — `remember that ...`, memory search, chat search,
  multi-step agents with per-step approval, routines and JSON skills.
- **Defensive cyber mode** — security status, listening ports, startup
  programs, WiFi info, scope-gated localhost/LAN checks with approval,
  hash/password/encode/JWT tools, tutor and quiz. Defensive and authorised
  use only; no exploit, brute-force or credential-capture features.
- **Production** — first-run setup, health check, backup export (never
  including the brain key), autostart toggle (off by default), safe mode,
  user-scope no-admin installer with uninstaller.

## Quick commands

```text
show me a car            realistic mode        rotate 360
show a human look like   show a woman          front view
search online cyber news remember that ...     morning briefing
security status          list objects          model info
settings                 theme orange          core
```

## Build

Requirements: Windows 10/11 x64 and the **.NET 10 SDK**.

```powershell
dotnet publish src\Jarvis.App\Jarvis.App.csproj -c Release -r win-x64 --self-contained
```

Notes:

- Scene/icon binary assets (`src/Jarvis.App/Assets/*.png`, `*.ttf`,
  `jarvis.ico`) are generated locally and are not in this repo; see
  [docs/ASSETS.md](docs/ASSETS.md) and the scripts in `scripts/`.
- Voice models (Whisper `ggml-base.en`, Piper voice) are downloaded by
  `scripts/setup-voice.ps1`, not committed.
- Downloaded 3D models are cached at runtime under
  `%LOCALAPPDATA%\JarvisNew\models\library` with source/licence metadata.
- `scripts/build.ps1` is the maintainer's full build + installer script;
  review its paths before running it on another machine.
- The installer source is in `installer/JarvisNewSetup.cs` (user-scope, no
  admin, unsigned — SmartScreen warning expected).

## Privacy and safety

- No API keys, chat history, memory, agenda or personal data are in this
  repository. Runtime data stays in `%LOCALAPPDATA%\JarvisNew` on the PC.
- The Gemini key is entered in the app Settings only, never in chat or code.
- File/screen reading asks approval, dropped files are never executed, and
  sensitive replies (passwords, JWTs) are never saved, spoken or exported.
- Cyber features are defensive/authorised only, with explicit scope
  approval for any network check beyond localhost.

## Third-party components and licences

- Microsoft Windows App SDK, Win2D, Microsoft.Data.Sqlite — Microsoft licences.
- NAudio, Whisper.net, SixLabors.ImageSharp — see their project licences.
- Whisper model: OpenAI Whisper (MIT), via whisper.cpp ggml conversion.
- Piper voice: rhasspy/piper, `en_GB-northern_english_male-medium`.
- 3D models downloaded at runtime keep their own licences (for example
  Khronos glTF Sample Assets CC0/CC-BY, three.js examples); the licence and
  source are stored next to each cached model and shown in the app.
- Orbitron and Rajdhani fonts are SIL Open Font License fonts, generated
  into the local Assets folder, not committed here.

This project's own code is published for viewing and personal use; no
open-source licence is granted yet unless a `LICENSE` file is added.
