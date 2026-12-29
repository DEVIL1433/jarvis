# Changelog

All notable changes to Jarvis are documented here.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [5.9.7] - 2026-12-29

### Fixed
- Startup crash / black screen: Call Mode incoming-call panel state is now cached in a plain flag, so the background draw thread never touches XAML (0x8001010E wrong-thread crash). Hologram core, cards and Design B dock draw again on launch; safety guard added so a draw error can never close the app. Includes v5.9.4 clipboard, v5.9.5 study and v5.9.6 PC health. Publisher xdynamo25.

## [5.9.6] - 2026-12-29

### Added
- PC health (battery/charging, RAM/CPU heavy apps, disk, honest temperature, warning thresholds, charger reminder). Also includes v5.9.4 clipboard helper and v5.9.5 study mode plus. Final: Call Mode + avatar + incoming update call + morning briefing + screenshot explain + file finder + clipboard + study + PC health. Design B dock unchanged, Publisher xdynamo25.


## [5.9.4] - 2026-12-29

### Added
- Clipboard helper: explain/translate Hindi-English-Bengali on command, approval before reading, chat only, never auto-send.


## [5.9.3] - 2026-12-29

### Added
- File finder: natural search (mera resume kahan hai) in Documents/Downloads/Desktop, numbered matches, open only on confirm, never delete.


## [5.9.2] - 2026-12-29

### Added
- Screenshot explain: approval every time, memory-only capture, OCR/vision via brain, simple explain in user language (Hindi/Roman intents added), never save/send without approval.


## [5.9.1] - 2026-12-29

### Added
- Morning briefing on open once per day: weather (honest if unavailable), agenda/reminders, battery, brain status, spoken + shown, honorific + language mirror. Settings toggle.


## [5.9.0] - 2026-12-29

### Added
- Call Mode continuous conversation (VAD, barge-in, short replies, language mirror, corrections to memory/rules, mute/end, bye ends) with animated hologram avatar (lip-sync, blink, nod/lean/thinking/gesture, barge reaction). Incoming update call on laptop: reminder/briefing/important/project/mail/today, ringtone, Accept speaks update summary (honest if mail not connected), Decline message + snooze, quiet hours + important-only settings. Design B dock unchanged.


### Added
- **Call Mode** — continuous voice conversation: tap the 📞 button (or say `call mode` / `baat karo`), speak in Hindi/English/Roman mix, a short silence ends your turn (VAD), Jarvis answers short by voice and listens again. Speaking while Jarvis talks barges in and stops the reply (headphones work best). End with the End call button, `Esc`, or `call band karo`. Visible Listening/Thinking/Speaking state.
- Call adaptation: corrections (`nahi, mera matlab ...`), preferences, names and repeated mistakes are saved to memory + rules (`call-adaptation.json`, included in backups) + the mistake notebook, and applied to the next answers. Say `call notebook` to see what was learned. Honest note: the local model does not retrain live — it improves through memory/rules; adding an API key in Settings makes the brain smarter.

## [5.8.2] - 2026-12-28

### Fixed
- Brain setup is checked on every launch: if no cloud key and the local Ollama model is not verified ready, the setup wizard opens (reinstall/upgrade no longer skips it silently); if ready, a clear `Local brain ready: llama3.2:3b` (or cloud provider) status line shows. Settings button renamed to "Run brain setup again" with visible brain status.
- A downloaded hologram model always replaces the current object; a late/stale download can never overwrite a newer command (cat downloaded but the old rocket stayed on screen).
- `make the holo gram realistic`, `realistic mode`, `hologram mode`, wireframe and front/back/left/right/top/bottom views are mode commands for the current object — never an online object search (`hole glam` bug). Split words `holo gram` are understood as `hologram`.
- Always-visible Window / Full screen button (top-right); Esc exits full screen; fresh installs start in a normal window and the choice is remembered.
- Uninstaller auto-closes 3 seconds after PASS (Uninstall button hidden so it cannot be clicked again), black-box button repaint fixed, proper success exit code, registry uninstall entry verified removed and an app manifest added so Windows Program Compatibility Assistant no longer claims it 'might not have uninstalled correctly'.
- Settings microphone test (speak, Jarvis shows what it heard) and a clearer "mic se awaz nahi aayi" message with the Windows mic-permission path.

