# Assets

Binary assets are intentionally not committed to this repository. The app
expects them under `src/Jarvis.App/Assets/` at build/run time:

- `scene-base.png`, `scene-base-blue.png` — full-screen hologram room base
  scenes (orange and blue themes)
- `core-alpha.png`, `core-blue.png`, `core-layer.png` — energy core layers
- `card-clock.png`, `card-agenda.png`, `card-memory.png`, `card-system.png`
  — glass card textures
- `platform.png`, `pill.png`, `chip*.png` — platform, Ask pill, data chips
- `Orbitron.ttf`, `Rajdhani-*.ttf` — SIL Open Font License fonts
- `jarvis.ico` — multi-size application icon

Generation scripts are in `scripts/` (`make_assets*.py`, `make_icon.py`).
They derive layers from a local reference design image that is not published;
supply your own reference image and adjust the crop coordinates, or draw
replacement layers with the same file names and approximate sizes
(scene 1920x1080).

Voice models are downloaded by `scripts/setup-voice.ps1` into the installed
app's `voice/` folder. 3D models are downloaded at runtime from curated free
glTF sources into `%LOCALAPPDATA%\JarvisNew\models\library`, each with a
JSON metadata file recording source, licence, SHA-256 and triangle count.
