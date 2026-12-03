# Fish Anything — Mod for *How to Fish*

[English](README.md) | [简体中文](README.zh-CN.md)

**Fish Anything** is a free, source-available multiplayer BepInEx mod for **How to Fish** (*渔力全开*) that lets you **type anything into existence** right inside the game — with real-time 3D generation, walkable & destructible architecture, reskinned weapons/rods/bombs, giant catches up to 50 meters, flying sky giants, and peer-to-peer custom head sharing.

---

## Features

- **F11 Radial Director Wheel (`Creature` · `Item` · `Build`)**
  - **Creatures**: Generate any 3D creature (0.05m – 50m) with native behaviors — neutral fish, ground-rolling pursuit (`seaurchin`), leaping attack (`piranha`), or **flying sky giants** (`seagull`, shootable with full corpse physics!).
  - **Items & Equipment Reskins**: Instantly reskin your held **guns, fishing rods, or dynamite** into any object (e.g. turn a shotgun into a banana — recoil, muzzle flash, and damage stay 100% real!).
  - **Walkable & Destructible Buildings**: Aim at ground, open ocean water, or any existing flat rooftop with the 3D cyan selection box (`[ / ]` resize, `Tab` whole/top surface) and generate multi-part walkable architecture up to 100 parts per structure. Every part can be shot and shattered into physics cubes with synthesized 3D shatter audio.
  - **Shift+F11 Gameplay Director**: Trigger teleports, 3-second pistol duels (with optional reskinned weapons), Boss reskins, and zero-gravity guided dynamite support.
- **Next-Catch Custom 3D Workbench (`F8 → Local 3D Workbench`)**
  - Queue any `.glb` (or generate from an image offline) onto your next hooked catch at `0.05m – 50m` with **Normal / Rare / Prized** rainbow sparkle flair.
- **Multiplayer Sync & Co-Creation**
  - Custom heads (`F8` picker, `F7` cycle, `F6` 3rd-person front/rear preview), spawned props, flying giants, buildings, and structural damage sync over Steam lobby connections — with opt-in friend co-creation.
- **Bilingual UI (`English` / `简体中文`)**
  - Auto-detects system language on startup; switch live anytime in **`F8`** or **`F10 → Settings`**.

---

## Quick Controls

| Key | Action |
| :--- | :--- |
| **`F11`** | Open Radial Wheel (**Creature / Item / Build**) |
| **`Shift + F11`** | Open Gameplay Director prompt (teleport, 1v1 duel, head swap, boss support) |
| **`F10`** | Open Full Panel (Create, Saved Library of Creatures / Items / Buildings, **Director Settings & Language**) |
| **`F8`** | Open Head Picker, Room Sync / Co-Creation toggles, & Local 3D Catch Workbench |
| **`F7`** | Cycle equipped head |
| **`F6`** | Toggle 1st / 3rd-person preview |

---

## AI Director Providers (`F10 → Settings`)

Fish Anything supports 4 pluggable AI providers — **bring your own account or API key, zero hardcoded keys in the mod**:

1. **Codex / ChatGPT** — Sign in with your local Codex CLI / ChatGPT account.
2. **KsanaDock Credits** — Sign in via browser device pairing (uses **Hydrogen** by default).
3. **Gemini API** — Configure `GEMINI_API_KEY` (or Vertex credentials) in `%LOCALAPPDATA%\GullSync\Director\provider.env`.
4. **OpenAI API** — Configure `OPENAI_API_KEY` in `%LOCALAPPDATA%\GullSync\Director\provider.env`.

---

## Building from Source (Windows x64)

### Prerequisites
- .NET SDK 6.0+
- *How to Fish* installed via Steam (with BepInEx 5.4.23.5+)
- Python 3.10+ (for packaging release ZIPs)
- Node.js 20+ (runtime for AI director tool bridge)

### Build Plugin DLL
```powershell
dotnet build GullSync.csproj -c Release "-p:GameDir=<SteamLibrary>\steamapps\common\How to Fish\How to Fish"
```

### Package Windows Release Archives
```powershell
python tools/package_heads.py
```

---

## License & Asset Credits

- Mod source code (`src/`, `local-service/`, `tools/`): **[CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/)** — free for non-commercial play, modding, and sharing with attribution under the same license; **commercial use and resale are strictly prohibited** (see [LICENSE](LICENSE)).
- Bundled 3D models & third-party loaders retain their original licenses (CC0 1.0, CC BY 4.0, CC BY-SA 4.0, MIT) — see `assets/*.SOURCE.md`, `assets/*.CREDIT.txt`, and `assets/catch-library/SOURCES.md`.
