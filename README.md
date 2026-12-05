# Liftoff-AIGP

BepInEx 5 mod pack and CLI installer for running **AI Grand Prix (AIGP)** gates and autonomous racing workflows inside [Liftoff](https://store.steampowered.com/app/410340/Liftoff_Drone_Racing_Simulator/).

## Included Mods

| Mod                | Description                                                                                                                                                                                                                                                                                     | Normal Play Impact                                      |
| ------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------- |
| `AigpGateMod`      | Adds the `270x270cm` AIGP gate (`AigpGate270x270cm01`) to Liftoff's Track Builder item catalog and reshapes stock fabric arch gates to match the AIGP frame & collider.                                                                                                                         | Active whenever installed                               |
| `MiniflightBridge` | Gives Liftoff full parity with `miniflight`'s AIGP simulator runner: zero-click race/drone auto-launch, `-batchmode -nographics` muted headless mode, direct UDP stick/arm/reset injection (no `vgamepad` or window focus required), and live `race-status.jsonl` gate/lap/collision telemetry. | **100% dormant** unless `MINIFLIGHT_`* env vars are set |

## Quick Install

Requirements:

- Windows or macOS + Liftoff (Steam)
- Python 3.10+ (standard library only — no `pip install` needed)
- Optional: .NET 8 SDK only if you want to recompile from C# source (`--build`); prebuilt binaries are included.

*Linux requires a custom install.*

Run the interactive CLI installer — it auto-detects your Steam Liftoff folder, optionally installs BepInEx 5 if missing, and lets you choose `AigpGateMod`, `MiniflightBridge`, or **both**:

```powershell
# Interactive menu (PowerShell or Python)
.\install.ps1
# or:
python install.py
```

On macOS, use `python3 install.py --mods bridge --install-bepinex --yes`.
Set the Steam launch options to `"<Liftoff directory>/run_bepinex.sh" %command%`, using the directory printed by `python3 install.py --status`.

### Non-interactive CLI Usage

```powershell
# Install both mods (instant, uses prebuilt binaries)
python install.py --mods both --yes

# Install only AigpGateMod
python install.py --mods gates --yes

# Install only MiniflightBridge
python install.py --mods bridge --yes

# Compile fresh from C# source against your local Liftoff install and deploy
python install.py --mods both --build --yes

# Also download & install BepInEx 5 automatically if not yet present
python install.py --mods both --install-bepinex --yes

# Check detected Liftoff directory, BepInEx, and installed mod status
python install.py --status

# Uninstall one or both mods
python install.py --uninstall both
python install.py --uninstall gates
python install.py --uninstall bridge

# Explicit Liftoff directory override (if Steam auto-detection misses a custom path)
python install.py --liftoff-dir "D:\SteamLibrary\steamapps\common\Liftoff" --mods both
```

## Repo Layout

```text
Liftoff-AIGP/
├── install.py                  # Zero-dependency CLI installer / builder / uninstaller
├── install.ps1                 # PowerShell wrapper for install.py
├── mods/
│   ├── AigpGateMod/            # C# source + Unity AssetBundle (assets/aigpgate)
│   └── MiniflightBridge/       # C# source for miniflight UDP bridge & auto-launcher
└── prebuilt/                   # Ready-to-install Release DLLs + AssetBundle
```

## Updating Prebuilt Binaries (Maintainers)

After editing C# source under `mods/`, rebuild, refresh `prebuilt/`, and deploy to your local Liftoff install in one command:

```powershell
python install.py --mods both --build --update-prebuilt --yes
```