## [5.8.1] - 2026-12-23

### Added
- General object intent understanding: any visual ask (`show`, `diagram`, `picture`, `look like`, `dekhao`, typos, broken grammar, roman Bengali filler, token order) is resolved to the canonical object generically — no manual per-object adding. A small spelling dictionary plus phonetic key and guarded edit distance fixes misspellings (`elefant`→elephant, `dinosor`→dinosaur, `helcopter`→helicopter, `tajmahal`→taj mahal) while a misspelled proper name can never become a different common noun (`iroman` is Iron Man-style armor, never woman). Ambiguous/low-confidence asks clarify instead of downloading junk; questions and protected commands are never hijacked.
- Honest branded-character handling: copyrighted characters (Iron Man, Spider-Man, Superman, Batman, …) search a generic free style model and are labelled `X-style`, never fake-claimed as the exact model. Red/gold procedural armor is the honest fallback when no free usable model is found.
- Downloaded-model library size control: Settings cap (default 500 MB / 60 models), LRU auto-delete of oldest unused downloads over cap, dedupe by model+SHA256 (alias metadata, no duplicate copies), clean canonical names (no garbage names like `how-woman`), smaller-model preference in online ranking, `library size` and approval-gated `clear model cache` commands plus a Settings clear button. Pinned, user-imported and built-in objects are never auto-deleted.

### Fixed
- `how iroman look like, show me a diagram` was misread as "how woman lock like" and downloaded NormalWoman as `how-woman`. It now resolves to Iron Man-style armor; the garbage cache is removed on upgrade. Catalog matching now requires every query word to really match, so one generic shared word cannot download the wrong model.

## [5.8.0] - 2026-12-23

### Added
- Online hologram search: any object not in the library is searched online first and shown. Sources: 3dassets.dev public CC0 search API (no key, title must really match the object, Draco/Meshopt/non-CC0/scene results refused), Khronos glTF Sample Assets, three.js examples, BabylonJS Assets and NASA 3D Resources GitHub indexes. Downloads are validated (https host allowlist with redirect recheck and SSRF-pinned connections, `.glb` only, size/triangle caps, GLB magic/version/length, no external buffer/image references, no Draco/Meshopt/KTX2), saved into the local library with source/licence/SHA256 metadata, and open offline next time. Known procedural objects (train/guitar/ship/phone/house etc.) also search online first; the procedural mesh is only the honest fallback, never labelled as a real model.
- `KHR_mesh_quantization` loader support: int8/int16/uint8/uint16 normalized and raw POSITION/NORMAL/TEXCOORD accessors, sparse accessors, and node scale/translation dequantization, unlocking quantized CC0 models.
- Train premium route: real CC0 electric freight locomotive from 3dassets.dev (10,052 triangles, quantized positions, pantographs/bogies/louvres), preseeded into the library.

### Changed
- Normal holograms keep the old structure (blue core home scene, Agenda/Memory/System/Clock cards, object centre platform, top toolbar, MODEL INFO, right glass chat, Ask pill); the solar structure stays only for the solar system.

## [5.7.0] - 2026-12-22

### Changed
- Universal hologram quality engine: every hologram (all 61 library objects and GLB models) is improved at renderer level in one place, not object by object. Per-pixel Gouraud PBR shading with 2.2x supersampled anti-aliasing on still frames, solid opaque materials, procedural surface detail (panel seams, brushed metal, cloth weave, wood grain, rock speckle) with bump, bevelled boxes/fins/extrusions, curved ogive profiles for cones/rocket noses, height-segmented cylinders, filmic tonemapping, bloom postprocess and a height-faded floor reflection. The scanline stripe overlay that cheapened every object is removed. Normal holograms keep the old structure; the solar structure stays only for the solar system.

