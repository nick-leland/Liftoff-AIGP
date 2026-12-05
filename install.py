#!/usr/bin/env python3
"""Interactive & scriptable CLI installer for Liftoff-AIGP BepInEx 5 mods.

Installs, builds, checks status, or uninstalls:
  - AigpGateMod      : 270x270cm AIGP gates in Track Builder + stock gate frame swap
  - MiniflightBridge : Auto-launch, headless mode, direct UDP sticks & native race observer

Examples:
  python install.py                                    # Interactive menu
  python install.py --mods both                        # Install both mods (prebuilt, instant)
  python install.py --mods gates --yes                 # Install only AigpGateMod
  python install.py --mods bridge --build              # Build MiniflightBridge from source and install
  python install.py --status                           # Inspect detected Liftoff dir & installed mods
  python install.py --uninstall both                   # Remove both mods
"""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import urllib.request
import zipfile

REPO_ROOT = Path(__file__).resolve().parent
MODS_DIR = REPO_ROOT / "mods"
PREBUILT_DIR = REPO_ROOT / "prebuilt"

MACOS = sys.platform == "darwin"
LIFTOFF_PLAYER = Path("Liftoff.app/Contents/MacOS/Liftoff" if MACOS else "Liftoff.exe")
BEPINEX_PLATFORM = "macos_universal" if MACOS else "win_x64"
BEPINEX_VERSION = "5.4.23.6" if MACOS else "5.4.23.2"
BEPINEX_ZIP_URL = (
    f"https://github.com/BepInEx/BepInEx/releases/download/v{BEPINEX_VERSION}/"
    f"BepInEx_{BEPINEX_PLATFORM}_{BEPINEX_VERSION}.zip"
)

MOD_INFO = {
    "gates": {
        "name": "AigpGateMod",
        "desc": "270x270cm AIGP gates in Track Builder + stock gate frame/collider swap",
        "csproj": MODS_DIR / "AigpGateMod" / "AigpGateMod.csproj",
        "build_dll": MODS_DIR / "AigpGateMod" / "bin" / "Release" / "netstandard2.1" / "AigpGateMod.dll",
        "prebuilt_dll": PREBUILT_DIR / "AigpGateMod" / "AigpGateMod.dll",
        "asset_src": MODS_DIR / "AigpGateMod" / "assets" / "aigpgate",
        "prebuilt_asset": PREBUILT_DIR / "AigpGateMod" / "aigpgate",
    },
    "bridge": {
        "name": "MiniflightBridge",
        "desc": "Auto-launch, headless mode, direct UDP stick control & race-status.jsonl for miniflight",
        "csproj": MODS_DIR / "MiniflightBridge" / "MiniflightBridge.csproj",
        "build_dll": MODS_DIR / "MiniflightBridge" / "bin" / "Release" / "net472" / "MiniflightBridge.dll",
        "prebuilt_dll": PREBUILT_DIR / "MiniflightBridge.dll",
    },
}

MOD_ALIASES = {
    "both": ("gates", "bridge"),
    "all": ("gates", "bridge"),
    "gates": ("gates",),
    "aigpgatemod": ("gates",),
    "aigp": ("gates",),
    "gate": ("gates",),
    "bridge": ("bridge",),
    "miniflight": ("bridge",),
    "miniflightbridge": ("bridge",),
}


def parse_mod_selection(spec: str) -> list[str]:
    selected: list[str] = []
    for raw in spec.split(","):
        key = raw.strip().lower().replace("-", "").replace("_", "")
        if not key:
            continue
        if key not in MOD_ALIASES:
            valid = ", ".join(sorted(set(MOD_ALIASES.keys())))
            raise ValueError(f"Unknown mod {raw!r}. Valid choices: {valid}")
        for m in MOD_ALIASES[key]:
            if m not in selected:
                selected.append(m)
    if not selected:
        raise ValueError("No mods selected.")
    return selected


