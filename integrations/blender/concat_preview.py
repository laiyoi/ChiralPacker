"""
FFmpeg post-processor for ChiralPacker Blender animation renders:
- Burns animation name (and frame count / event label) onto top-left corner via drawtext
- Uses h264_nvenc when available, falling back automatically to libx264
- Concatenates all processed clips into a single preview .mp4

Usage:
  python integrations/blender/concat_preview.py --bundle out/bb_pod
"""

from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path


def resolve_ffmpeg(explicit: str | None) -> str:
    if explicit and Path(explicit).exists():
        return str(Path(explicit).resolve())
    env = os.environ.get("FFMPEG_PATH")
    if env and Path(env).exists():
        return str(Path(env).resolve())
    found = shutil.which("ffmpeg")
    if found:
        return found
    for cand in (r"D:\ffmpeg\bin\ffmpeg.exe", r"C:\ffmpeg\bin\ffmpeg.exe"):
        if Path(cand).exists():
            return cand
    raise FileNotFoundError("Could not locate ffmpeg.exe. Pass --ffmpeg or add ffmpeg to PATH.")


def resolve_font(explicit: str | None) -> str:
    if explicit and Path(explicit).exists():
        return str(Path(explicit).resolve())
    for cand in (
        r"C:\Windows\Fonts\msyh.ttc",
        r"C:\Windows\Fonts\consola.ttf",
        r"C:\Windows\Fonts\arial.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    ):
        if Path(cand).exists():
            return cand
    return ""


def escape_drawtext(text: str) -> str:
    return (
        text.replace("\\", "\\\\")
        .replace(":", "\\:")
        .replace("'", "\\'")
        .replace("%", "\\%")
    )


def escape_fontfile(path: str) -> str:
    # FFmpeg filter syntax requires forward slashes and escaped colon on Windows (e.g. C\:/Windows/Fonts/msyh.ttc)
    return path.replace("\\", "/").replace(":", "\\:")


def encode_clip_with_label(
    ffmpeg: str,
    src_video: Path,
    dst_mp4: Path,
    label_text: str,
    fontfile: str,
    fontsize: int,
    prefer_nvenc: bool,
    target_fps: int = 30,
) -> tuple[bool, bool]:
    """Returns (success, used_nvenc)."""
    text_esc = escape_drawtext(label_text)
    font_opt = f":fontfile='{escape_fontfile(fontfile)}'" if fontfile else ""
    drawtext = (
        f"drawtext=text='{text_esc}'"
        f"{font_opt}"
        f":fontsize={fontsize}"
        f":fontcolor=white"
        f":box=1"
        f":boxcolor=black@0.65"
        f":boxborderw=8"
        f":x=14"
        f":y=14"
        f":line_spacing=6"
    )

    encoders = (
        [("h264_nvenc", ["-c:v", "h264_nvenc", "-preset", "p1", "-cq", "23"]),
         ("libx264", ["-c:v", "libx264", "-preset", "fast", "-crf", "21"])]
        if prefer_nvenc
        else [("libx264", ["-c:v", "libx264", "-preset", "fast", "-crf", "21"])]
    )

    for enc_name, enc_args in encoders:
        cmd = [
            ffmpeg, "-y",
            "-i", str(src_video),
            "-vf", drawtext,
            "-r", str(target_fps),
            *enc_args,
            "-an",
            "-pix_fmt", "yuv420p",
            str(dst_mp4),
        ]
        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if res.returncode == 0 and dst_mp4.exists() and dst_mp4.stat().st_size > 0:
            return True, (enc_name == "h264_nvenc")
        if enc_name == "h264_nvenc":
            print("  [INFO] h264_nvenc unavailable or failed; falling back to libx264...")
        else:
            print(f"  [ERROR] ffmpeg failed for {src_video.name}: {res.stderr[-300:]}")
    return False, False


def main() -> int:
    p = argparse.ArgumentParser(description="Overlay animation names on top-left and concatenate rendered clips via FFmpeg.")
    p.add_argument("--bundle", required=True, help="Path to ChiralPacker bundle directory.")
    p.add_argument("--work-dir", default=None, help="Blender output directory (defaults to <bundle>/blender).")
    p.add_argument("--ffmpeg", default=None, help="Path to ffmpeg executable.")
    p.add_argument("--font", default=None, help="Path to .ttf/.ttc font file.")
    p.add_argument("--fontsize", type=int, default=20, help="Overlay font size (default: 20).")
    p.add_argument("--output", default=None, help="Output merged .mp4 path.")
    p.add_argument("--cpu", action="store_true", help="Force libx264 CPU encoding instead of h264_nvenc.")
    args = p.parse_args()

    bundle_dir = Path(args.bundle).resolve()
    work_dir = Path(args.work_dir).resolve() if args.work_dir else (bundle_dir / "blender")
    manifest_path = work_dir / "render_manifest.json"
    if not manifest_path.exists():
        print(f"[ERROR] render_manifest.json not found at {manifest_path}", file=sys.stderr)
        return 1

    ffmpeg = resolve_ffmpeg(args.ffmpeg)
    fontfile = resolve_font(args.font)
    data = json.loads(manifest_path.read_text(encoding="utf-8"))
    clips = data.get("clips", [])
    valid_clips = [c for c in clips if c.get("status") in ("rendered", "skipped_existing") and Path(c["video_path"]).exists()]

    if not valid_clips:
        print("[WARN] No rendered clips found to process.")
        return 1

    labeled_dir = work_dir / "labeled_clips"
    labeled_dir.mkdir(parents=True, exist_ok=True)
    output_mp4 = Path(args.output).resolve() if args.output else (work_dir / f"{bundle_dir.name}_animations_preview.mp4")

    print(f"[FFmpeg] Using {ffmpeg} (font: {fontfile or 'default'})")
    print(f"[FFmpeg] Processing {len(valid_clips)} clip(s) with top-left animation labels...")

    prefer_nvenc = not args.cpu
    total = len(valid_clips)

    def _run_one(item: tuple[int, dict]) -> tuple[int, Path | None]:
        i, clip = item
        src = Path(clip["video_path"])
        dst = labeled_dir / f"{i:04d}_{src.stem}.mp4"
        name = clip.get("name") or src.stem
        fc = clip.get("rendered_frames") or clip.get("frame_count", 0)
        fps = clip.get("fps", 30)
        dur = fc / max(fps, 1)
        summary = (clip.get("summary_label") or "").strip()

        line1 = f"[{i:02d}/{total:02d}] {name}"
        line2 = f"{fc} frames ({dur:.2f}s)" + (f"  |  {summary}" if summary else "")
        label = f"{line1}\n{line2}"

        print(f"  [{i}/{total}] {src.name}")
        ok, _ = encode_clip_with_label(ffmpeg, src, dst, label, fontfile, args.fontsize, prefer_nvenc, target_fps=fps)
        return i, (dst if ok else None)

    max_workers = min(4, max(1, total))
    with ThreadPoolExecutor(max_workers=max_workers) as pool:
        results = list(pool.map(_run_one, enumerate(valid_clips, start=1)))

    processed = [p for _, p in sorted(results, key=lambda x: x[0]) if p is not None]

    if not processed:
        print("[ERROR] No clips were encoded successfully.", file=sys.stderr)
        return 1

    if len(processed) == 1:
        shutil.copy2(processed[0], output_mp4)
        print(f"[DONE] Single clip copied -> {output_mp4} ({output_mp4.stat().st_size / 1024 / 1024:.2f} MB)")
        return 0

    concat_list = labeled_dir / "concat_list.txt"
    with open(concat_list, "w", encoding="utf-8", newline="\n") as f:
        for pf in processed:
            escaped = str(pf).replace("\\", "/").replace("'", "'\\''")
            f.write(f"file '{escaped}'\n")

    concat_cmd = [
        ffmpeg, "-y",
        "-f", "concat",
        "-safe", "0",
        "-i", str(concat_list),
        "-c", "copy",
        str(output_mp4),
    ]
    print(f"[FFmpeg] Concatenating {len(processed)} clip(s) -> {output_mp4}")
    res = subprocess.run(concat_cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if res.returncode != 0:
        print(f"[ERROR] FFmpeg concat failed:\n{res.stderr[-500:]}", file=sys.stderr)
        return 1

    size_mb = output_mp4.stat().st_size / 1024 / 1024
    print(f"[DONE] Merged preview video -> {output_mp4} ({size_mb:.2f} MB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