## [5.6.1] - 2026-12-21

### Fixed
- Old hologram structure restored: normal objects (human/car/rocket/earth/robot etc.) stay on the home blue core scene with floating Agenda/Memory/System/Clock cards, top toolbar (Realistic/Front/Back/Left/Right/Top/Bottom/Wireframe/Reset/Info), MODEL INFO card, right glass chat and bottom Ask pill. The solar system scene only keeps its solar title/list/info/detail/control structure. Rendering quality, camera, materials, solar quality and the `solor system` fuzzy fix are kept.

## [5.5.0] - 2026-12-21

### Added
- Reference-quality solar-system hologram: animated sun with corona/granulation, 8 textured planets on tilted glowing orbits, asteroid belt, star field/nebula, labels, planet list, selected-planet info card, sun info card and rotate/pause/reset controls. Say `show solar system`, `select saturn`, `pause`, `rotate`, `reset solar`, or click a planet/list/control.
- All holograms get layered cyan bloom and depth dust behind the object.

## [5.4.0] - 2026-12-21

### Fixed
- Brain tool suggestions must match the user's words: a clear command naming the tool and its arguments may run (level 0/1 without approval); a mismatch asks Approve/Deny with the exact tool and arguments first; questions, unknown/blocked tools, private URLs and destructive tools the user did not ask for are refused.
- `open_url` blocks private, localhost, link-local and cloud-metadata targets, and resolves the host first. Website/research/web-model/skill/price/update/Ollama fetches use DNS-rebinding-pinned connections (connect only to validated public IPs, TLS still checked against the host name, redirects re-validated per hop).
- Phone control: `facebook post:`, `phone off` and other risky phrasings can no longer bypass PC approval; settings/permission/code/update commands are PC-only from the phone. PINs are PBKDF2-hashed, weak PINs are refused, a 30-minute IP-bound session token replaces sending the PIN on every request, and the plain-http LAN risk is warned about plainly.
- Ollama installer is Authenticode-verified (signature chain + signer) before it runs, with a redirect host allowlist; the Jarvis update installer is re-hashed immediately before launch.
- Cloud-brain prompts are secret-redacted at the provider boundary (history, memory context, mail and screen text); local Ollama is untouched. Streaming replies are buffered and quality-checked before display, so tool JSON, URL-only and refusal answers never appear while streaming.
- Mouse-wheel scrolling no longer applies one notch up to four times; speech, wake-word and question re-entrancy races and the stuck Speaking state are fixed.
- GLB loading guards node-children cycles, depth, and negative/out-of-range indices and offsets; the hologram static-frame cache no longer clips the bob/reflection and keys on avatar pose and device.

## [5.3.0] - 2026-12-21

### Fixed
- Full audit fix: installer keeps training/brain5/safemode/crash/backup-before-fresh data on fresh/keep-data uninstall, verifies payload before shortcuts/registry, blocks downgrade, closes running Jarvis gracefully, requires Windows build 17763+ x64, fails on `/testdir` without a value, respects GUI checkbox options and disables Close during install/uninstall.
- Backup includes training/brain5/state with a WAL-safe SQLite snapshot, never any `*.dpapi`, and deletes partial zip on failure. Autostart counts only the exact exe path. Update check unified on GitHub Releases (DEVIL1433/jarvis).
- Security/UI/voice/hologram/brain/tools: friendly redacted user errors (no raw exception/tool-JSON/secret/path leak), Bengali voice download redirect host allowlist + size cap + tmp cleanup, update-release parsing null-safe, public-IP no-redirect, tool args secret redaction, data-dir override restricted to JarvisNew folders, voice sample/stop thread guards, avatar/mesh finite/null guards, settings wrong-type tolerance.
- Build pipeline checks exit codes, DLL/setup hashes and GUI alive; payload scan rejects any `*.db`/`*.dpapi`.