def _steam_root_paths() -> list[Path]:
    if MACOS:
        root = Path.home() / "Library" / "Application Support" / "Steam"
        return [root] if root.is_dir() else []
    roots: list[Path] = []
    if sys.platform == "win32":
        try:
            import winreg

            for hive, subkey, val in (
                (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"),
            ):
                try:
                    with winreg.OpenKey(hive, subkey) as k:
                        p = Path(winreg.QueryValueEx(k, val)[0])
                        if p.exists() and p not in roots:
                            roots.append(p)
                except OSError:
                    continue
        except ImportError:
            pass
    for fallback in (
        Path(r"C:\Program Files (x86)\Steam"),
        Path(r"C:\Program Files\Steam"),
        Path(r"D:\SteamLibrary"),
        Path(r"E:\SteamLibrary"),
    ):
        if fallback.exists() and fallback not in roots:
            roots.append(fallback)
    return roots


def _steam_library_folders(steam_root: Path) -> list[Path]:
    libs = [steam_root]
    vdf = steam_root / "steamapps" / "libraryfolders.vdf"
    if vdf.exists():
        try:
            text = vdf.read_text(encoding="utf-8", errors="replace")
            for match in re.finditer(r'"path"\s*"([^"]+)"', text):
                p = Path(match.group(1).replace("\\\\", "\\"))
                if p.exists() and p not in libs:
                    libs.append(p)
        except OSError:
            pass
    return libs


def _liftoff_folder(path: Path) -> Path | None:
    path = path.expanduser()
    if MACOS and path.name == "Liftoff.app":
        path = path.parent
    return path.resolve() if (path / LIFTOFF_PLAYER).is_file() else None


def detect_liftoff_dir(explicit: Path | None = None) -> Path | None:
    if explicit is not None:
        return _liftoff_folder(explicit)
    env_dir = os.environ.get("LIFTOFF_DIR")
    if env_dir and (folder := _liftoff_folder(Path(env_dir))) is not None:
        return folder
    checked: set[Path] = set()
    for root in _steam_root_paths():
        for lib in _steam_library_folders(root):
            candidate = lib / "steamapps" / "common" / "Liftoff"
            if candidate in checked:
                continue
            checked.add(candidate)
            if (folder := _liftoff_folder(candidate)) is not None:
                return folder
    return None


def has_bepinex(liftoff_dir: Path) -> bool:
    if MACOS:
        return all((liftoff_dir / name).is_file() for name in (
            "BepInEx/core/BepInEx.dll", "run_bepinex.sh", "libdoorstop.dylib",
        ))
    return (liftoff_dir / "BepInEx" / "core" / "BepInEx.dll").exists() and (
        (liftoff_dir / "winhttp.dll").exists() or (liftoff_dir / "doorstop_config.ini").exists()
    )


def install_bepinex(liftoff_dir: Path) -> None:
    print(f"Downloading BepInEx {BEPINEX_VERSION} ({BEPINEX_PLATFORM})...")
    with tempfile.TemporaryDirectory() as tmp:
        zip_path = Path(tmp) / "bepinex.zip"
        urllib.request.urlretrieve(BEPINEX_ZIP_URL, zip_path)
        print(f"Extracting BepInEx into {liftoff_dir}...")
        with zipfile.ZipFile(zip_path, "r") as zf:
            zf.extractall(liftoff_dir)
    (liftoff_dir / "BepInEx" / "plugins").mkdir(parents=True, exist_ok=True)
    print("BepInEx 5 installed successfully.")


def build_mod(mod_key: str, liftoff_dir: Path) -> Path:
    info = MOD_INFO[mod_key]
    dotnet = shutil.which("dotnet")
    if not dotnet:
        raise RuntimeError(
            "dotnet SDK not found on PATH. Install .NET SDK 8+ or run without --build to use prebuilt binaries."
        )
    csproj = info["csproj"]
    print(f"Building {info['name']} from source ({csproj.name})...")
    cmd = [
        dotnet,
        "build",
        str(csproj),
        "-c",
        "Release",
        f"-p:LiftoffDir={liftoff_dir}",
    ]
    if MACOS:
        cmd.append(f"-p:ManagedDir={liftoff_dir / 'Liftoff.app/Contents/Resources/Data/Managed'}")
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr, file=sys.stderr)
        raise RuntimeError(f"dotnet build failed for {info['name']} (exit code {res.returncode})")
    built_dll: Path = info["build_dll"]
    if not built_dll.exists():
        raise FileNotFoundError(f"Expected built assembly at {built_dll}")
    print(f"  Built {built_dll.name} ({built_dll.stat().st_size:,} bytes)")
    return built_dll


