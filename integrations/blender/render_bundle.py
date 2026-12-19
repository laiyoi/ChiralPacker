"""
One-command orchestrator for ChiralPacker Blender pipeline:
  1) Builds a PBR-textured, studio-lit, auto-framed .blend project from a ChiralPacker bundle
  2) Imports each animations/clips/*.smd and renders individual video clips in Blender EEVEE
  3) Uses FFmpeg to burn the animation name onto the top-left corner and concatenate into one .mp4

Examples:
  python integrations/blender/render_bundle.py --bundle out/bb_pod
  python integrations/blender/render_bundle.py --bundle out/odradek --max-clips 5 --res 1280x720
  python integrations/blender/render_bundle.py --bundle out/bb_pod --build-only
  python integrations/blender/render_bundle.py --bundle out/bb_pod --blend out/bb_pod/blender/bb_pod.blend
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
from pathlib import Path


def resolve_blender(explicit: str | None) -> str:
    if explicit and Path(explicit).exists():
        return str(Path(explicit).resolve())
    env = os.environ.get("BLENDER_PATH")
    if env and Path(env).exists():
        return str(Path(env).resolve())
    found = shutil.which("blender")
    if found:
        return found
    for base in (Path(r"C:\Program Files\Blender Foundation"), Path(r"K:\SteamLibrary\steamapps\common\Blender")):
        if base.is_dir():
            if (base / "blender.exe").exists():
                return str(base / "blender.exe")
            for exe in sorted(base.glob("**/blender.exe"), reverse=True):
                return str(exe)
    raise FileNotFoundError("Could not locate blender.exe. Pass --blender or add Blender to PATH.")


def main() -> int:
    p = argparse.ArgumentParser(description="End-to-end ChiralPacker -> Blender (.blend + PBR + camera + SMD render) -> FFmpeg labeled preview .mp4")
    p.add_argument("--bundle", required=True, help="Path to ChiralPacker exported bundle directory.")
    p.add_argument("--blender", default=None, help="Explicit path to blender.exe.")
    p.add_argument("--ffmpeg", default=None, help="Explicit path to ffmpeg.exe.")
    p.add_argument("--blend", default=None, help="Optional existing .blend to open and reuse (keeps custom camera/materials).")
    p.add_argument("--cast", default=None, help="Optional explicit .cast path.")
    p.add_argument("--out-dir", default=None, help="Output folder (defaults to <bundle>/blender).")
    p.add_argument("--build-only", action="store_true", help="Only build and save the .blend project.")
    p.add_argument("--concat-only", action="store_true", help="Skip Blender; only run FFmpeg label + concat on existing render_manifest.json.")
    p.add_argument("--res", default="1280x720", help="Render resolution WxH (default: 1280x720).")
    p.add_argument("--fps", type=int, default=30, help="Render FPS (default: 30).")
    p.add_argument("--samples", type=int, default=16, help="EEVEE samples (default: 16).")
    p.add_argument("--cam-azimuth", type=float, default=32.0, help="Camera azimuth degrees (default: 32).")
    p.add_argument("--cam-elevation", type=float, default=18.0, help="Camera elevation degrees (default: 18).")
    p.add_argument("--cam-distance-scale", type=float, default=1.25, help="Camera distance multiplier (default: 1.25).")
    p.add_argument("--lens", type=float, default=50.0, help="Camera lens mm (default: 50).")
    p.add_argument("--no-orbit", action="store_true", help="Disable camera Z-axis orbit during animation renders.")
    p.add_argument("--orbit-min-dps", type=float, default=18.0, help="Minimum camera Z-orbit speed in deg/sec (default: 18).")
    p.add_argument("--orbit-max-dps", type=float, default=45.0, help="Maximum camera Z-orbit speed in deg/sec for short clips (default: 45).")
    p.add_argument("--max-clips", type=int, default=0, help="Max clips to render (0 = all).")
    p.add_argument("--filter", default="", help="Substring filter for SMD filenames.")
    p.add_argument("--skip-existing", action="store_true", help="Skip clips already rendered.")
    p.add_argument("--fontsize", type=int, default=20, help="FFmpeg top-left text size (default: 20).")
    p.add_argument("--cpu", action="store_true", help="Force libx264 CPU encoding in FFmpeg.")
    args = p.parse_args()

    script_dir = Path(__file__).resolve().parent
    build_script = script_dir / "build_and_render.py"
    concat_script = script_dir / "concat_preview.py"
    bundle_dir = Path(args.bundle).resolve()

    if not args.concat_only:
        blender = resolve_blender(args.blender)
        cmd = [blender, "--background"]
        if args.blend:
            cmd.append(str(Path(args.blend).resolve()))
        cmd += [
            "--python", str(build_script),
            "--",
            "--bundle", str(bundle_dir),
            "--res", args.res,
            "--fps", str(args.fps),
            "--samples", str(args.samples),
            "--cam-azimuth", str(args.cam_azimuth),
            "--cam-elevation", str(args.cam_elevation),
            "--cam-distance-scale", str(args.cam_distance_scale),
            "--lens", str(args.lens),
            "--orbit-min-dps", str(args.orbit_min_dps),
            "--orbit-max-dps", str(args.orbit_max_dps),
            "--max-clips", str(args.max_clips),
        ]
        if args.no_orbit:
            cmd.append("--no-orbit")
        if args.blend:
            cmd.append("--reuse-scene")
        if args.cast:
            cmd += ["--cast", args.cast]
        if args.out_dir:
            cmd += ["--out-dir", args.out_dir]
        if args.build_only:
            cmd.append("--build-only")
        if args.filter:
            cmd += ["--filter", args.filter]
        if args.skip_existing:
            cmd.append("--skip-existing")

        print("=== Phase 1: Blender build & render ===")
        print("CMD:", " ".join(cmd))
        res = subprocess.run(cmd)
        if res.returncode != 0:
            print(f"[ERROR] Blender exited with code {res.returncode}", file=sys.stderr)
            return res.returncode

    if args.build_only:
        return 0

    print("\n=== Phase 2: FFmpeg label overlay & video concatenation ===")
    concat_cmd = [
        sys.executable, str(concat_script),
        "--bundle", str(bundle_dir),
        "--fontsize", str(args.fontsize),
    ]
    if args.out_dir:
        concat_cmd += ["--work-dir", args.out_dir]
    if args.ffmpeg:
        concat_cmd += ["--ffmpeg", args.ffmpeg]
    if args.cpu:
        concat_cmd.append("--cpu")

    res = subprocess.run(concat_cmd)
    return res.returncode


if __name__ == "__main__":
    raise SystemExit(main())