## [5.2.0] - 2026-12-20

### Added
- Avatar mode: say `avatar mode`, `avatar man` or `avatar woman` for a modest 3D man/woman (shirt + pant) at centre with lip-sync from the real Piper voice amplitude, blink, head look, listening lean, thinking tilt and speaking hand gesture. Settings toggle + man/woman picker; default is OFF so the blue core stays the default. `core mode` brings the core back. Honest scope: procedural animation/deformation on the GLB, not volumetric capture or facial blendshapes.

### Changed
- ALL-hologram quality upgrade for all 61 library objects: ~1.5x finer curved geometry (capped), smoother bevels and GLB normals, detail parts (plane windows/winglets, train rails/sleepers, phone back cameras, heart bevel layers, rocket portholes/nozzle, ship wake), PBR clearcoat highlight + platform bounce light + horizon env reflection, footprint contact shadow, stronger floor reflection, higher anti-aliasing, and an explicit default-camera table so every object opens in a correct 3/4 view (never top-down).
- Premium real-model routes expanded from the same curated free catalogs: plane, glasses, plant, vase, engine and buggy join car/human/watch/camera/chair/sofa/lamp/cup/truck (licence metadata saved, honest procedural fallback of the right object when offline). Train/ship/helicopter/house/phone/laptop have no known-good free GLB in those catalogs, so they use the upgraded procedural mesh in realistic mode.

## [5.1.2] - 2026-12-20

### Fixed
- Hologram car orientation: glTF node `matrix` transforms are now applied (CarConcept axis was ignored, showing the car top-down/vertical). Default car camera is 3/4 front, auto-rotate stays around Y and eases pitch home, paint material no longer washes grey.
- Voice: Piper process null-race fixed; if Piper fails Jarvis falls back to Windows speech and never shows raw error text.

## [5.1.1] - 2026-12-20

### Fixed
- Chat history commands are local first: `open chat history` / `show chat history` / `close chat history` (plus fuzzy and roman-Bengali variants like `chat history kholo`) open/hide the glass chat panel directly and never reach the brain/tool layer. Tool failures no longer show raw `Tool failed: ...` text; Jarvis replies with a direct friendly fallback.

## [5.1.0] - 2026-12-20

### Added
- Brain maturity: auto daily benchmark (runs once per day in the background, score history kept), error notebook with fix suggestions (`error notebook`) built from bad-feedback and low-eval answers, memory clean/conflict report (`memory clean`, duplicate delete approval-gated), stronger feedback learning with reason capture (`bad answer because ...` / `good answer because ...`), smart model router decision (`router decision <question>` — price=real quote, math=local solver, known topic=offline, simple=local, complex=cloud, feedback/eval weighted), answer quality gate (blocks tool-JSON/URL-only/refusal/secret/low-eval answers and falls back instead of showing them), 100-case regression pack (`brain regression` — offline Q&A, math, price intent, fuzzy understanding, quality gate, router, vector memory), and a brain health score (`brain health`, `v5.1` status).

## [5.0.0] - 2026-12-20

### Added
- OpenJarvis-level brain upgrade (ideas only, no copied code): learning loop — every brain answer is traced (secret-scrubbed, capped) with a heuristic eval score; `good answer` / `bad answer` feedback updates source/topic weights and style preference, which feed future prompts and routing.
- Hybrid vector memory: 512-dim token+trigram hash embeddings + keyword + recency over memory facts and chats (`brain search <word>`).
- Agent planner: `plan task <task>` does plan -> validate/check (invalid steps dropped = fix loop) -> approval -> execute safe steps -> per-step check report.
- Model router stats: `model router` shows per-source answers, average latency, eval, feedback, and labelled cost/energy estimates.
- Daily self-test: `brain benchmark` runs deterministic local checks (math/logic/offline/price/no-tool-leak/fuzzy/eval/vector/planner) and stores the score trend.
- Memory consolidation: `consolidate memory` reports near-duplicate groups and possible conflicts and saves a summary; `consolidate memory delete` deletes duplicates only with approval.
- Skill learning: `learn skill from last task` saves the last successful plan as a reusable skill, approval-gated.
- Trace viewer: `trace` shows recent answers with source/eval/feedback; `brain eval` and `brain v5` show learning status.