def install_mod(mod_key: str, liftoff_dir: Path, *, build_from_source: bool, update_prebuilt: bool = False) -> None:
    info = MOD_INFO[mod_key]
    if MACOS:
        launcher = liftoff_dir / "run_bepinex.sh"
        if not os.access(launcher, os.X_OK):
            launcher.chmod(launcher.stat().st_mode | stat.S_IXUSR)
    plugins_dir = liftoff_dir / "BepInEx" / "plugins"
    plugins_dir.mkdir(parents=True, exist_ok=True)

    if build_from_source:
        dll_src = build_mod(mod_key, liftoff_dir)
        if update_prebuilt:
            info["prebuilt_dll"].parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(dll_src, info["prebuilt_dll"])
            print(f"  Updated {info['prebuilt_dll'].relative_to(REPO_ROOT)}")
    else:
        dll_src = info["prebuilt_dll"]
        if not dll_src.exists():
            print(f"  Prebuilt {dll_src.name} missing; building from source...")
            dll_src = build_mod(mod_key, liftoff_dir)

    if mod_key == "gates":
        target_dir = plugins_dir / "AigpGateMod"
        target_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(dll_src, target_dir / "AigpGateMod.dll")
        asset_src = info["asset_src"] if info["asset_src"].exists() else info["prebuilt_asset"]
        if not asset_src.exists():
            raise FileNotFoundError(f"Missing AIGP gate Unity AssetBundle: {asset_src}")
        shutil.copy2(asset_src, target_dir / "aigpgate")
        print(f"[OK] Installed AigpGateMod -> {target_dir}")
    elif mod_key == "bridge":
        target_dll = plugins_dir / "MiniflightBridge.dll"
        shutil.copy2(dll_src, target_dll)
        print(f"[OK] Installed MiniflightBridge -> {target_dll}")


def uninstall_mod(mod_key: str, liftoff_dir: Path) -> None:
    plugins_dir = liftoff_dir / "BepInEx" / "plugins"
    if mod_key == "gates":
        target_dir = plugins_dir / "AigpGateMod"
        if target_dir.exists():
            shutil.rmtree(target_dir)
            print(f"[OK] Removed {target_dir}")
        else:
            print("[--] AigpGateMod is not installed.")
    elif mod_key == "bridge":
        target_dll = plugins_dir / "MiniflightBridge.dll"
        if target_dll.exists():
            target_dll.unlink()
            print(f"[OK] Removed {target_dll}")
        else:
            print("[--] MiniflightBridge is not installed.")


def print_status(liftoff_dir: Path) -> None:
    plugins_dir = liftoff_dir / "BepInEx" / "plugins"
    bep_ok = has_bepinex(liftoff_dir)
    gate_dll = plugins_dir / "AigpGateMod" / "AigpGateMod.dll"
    gate_bundle = plugins_dir / "AigpGateMod" / "aigpgate"
    bridge_dll = plugins_dir / "MiniflightBridge.dll"

    print(f"Liftoff directory : {liftoff_dir}")
    print(f"BepInEx 5         : {'INSTALLED' if bep_ok else 'MISSING'}")
    print(
        f"AigpGateMod       : "
        f"{f'INSTALLED ({gate_dll.stat().st_size:,} B + bundle)' if gate_dll.exists() and gate_bundle.exists() else 'NOT INSTALLED'}"
    )
    print(
        f"MiniflightBridge  : "
        f"{f'INSTALLED ({bridge_dll.stat().st_size:,} B)' if bridge_dll.exists() else 'NOT INSTALLED'}"
    )
    print(f".NET SDK (build)  : {'available' if shutil.which('dotnet') else 'not found (prebuilt mode works without it)'}")


def prompt_liftoff_dir() -> Path:
    while True:
        raw = input(f"Enter path to your Liftoff folder (containing {LIFTOFF_PLAYER.parts[0]}): ").strip().strip('"')
        if (folder := _liftoff_folder(Path(raw))) is not None:
            return folder
        print(f"  {LIFTOFF_PLAYER.parts[0]} not found at {raw}. Try again.")


