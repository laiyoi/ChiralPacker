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
import json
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
    p.add_argument("--samples", type=int, default=4, help="EEVEE samples (default: 4).")
    p.add_argument("--frame-step", type=int, default=0, help="Frame step (0 = auto: 2 for >=50fps source clips at <=35fps, else 1).")
    p.add_argument("--no-shadows", action="store_true", help="Disable EEVEE shadows for extra render speed.")
    p.add_argument("--show-untextured", action="store_true", help="Keep untextured helper/FX white-card meshes visible.")
    p.add_argument("--workers", type=int, default=3, help="Number of parallel Blender render worker processes (default: 3).")
    p.add_argument("--cam-azimuth", type=float, default=32.0, help="Camera azimuth degrees (default: 32).")
    p.add_argument("--cam-elevation", type=float, default=18.0, help="Camera elevation degrees (default: 18).")
    p.add_argument("--cam-distance-scale", type=float, default=1.0, help="Camera distance multiplier (default: 1.0, targets ~70%% frame fill).")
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

    out_dir = Path(args.out_dir).resolve() if args.out_dir else (bundle_dir / "blender")
    blend_path = Path(args.blend).resolve() if args.blend else (out_dir / f"{bundle_dir.name}.blend")

    if not args.concat_only:
        blender = resolve_blender(args.blender)
        common_args = [
            "--bundle", str(bundle_dir),
            "--res", args.res,
            "--fps", str(args.fps),
            "--samples", str(args.samples),
            "--frame-step", str(args.frame_step),
            "--cam-azimuth", str(args.cam_azimuth),
            "--cam-elevation", str(args.cam_elevation),
            "--cam-distance-scale", str(args.cam_distance_scale),
            "--lens", str(args.lens),
            "--orbit-min-dps", str(args.orbit_min_dps),
            "--orbit-max-dps", str(args.orbit_max_dps),
            "--max-clips", str(args.max_clips),
            "--out-dir", str(out_dir),
        ]
        if args.no_shadows:
            common_args.append("--no-shadows")
        if args.show_untextured:
            common_args.append("--show-untextured")
        if args.no_orbit:
            common_args.append("--no-orbit")
        if args.cast:
            common_args += ["--cast", args.cast]
        if args.filter:
            common_args += ["--filter", args.filter]
        if args.skip_existing:
            common_args.append("--skip-existing")

        workers = max(1, args.workers)
        if args.build_only or workers == 1:
            cmd = [blender, "--background"]
            if args.blend:
                cmd.append(str(blend_path))
            cmd += ["--python", str(build_script), "--", *common_args]
            if args.blend:
                cmd.append("--reuse-scene")
            if args.build_only:
                cmd.append("--build-only")

            print("=== Phase 1: Blender build & render ===")
            print("CMD:", " ".join(cmd))
            res = subprocess.run(cmd)
            if res.returncode != 0:
                print(f"[ERROR] Blender exited with code {res.returncode}", file=sys.stderr)
                return res.returncode
        else:
            # Phase 1A: build .blend once if caller did not supply an existing one
            if not args.blend:
                build_cmd = [blender, "--background", "--python", str(build_script), "--", *common_args, "--build-only"]
                print("=== Phase 1A: Building shared .blend project ===")
                res = subprocess.run(build_cmd)
                if res.returncode != 0:
                    print(f"[ERROR] Blender scene build exited with code {res.returncode}", file=sys.stderr)
                    return res.returncode

            # Phase 1B: launch N parallel Blender workers on the saved .blend
            print(f"\n=== Phase 1B: Rendering animation shards in parallel ({workers} Blender workers) ===")
            procs: list[tuple[int, subprocess.Popen, Path]] = []
            for idx in range(workers):
                shard_manifest = out_dir / f"render_manifest_shard_{idx}.json"
                w_cmd = [
                    blender, "--background", str(blend_path),
                    "--python", str(build_script), "--",
                    *common_args,
                    "--reuse-scene",
                    "--shard-index", str(idx),
                    "--shard-count", str(workers),
                    "--manifest-out", str(shard_manifest),
                ]
                procs.append((idx, subprocess.Popen(w_cmd), shard_manifest))

            exit_codes = [p.wait() for _, p, _ in procs]
            if any(c != 0 for c in exit_codes):
                print(f"[ERROR] One or more Blender render workers failed: {exit_codes}", file=sys.stderr)
                return 1

            # Merge shard manifests sorted by original clip index
            all_clips = []
            for _, _, sm in procs:
                if sm.exists():
                    part = json.loads(sm.read_text(encoding="utf-8"))
                    all_clips.extend(part.get("clips", []))
                    try:
                        sm.unlink()
                    except OSError:
                        pass
            all_clips.sort(key=lambda c: c.get("index", 0))
            merged = {
                "bundle_name": bundle_dir.name,
                "bundle_dir": str(bundle_dir),
                "blend_path": str(blend_path),
                "fps": args.fps,
                "resolution": args.res,
                "total_clips": len(all_clips),
                "rendered": sum(1 for c in all_clips if c.get("status") == "rendered"),
                "skipped": sum(1 for c in all_clips if c.get("status") == "skipped_existing"),
                "failed": sum(1 for c in all_clips if c.get("status") not in ("rendered", "skipped_existing")),
                "clips": all_clips,
            }
            (out_dir / "render_manifest.json").write_text(json.dumps(merged, ensure_ascii=False, indent=2), encoding="utf-8")
            print(f"[MERGED] {merged['rendered']} rendered, {merged['skipped']} skipped, {merged['failed']} failed -> {out_dir / 'render_manifest.json'}")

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