## [4.9.0] - 2026-12-20

### Added
- Training system: `train hacking` (defensive/lab only), `train trading` (paper only), `train coding`, `train networking`, `train custom <topic>` with built-in lessons, quizzes, flashcards, XP/level/streak, daily practice, mistake notebook and teach-back scoring.
- Knowledge packs: `add training file <path>` indexes PDF/txt/md/code from Desktop/Downloads/Documents into a local RAG index (secret-scrubbed, never uploaded); `training search <word>` answers from your packs.
- Dataset export: `export training dataset` writes secret-scrubbed JSONL Q&A (lessons/quizzes/cards/packs/mistakes/recent chats) for a future fine-tune, approval-gated.
- Ollama persona models: `create jarvis-hacking model` / `create jarvis-trading model` writes a Modelfile (base llama3.2:3b + persona + knowledge summary) and creates the local model, approval-gated. Honest: persona wrap, not fine-tune.

## [4.8.0] - 2026-12-20

### Security
- Open-app: Start-Menu shortcuts are resolved to their real target/arguments and shown in the approval preview; LOLBins (powershell/cmd/mshta/rundll32/wscript/certutil/...), script/installer targets and suspicious arguments are blocked. The resolved exe is launched directly, never the .lnk.
- Credential HTTP never follows redirects (AI providers, Gmail/social/broker clients, Home Assistant, Telegram), so Authorization headers cannot be replayed to a redirect target.
- Ollama is loopback-only: non-loopback Ollama URLs are sanitized to `http://127.0.0.1:11434` and remote model pull is blocked.
- Home Assistant URL validation: https anywhere, http only to private/LAN hosts with an unencrypted-token warning; userinfo/query/metadata hosts blocked.
- PathGuard: alternate data streams and reserved names rejected; final reparse-point (junction/symlink) resolution must stay inside Desktop/Downloads/Documents; search skips reparse points. glTF external buffer/image URIs must stay inside the model folder.
- Named pipe core: random pipe name per launch, current-user-only ACL, per-launch secret passed via environment — a local pipe squatter cannot drive the brain.
- Type/click/dictation verify the foreground window before and during the action and abort if it changed; dictation saves and restores your clipboard text.
- Backup skips reparse points and never follows links out of the data folder. Decode caps for PDF streams/text, image dimensions/pixels, GLB size/accessors/textures. Temp voice WAVs use GUID names and are deleted. Web-model names are escaped/capped inside the library folder. Paper-trade caps (qty/price/positions/watchlist, finite numbers only).

### Added
- Pilot: UI Automation element list for the foreground window (`pilot list`) and click-by-name (`pilot click <name>`) with approval every click, 10-step cap, unique-match rule, and credential/UAC/Jarvis windows blocked.
- Telegram remote framework (owner-locked): bot token (DPAPI, Settings only) + owner chat ID in Settings; honest "not connected" until set. Polling answers only the owner (`/status`, `/help`) and supports Approve/Deny inline buttons; risky actions still need PC approval.
- Meeting mode: `meeting start <title>`, `meeting note <text>`, `meeting stop` saves a local transcript with extractive summary, decisions and action items.
- Coding session watcher: `coding watch <folder>` notifies on code-file changes (Desktop/Downloads/Documents, approval to start).
- Camera vision: `camera` asks approval every time, shows a camera-on indicator/log, captures one photo in memory only, OCR/vision describe, no face recognition, photo never saved.
- Memory galaxy hologram view (`memory galaxy`) and efficiency dashboard (`efficiency`: CPU/RAM/disk/battery/Jarvis memory/brain latency + tips, local only).