def interactive_flow(liftoff_dir: Path, *, build_from_source: bool, update_prebuilt: bool) -> int:
    print("\n=== Liftoff-AIGP Mod Installer ===")
    print_status(liftoff_dir)

    if not has_bepinex(liftoff_dir):
        ans = input(f"\nBepInEx 5 is not installed in {liftoff_dir}. Download & install BepInEx {BEPINEX_VERSION} now? [Y/n] ").strip().lower()
        if ans in ("", "y", "yes"):
            install_bepinex(liftoff_dir)
        else:
            print("Cannot install BepInEx plugins without BepInEx 5. Aborting.")
            return 1

    print("\nChoose an action:")
    print("  [1] Install BOTH (AigpGateMod + MiniflightBridge)  [default]")
    print("  [2] Install AigpGateMod only     - 270x270cm AIGP gates & stock gate swap")
    print("  [3] Install MiniflightBridge only - Auto-launch, headless, UDP sticks & race telemetry")
    print("  [4] Uninstall mods")
    print("  [5] Quit")
    choice = input("\nSelection [1]: ").strip() or "1"

    if choice == "5":
        return 0
    if choice == "4":
        print("\nUninstall which mods?")
        print("  [1] Both  [2] AigpGateMod  [3] MiniflightBridge  [4] Cancel")
        u = input("Selection [1]: ").strip() or "1"
        u_map = {"1": ["gates", "bridge"], "2": ["gates"], "3": ["bridge"]}
        if u not in u_map:
            return 0
        for m in u_map[u]:
            uninstall_mod(m, liftoff_dir)
        return 0

    sel_map = {"1": ["gates", "bridge"], "2": ["gates"], "3": ["bridge"]}
    if choice not in sel_map:
        print(f"Invalid selection: {choice!r}")
        return 1
    selected = sel_map[choice]

    if not build_from_source and shutil.which("dotnet"):
        mode = input("Install prebuilt DLLs [P] (instant) or build from C# source [B]? [P/b]: ").strip().lower()
        build_from_source = mode in ("b", "build")

    print()
    for m in selected:
        install_mod(m, liftoff_dir, build_from_source=build_from_source, update_prebuilt=update_prebuilt)

    print("\nDone! Final status:")
    print_status(liftoff_dir)
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument(
        "--mods",
        help="mods to install: 'both', 'gates' (AigpGateMod), 'bridge' (MiniflightBridge), or comma-separated",
    )
    parser.add_argument(
        "--uninstall",
        nargs="?",
        const="both",
        default=None,
        help="uninstall mods ('both', 'gates', or 'bridge')",
    )
    parser.add_argument("--status", action="store_true", help="print detected Liftoff install and mod status")
    parser.add_argument("--liftoff-dir", type=Path, default=None, help="explicit path to Liftoff install folder")
    parser.add_argument("--build", action="store_true", help="compile selected mods from C# source via dotnet SDK")
    parser.add_argument(
        "--update-prebuilt",
        action="store_true",
        help="when used with --build, also refresh prebuilt/ binaries in this repo",
    )
    parser.add_argument(
        "--install-bepinex",
        action="store_true",
        help="download and install BepInEx 5 if missing",
    )
    parser.add_argument("-y", "--yes", action="store_true", help="non-interactive mode (no prompts)")
    args = parser.parse_args(argv)

    liftoff_dir = detect_liftoff_dir(args.liftoff_dir)
    if liftoff_dir is None:
        if args.yes or args.liftoff_dir is not None:
            print(
                f"ERROR: Could not find {LIFTOFF_PLAYER.parts[0]}"
                + (f" in {args.liftoff_dir}" if args.liftoff_dir else " in Steam libraries")
                + ". Pass --liftoff-dir PATH.",
                file=sys.stderr,
            )
            return 1
        liftoff_dir = prompt_liftoff_dir()

    if args.status:
        print_status(liftoff_dir)
        return 0

    if args.uninstall is not None:
        for m in parse_mod_selection(args.uninstall):
            uninstall_mod(m, liftoff_dir)
        return 0

    if args.mods is None:
        if args.yes:
            selected = ["gates", "bridge"]
        else:
            return interactive_flow(
                liftoff_dir,
                build_from_source=args.build,
                update_prebuilt=args.update_prebuilt,
            )
    else:
        selected = parse_mod_selection(args.mods)

    if not has_bepinex(liftoff_dir):
        if args.install_bepinex:
            install_bepinex(liftoff_dir)
        elif not args.yes:
            ans = input(f"BepInEx 5 not found in {liftoff_dir}. Download & install BepInEx {BEPINEX_VERSION}? [Y/n] ").strip().lower()
            if ans in ("", "y", "yes"):
                install_bepinex(liftoff_dir)
            else:
                print("BepInEx 5 is required. Aborting.", file=sys.stderr)
                return 1
        else:
            print(
                f"ERROR: BepInEx 5 not found in {liftoff_dir}. Re-run with --install-bepinex.",
                file=sys.stderr,
            )
            return 1

    for m in selected:
        install_mod(
            m,
            liftoff_dir,
            build_from_source=args.build,
            update_prebuilt=args.update_prebuilt,
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