## [4.7.0] - 2026-12-20

### Security
- Secret redaction gate: passwords/OTP/API keys/tokens/cards/JWT are masked before chat, memory, notes, audit and log storage; secrets are refused as memories; clipboard audit records length only.
- Approval queue: approvals are FIFO, one shown at a time — a click can only resolve the shown request; emergency stop denies the whole queue.
- Phone LAN: 8 KB body cap, CSRF custom-header + Origin check, PIN lockout (5 fails / 5 min), new PINs must be 8+ characters, and permission/mail/post/trade requests from phone need approval on the PC.
- Update download: asset basename pattern, SHA-256 digest required, GitHub host allowlist on every redirect, 800 MB cap, never overwrites an existing Downloads file.
- Installer: zip-slip trailing-separator check, entry/size caps, reparse-point (junction/symlink) rejection; fresh/keep-data now covers `secret-*.dpapi`, `brain-key*.dpapi` and every `*-settings.json`.
- SSRF: IPv4-mapped IPv6, ULA, CGNAT, link-local/metadata, documentation and benchmarking ranges blocked; public fetch is https + port 443 + no userinfo.
- Forget: LIKE wildcards escaped; deleting more than one memory needs approval. Email header CRLF stripped, IMAP quoting escaped, URL path segments escaped. Skill GitHub fetch: no off-host redirects, streamed 64 KB cap. LAN scan: your own private subnet only.
- Code run shows the FULL code in approval and is honestly labelled not-a-sandbox (env scrubbed, temp folder, 5 s timeout); MCP/plugin approvals show full arguments/steps.

### Added
- Price for any item ("iPhone 15 price", "how much is a PS5") answered directly from web snippets — never tool JSON, never a bare URL. Tool-JSON detection covers case/single-quote/function-call variants.
- Dictation dictionary (`add dictation word x = y`), filler-word removal, local dictation history (last 20).
- MCP catalog with filter and approval-gated import (imported disabled).
- Monitor agents (opt-in): battery, listening-port, download and calendar change notifications.
- Local RAG (opt-in): index a Desktop/Downloads/Documents folder, cited answers from your files, nothing uploaded.
- Voice-ID enrolment/check from a WAV file — a local speaker filter, honestly not security.
- Memory viewer/graph list and local router telemetry (counts/latency only, no text stored).

## [4.6.1] - 2026-12-20

### Fixed
- Price questions for everything (gold, silver, crypto, stocks, currency) now answer directly with real market data (Stooq, CoinGecko, Frankfurter/ECB) in USD and INR where relevant — never a URL, never tool JSON in chat.
- Brain tool JSON can never leak to the user: embedded JSON is parsed, streaming hides it, confidence/reasoning lines are not added to tool JSON, and every reply passes a final sanitizer.
- Questions never open a URL or run a tool; a blocked tool suggestion falls back to a direct web/brain answer instead of a capability list.

## [4.6.0] - 2026-12-20

### Added
- Full system control, safe approval-gated: open any installed app, list/focus/close windows, type, click, media keys, file copy/move/rename/delete (recycle bin) inside Desktop/Downloads/Documents. Shell/admin apps blocked, audit log for every action.
- Email: Gmail inbox/read/explain/summarize and send with exact prepare -> confirm preview; optional custom SMTP send + IMAP inbox status in Settings (DPAPI). Honest "not connected" without a token.
- Website: visit/open in default browser, read page, summarize page (SSRF-guarded public https fetch).
- Social: Facebook Page / Instagram post with exact preview approval (Page/user ID + token in Settings, never a password; Instagram needs a public image URL). No fake posts.
- Trade: free delayed market quotes (Stooq), watchlist and paper trading with virtual balance in SQLite; real trade is prepare -> confirm only and places no order while no broker API is connected. No profit guarantee, not financial advice.
- Safety: permission levels Safe/Normal/Full (send/post/trade/type/click always need approval), emergency stop `Ctrl+Shift+Esc` or `stop all`, `audit log` command, System Control section in Settings.
- Code write/save/run approval path kept (safe sandbox, risky code blocked).

## [4.5.0] - 2026-12-20

### Added
- All AI keys support: Gemini, OpenAI, Claude (Anthropic), Groq, OpenRouter, DeepSeek, Mistral, and custom OpenAI-compatible base URL + model.
- Settings provider picker with per-provider DPAPI-encrypted key, model field with sensible defaults, custom base URL (https, localhost http allowed), Test brain (direct provider test), delete-key button, saved-keys + vision capability status.
- First-run wizard: choose any AI provider + key/model, or local Ollama auto setup, or offline only.
- Real SSE token streaming for every cloud provider; Anthropic Messages API support; OpenAI-compatible chat for OpenAI/Groq/OpenRouter/DeepSeek/Mistral/custom.
- Vision only where supported (Gemini/OpenAI/Claude/OpenRouter vision models, pixtral/llama-4 where applicable); honest OCR-only fallback otherwise.
- Fallback chain unchanged: selected provider -> Ollama local -> offline knowledge -> web extract. Commands: `set provider openai`, `set model <name>`, `brain mode cloud`.
- Keys never logged, exported, backed up or included in the installer payload; mock-provider selftests (request shape/headers/parse/stream/DPAPI isolation/custom URL/vision/fallback), no real keys in tests.

## [4.4.0] - 2026-12-19

### Added
- First-time brain setup wizard: paste Gemini key, or local brain auto setup, or offline only. Existing ready brain skips it.
- Local auto setup: detects Ollama, downloads official Ollama installer after approval, silent per-user install (no admin), starts it, pulls `llama3.2:3b` (or `llama3.2:1b` on low RAM) with progress %, verifies a real answer.
- Settings Brain setup button + live brain status; `brain setup` command.

## [4.3.0] - 2026-12-19

### Added
- Reasoning upgrade: hard-question planner, tool-choice reasoning, memory/profile-aware answers, second-pass self-check, honest confidence score.
- Exact local solvers: arithmetic, percent, linear equations, logic puzzles, code bug-pattern check with test suggestions.
- Commands: `think hard`, `think fast`, `reasoning auto`, `reasoning status`, `reasoning benchmark`, `show reasoning`, `calculate ...`, `solve ...`, `check code: ...`.
- Gemini 2.5 thinking config when a key is saved (thoughts never shown); Ollama lower-temperature hard mode.
- Settings: reasoning mode, self-check, reasoning summary, confidence toggles.

## [4.2.0] - 2026-12-19

### Added
- MCP client: stdio MCP servers configured in Settings, approval-gated server start and tool calls, built-in read-only time + filesystem (Documents) sample servers.
- Self-learning memory (opt-in): topic/habit counts only, profile insights, forget learning, good/bad answer feedback. Never passwords, keys or full sentences.
- Skills store: local catalog plus GitHub skill import with validated JSON; install/enable/disable with approval; disabled skills do not run.
- Deep research: multi-source web search, page fetch with SSRF guards, cited summary.
- Dictation anywhere: Ctrl+Shift+D, local Whisper, approval preview, paste into the focused app.
- Screen context: approval every time, in-memory capture only, OCR/vision explanation and click guidance.
- Multi-agent: task splitting, parallel safe agents, progress and cancel, approval for risky steps.
- Plugin sandbox: permission manifest, isolated child process, timeout, no shell, network/file-write only with declared permission.
- Faster brain: Gemini/Ollama model picker, Auto routing (simple local, complex Gemini), safe answer cache, real token streaming.

## [4.1.0] - 2026-12-19

### Fixed
- Brain never dead-ends: Ollama auto-starts if installed, offline knowledge answers (XSS etc.), web-search extract fallback, short Gemini-key reminder.
- Hologram quality: NASA Blue Marble Earth texture, black hole accretion disc (exact parser), human front 3/4 smooth shading, no default wireframe net, premium space/body objects, subdivision/smooth normals for all.

## [4.0.0] - 2026-12-19

### Added
- Smart brain: profile, conversation summary, richer memory context, clear Gemini-key status.
- Morning briefing: Open-Meteo weather, RSS news, reminders, ICS calendar, battery/security.
- PC control (approval-gated): open any installed app, type, click, window focus/list, media keys.
- Code helper: write/fix/explain, copy-code button, save, safe sandbox run (5s, risky code blocked).
- Study mode: 14 networking lessons, quiz, SQLite progress.
- Bengali voice: roman-Bengali/Bangla detection, Piper bn_BD voice download.
- Phone control: LAN-only web page, PIN, rate limit, risky actions need PC approval.
- Connectors framework: Gmail/Spotify/GitHub/Instagram (prepare -> confirm, honest not-connected).
- Smart home: Home Assistant lights list/control with approval.
- Auto-update from GitHub Releases with hash check and approval.

## [3.4.0] - 2026-12-18

### Added
- Normal man / woman hologram models (shirt + pant) with athletic variants.
- Professional application icon on Desktop, taskbar, tray and installer.

### Changed
- Human commands no longer show the old low-quality placeholder model.

## [3.2.0] - 2026-12-18

### Changed
- Adaptive level-of-detail rendering: the premium car rotates at 60+ FPS
  on integrated GPUs and refines to full quality when still.

## [3.1.2] - 2026-12-18

### Changed
- `car` and brand commands now load a real detailed GLB sports car instead
  of the procedural model.

## [3.0.0] - 2026-12-18

### Added
- Professional 3D engine upgrade: detailed models, PBR-style materials,
  embedded glTF textures, Hologram / Realistic modes, camera views,
  pan/zoom/reset, voice scene commands and a model info panel.

## [2.8.0] - 2026-12-18

### Added
- Web model library: unknown objects are searched on curated free glTF
  sources, downloaded as validated `.glb` files, shown as holograms and
  cached in the local library for instant offline use.

## [2.7.1] - 2026-12-18

### Fixed
- Hologram commands understand the object anywhere in the sentence
  (`show a car lock like`, a single word like `car`).

## [2.7.0] - 2026-12-18

### Added
- Wake word, tray icon + `Ctrl+Space`, drop file/photo/PDF reading,
  screen-see with approval, hologram library grown to 50 objects with
  drag rotate and scroll zoom.

## [2.6.3] - 2026-12-18

### Fixed
- Chat panel mouse-wheel / touchpad scrolling.

## [2.6.2] - 2026-12-17

### Added
- Typo-tolerant understanding for every command, including roman
  Bengali/Hindi mix, with “Understood as: …” replies.

## [2.6.1] - 2026-12-17

### Changed
- Settings and all overlays redesigned as blue glass panels.

## [2.6.0] - 2026-12-17

### Added
- Real web search (`search online …`); questions never run tools.

## [2.5.2] - 2026-12-17

### Added
- Glass chat panel with bubbles, timestamps and scroll.

## [2.4.0] - 2026-12-17

### Added
- Window mode with `F11` fullscreen toggle; remembers mode and size.

## [2.3.2] - 2026-12-17

### Changed
- Full blue theme with the blue energy core as the default design
  (`theme orange` switches back).

## [2.2.0] - 2026-12-17

### Added
- Production release: first-run setup, health check, backup export,
  autostart toggle, safe mode and the user-scope installer.
- All 8 milestones complete: foundation, brain, voice, Windows tools,
  hologram 3D, agents/memory, defensive cyber mode, production.
