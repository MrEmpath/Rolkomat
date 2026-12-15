"""
Local Python bridge for generating VEGAS Pro 19-compatible external-link AAF timelines
using pyaaf2. Invoked by Rollkomat strictly via ProcessStartInfo.ArgumentList as a read-only
companion process (source video, image, and audio files are never copied or modified).
"""

from __future__ import annotations

import argparse
from fractions import Fraction
import json
import math
import os
import sys
import tempfile
import urllib.parse
from typing import Any

PROTECTED_EXTENSIONS = {
    ".rkmproj",
    ".mp4",
    ".mov",
    ".mkv",
    ".avi",
    ".mts",
    ".m2ts",
    ".mxf",
    ".wmv",
    ".mp3",
    ".wav",
    ".jpg",
    ".jpeg",
    ".png",
    ".bmp",
}

# Standard AAF Edit Protocol AUIDs for MonoAudioGain and its Rational Amplitude parameter.
MONO_AUDIO_GAIN_OP_AUID = "9d2ea890-0968-11d3-8a38-0050040ef7d2"
AMPLITUDE_PARAM_AUID = "e44be440-1274-11d3-8a3b-0050040ef7d2"


def check_environment() -> int:
    """Verify that pyaaf2 is importable inside the active Python environment."""
    try:
        import aaf2  # type: ignore

        version = getattr(aaf2, "__version__", "unknown")
        payload = {"status": "ok", "library": "pyaaf2", "version": str(version)}
        print(json.dumps(payload))
        return 0
    except Exception as exc:  # pragma: no cover - runtime environment check
        payload = {"status": "error", "library": "pyaaf2", "message": str(exc)}
        print(json.dumps(payload), file=sys.stderr)
        return 1


def to_file_uri(windows_path: str) -> str:
    """Convert an absolute local or UNC Windows path into an RFC-3986 UTF-8 file:/// URI."""
    abs_path = os.path.abspath(windows_path).replace("\\", "/")
    if abs_path.startswith("//"):
        # UNC share path: //server/share/folder/file -> file://server/share/folder/file
        rest = abs_path[2:]
        parts = [urllib.parse.quote(seg, safe="") for seg in rest.split("/") if seg]
        return "file://" + "/".join(parts)

    parts = abs_path.split("/")
    encoded: list[str] = []
    for idx, seg in enumerate(parts):
        if idx == 0 and len(seg) == 2 and seg[0].isalpha() and seg[1] == ":":
            encoded.append(seg)
        elif seg:
            encoded.append(urllib.parse.quote(seg, safe=""))
    return "file:///" + "/".join(encoded)


def seconds_to_units(seconds: float, rate: Fraction) -> int:
    """Convert finite non-negative seconds to exact integer edit units (midpoint away from zero)."""
    if not math.isfinite(seconds) or seconds <= 0.0:
        return 0
    return max(0, int(math.floor(seconds * float(rate) + 0.5)))


def validate_output_path(output_path: str) -> str:
    """Guard against traversal, missing .aaf extension, or overwriting protected media/sidecar/project files."""
    if not output_path or not output_path.strip():
        raise ValueError("Output AAF path cannot be empty.")

    raw = output_path.strip()
    if any(ord(ch) < 32 for ch in raw):
        raise ValueError("Output AAF path contains invalid control characters.")

    parts = raw.replace("/", "\\").split("\\")
    if any(seg == ".." for seg in parts):
        raise ValueError("Output AAF path must not contain parent directory traversal ('..').")

    lower = raw.lower()
    if lower.endswith(".rollkomat.json"):
        raise ValueError("Output AAF path cannot overwrite a .rollkomat.json sidecar file.")

    _, ext = os.path.splitext(lower)
    if ext in PROTECTED_EXTENSIONS:
        raise ValueError(f"Output AAF path cannot overwrite a protected file extension ('{ext}').")

    if ext != ".aaf":
        raise ValueError("Output AAF path must end with the '.aaf' extension.")

    return os.path.abspath(raw)


def ensure_mono_audio_gain_defs(f: Any, aaf2_module: Any) -> tuple[Any, Any]:
    """
    Ensure the standard AAF Edit Protocol MonoAudioGain OperationDef and Rational Amplitude
    ParameterDef exist in the file dictionary (fresh pyaaf2 files start without them registered).
    """
    auid_cls = aaf2_module.auid.AUID

    param_def = None
    for candidate in ("Amplitude", AMPLITUDE_PARAM_AUID):
        try:
            param_def = f.dictionary.lookup_parameterdef(candidate)
            if param_def is not None:
                break
        except Exception:
            continue

    if param_def is None:
        rational_type = f.dictionary.lookup_typedef("Rational")
        param_def = f.create.ParameterDef(
            auid_cls(AMPLITUDE_PARAM_AUID),
            "Amplitude",
            "Linear audio gain factor",
            rational_type,
        )
        f.dictionary.register_def(param_def)

    op_def = None
    for candidate in ("MonoAudioGain", MONO_AUDIO_GAIN_OP_AUID):
        try:
            op_def = f.dictionary.lookup_operationdef(candidate)
            if op_def is not None:
                break
        except Exception:
            continue

    if op_def is None:
        op_def = f.create.OperationDef(
            auid_cls(MONO_AUDIO_GAIN_OP_AUID),
            "MonoAudioGain",
            "Constant mono/track audio gain",
        )
        op_def.media_kind = "sound"
        op_def["IsTimeWarp"].value = False
        op_def["NumberInputs"].value = 1
        op_def["OperationCategory"].value = "OperationCategory_Effect"
        op_def["Bypass"].value = 1
        op_def["ParametersDefined"].append(param_def)
        f.dictionary.register_def(op_def)

    return op_def, param_def


def build_muted_audio_clip(
    f: Any,
    aaf2_module: Any,
    source_clip: Any,
    length: int,
    warnings: list[str],
) -> Any:
    """
    Wrap an audio SourceClip in a MonoAudioGain OperationGroup with constant Rational(0, 1) gain
    so linked clip audio remains on the timeline muted and ready to unmute in VEGAS Pro 19.
    """
    try:
        op_def, param_def = ensure_mono_audio_gain_defs(f, aaf2_module)
        op_group = f.create.OperationGroup(op_def, length=length)
        op_group.media_kind = "sound"
        op_group.segments.append(source_clip)

        gain_value = f.create.ConstantValue(param_def, Fraction(0, 1))
        op_group.parameters.append(gain_value)
        return op_group
    except Exception as exc:
        warnings.append(f"Could not attach AAF MonoAudioGain mute operation ({exc}); exported A1 clip audio unmuted.")
        return source_clip


def create_external_asset_mobs(
    f: Any,
    asset_name: str,
    file_path: str,
    edit_rate: Fraction,
    total_length_units: int,
    has_picture: bool,
    has_sound: bool,
) -> tuple[Any, int | None, int | None]:
    """
    Create an external-link SourceMob (ImportDescriptor + NetworkLocator) and MasterMob
    without embedding raw media bytes.
    """
    source_mob = f.create.SourceMob(asset_name)
    f.content.mobs.append(source_mob)

    descriptor = f.create.ImportDescriptor()
    locator = f.create.NetworkLocator()
    locator["URLString"].value = to_file_uri(file_path)
    descriptor["Locator"].append(locator)
    source_mob.descriptor = descriptor

    master_mob = f.create.MasterMob(asset_name)
    f.content.mobs.append(master_mob)

    pic_slot_id: int | None = None
    snd_slot_id: int | None = None
    next_slot_id = 1
    safe_total = max(1, total_length_units)

    if has_picture:
        src_pic_slot = source_mob.create_picture_slot(edit_rate)
        src_pic_slot.slot_id = next_slot_id
        src_pic_slot.segment = f.create.SourceClip(media_kind="picture", start=0, length=safe_total)

        mst_pic_slot = master_mob.create_picture_slot(edit_rate)
        mst_pic_slot.slot_id = next_slot_id
        mst_pic_slot.segment = source_mob.create_source_clip(slot_id=next_slot_id, start=0, length=safe_total)
        pic_slot_id = next_slot_id
        next_slot_id += 1

    if has_sound:
        src_snd_slot = source_mob.create_sound_slot(edit_rate)
        src_snd_slot.slot_id = next_slot_id
        src_snd_slot.segment = f.create.SourceClip(media_kind="sound", start=0, length=safe_total)

        mst_snd_slot = master_mob.create_sound_slot(edit_rate)
        mst_snd_slot.slot_id = next_slot_id
        mst_snd_slot.segment = source_mob.create_source_clip(slot_id=next_slot_id, start=0, length=safe_total)
        snd_slot_id = next_slot_id

    return master_mob, pic_slot_id, snd_slot_id


def export_aaf(manifest_path: str, output_path: str) -> int:
    """Build an external-link AAF file from a validated JSON manifest and replace output atomically."""
    temp_aaf_path: str | None = None
    try:
        try:
            import aaf2  # type: ignore
        except Exception as exc:
            raise RuntimeError(f"pyaaf2 is not available: {exc}") from exc

        if not manifest_path or not os.path.isfile(manifest_path):
            raise FileNotFoundError(f"Manifest file not found: {manifest_path}")

        output_abs = validate_output_path(output_path)

        with open(manifest_path, "r", encoding="utf-8") as handle:
            manifest = json.load(handle)

        if not isinstance(manifest, dict):
            raise ValueError("Manifest JSON root must be an object.")

        project_name = str(manifest.get("project_name") or "RollkomatReel").strip() or "RollkomatReel"
        fps_num = int(manifest.get("fps_num") or 30)
        fps_den = int(manifest.get("fps_den") or 1)
        if fps_num <= 0 or fps_den <= 0:
            raise ValueError("Manifest contains invalid rational frame rate.")

        edit_rate = Fraction(fps_num, fps_den)
        nominal_fps = max(1, int(math.floor(float(edit_rate) + 0.5)))
        mute_original_clip_audio = bool(manifest.get("mute_original_clip_audio", True))
        slots = manifest.get("slots")
        audio_track = manifest.get("audio_track")

        if not isinstance(slots, list) or len(slots) == 0:
            raise ValueError("Manifest contains no timeline slots to export.")

        # Precompute maximum required length and audio presence per unique source file
        # so reused still images or video clips never exceed their MasterMob/SourceMob length.
        asset_max_units: dict[str, int] = {}
        asset_has_audio: dict[str, bool] = {}

        for slot in slots:
            file_path = str(slot["file_path"])
            is_still = bool(slot.get("is_still_image", False))
            has_audio = bool(slot.get("has_audio_stream", False)) and not is_still

            tl_start = seconds_to_units(float(slot["timeline_start_seconds"]), edit_rate)
            tl_end = max(tl_start + 1, seconds_to_units(float(slot["timeline_end_seconds"]), edit_rate))
            span_units = tl_end - tl_start
            src_in = 0 if is_still else seconds_to_units(float(slot["source_in_seconds"]), edit_rate)
            src_total = max(
                src_in + span_units,
                seconds_to_units(float(slot.get("source_total_duration_seconds") or 0.0), edit_rate),
            )

            cache_key = os.path.normcase(os.path.abspath(file_path))
            asset_max_units[cache_key] = max(asset_max_units.get(cache_key, 1), src_total)
            asset_has_audio[cache_key] = asset_has_audio.get(cache_key, False) or has_audio

        output_dir = os.path.dirname(output_abs)
        if output_dir:
            os.makedirs(output_dir, exist_ok=True)

        fd, temp_aaf_path = tempfile.mkstemp(prefix=".rollkomat_aaf_", suffix=".aaf", dir=output_dir)
        os.close(fd)
        if os.path.exists(temp_aaf_path):
            os.remove(temp_aaf_path)

        warnings: list[str] = []
        exported_video_events = 0
        exported_clip_audio_events = 0
        included_music = False

        with aaf2.open(temp_aaf_path, "w") as f:
            comp_mob = f.create.CompositionMob(project_name)
            comp_mob.usage = "Usage_TopLevel"
            f.content.mobs.append(comp_mob)

            # Timecode track (NDF) attached to CompositionMob via an explicit timecode sequence slot
            tc_slot = comp_mob.create_empty_sequence_slot(edit_rate, media_kind="timecode")
            tc_slot.slot_id = 1
            tc_slot.name = "TC1"
            tc_component = f.create.Timecode(fps=nominal_fps, drop=False, length=1)
            tc_component.start = 0
            tc_slot.segment.components.append(tc_component)

            # Picture track (V1)
            pic_slot = comp_mob.create_picture_slot(edit_rate)
            pic_slot.slot_id = 2
            pic_slot.name = "V1"
            pic_seq = f.create.Sequence("picture")
            pic_slot.segment = pic_seq

            # Original clip audio track (A1) - appended only if at least one video clip carries audio
            any_clip_audio = any(asset_has_audio.values())
            clip_audio_seq = None
            if any_clip_audio:
                a1_slot = comp_mob.create_sound_slot(edit_rate)
                a1_slot.slot_id = 3
                a1_slot.name = "A1 (Original Clip Audio)"
                clip_audio_seq = f.create.Sequence("sound")
                a1_slot.segment = clip_audio_seq

            mob_cache: dict[str, tuple[Any, int | None, int | None]] = {}
            pic_cursor = 0
            a1_cursor = 0
            mute_warning_emitted = False

            for slot in slots:
                file_path = str(slot["file_path"])
                display_name = str(slot.get("display_name") or os.path.basename(file_path))
                is_still = bool(slot.get("is_still_image", False))
                has_audio = bool(slot.get("has_audio_stream", False)) and not is_still

                tl_start = seconds_to_units(float(slot["timeline_start_seconds"]), edit_rate)
                tl_end = max(tl_start + 1, seconds_to_units(float(slot["timeline_end_seconds"]), edit_rate))
                span_units = tl_end - tl_start

                # Guard monotonic non-overlapping cursor so V1 and A1 never desynchronize.
                effective_start = max(tl_start, pic_cursor)
                src_in = 0 if is_still else seconds_to_units(float(slot["source_in_seconds"]), edit_rate)

                cache_key = os.path.normcase(os.path.abspath(file_path))
                if cache_key not in mob_cache:
                    mob_cache[cache_key] = create_external_asset_mobs(
                        f,
                        asset_name=display_name,
                        file_path=file_path,
                        edit_rate=edit_rate,
                        total_length_units=asset_max_units[cache_key],
                        has_picture=True,
                        has_sound=asset_has_audio[cache_key],
                    )

                master_mob, pic_slot_id, snd_slot_id = mob_cache[cache_key]

                if effective_start > pic_cursor:
                    pic_seq.components.append(f.create.Filler("picture", length=effective_start - pic_cursor))
                    pic_cursor = effective_start

                v_clip = master_mob.create_source_clip(slot_id=pic_slot_id, start=src_in, length=span_units)
                pic_seq.components.append(v_clip)
                pic_cursor += span_units
                exported_video_events += 1

                if clip_audio_seq is not None and has_audio and snd_slot_id is not None:
                    if effective_start > a1_cursor:
                        clip_audio_seq.components.append(f.create.Filler("sound", length=effective_start - a1_cursor))
                        a1_cursor = effective_start

                    a_clip = master_mob.create_source_clip(slot_id=snd_slot_id, start=src_in, length=span_units)
                    if mute_original_clip_audio:
                        before_len = len(warnings)
                        a_clip = build_muted_audio_clip(f, aaf2, a_clip, span_units, warnings)
                        if len(warnings) > before_len and mute_warning_emitted:
                            warnings.pop()
                        elif len(warnings) > before_len:
                            mute_warning_emitted = True

                    clip_audio_seq.components.append(a_clip)
                    a1_cursor += span_units
                    exported_clip_audio_events += 1

            # Update Timecode length and pad A1 trailing filler to match final timeline length
            total_timeline_units = max(1, pic_cursor)
            tc_component.length = total_timeline_units
            if clip_audio_seq is not None and pic_cursor > a1_cursor:
                clip_audio_seq.components.append(f.create.Filler("sound", length=pic_cursor - a1_cursor))

            # Music track (A2)
            if isinstance(audio_track, dict) and audio_track.get("file_path"):
                music_path = str(audio_track["file_path"])
                music_start = seconds_to_units(float(audio_track.get("start_offset_seconds") or 0.0), edit_rate)
                music_play = max(1, seconds_to_units(float(audio_track.get("play_duration_seconds") or 0.0), edit_rate))
                music_total = max(
                    music_start + music_play,
                    seconds_to_units(float(audio_track.get("total_duration_seconds") or 0.0), edit_rate),
                )

                music_mob, _, music_snd_slot_id = create_external_asset_mobs(
                    f,
                    asset_name=os.path.basename(music_path),
                    file_path=music_path,
                    edit_rate=edit_rate,
                    total_length_units=music_total,
                    has_picture=False,
                    has_sound=True,
                )

                a2_slot = comp_mob.create_sound_slot(edit_rate)
                a2_slot.slot_id = 4 if any_clip_audio else 3
                a2_slot.name = "A2 (Music Track)"
                a2_seq = f.create.Sequence("sound")
                a2_slot.segment = a2_seq
                a2_seq.components.append(
                    music_mob.create_source_clip(slot_id=music_snd_slot_id, start=music_start, length=music_play)
                )
                included_music = True

        os.replace(temp_aaf_path, output_abs)
        print(
            json.dumps(
                {
                    "status": "ok",
                    "output_path": output_abs,
                    "video_events": exported_video_events,
                    "clip_audio_events": exported_clip_audio_events,
                    "included_music": included_music,
                    "warnings": warnings,
                }
            )
        )
        return 0
    except Exception as exc:
        print(json.dumps({"status": "error", "message": str(exc)}), file=sys.stderr)
        return 1
    finally:
        if temp_aaf_path and os.path.exists(temp_aaf_path):
            try:
                os.remove(temp_aaf_path)
            except OSError:
                pass


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Rollkomat local external-link AAF export bridge powered by pyaaf2."
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Verify pyaaf2 availability and return JSON status.",
    )
    parser.add_argument(
        "--export",
        action="store_true",
        help="Export an external-link AAF file from a validated JSON manifest.",
    )
    parser.add_argument(
        "--manifest",
        type=str,
        help="Path to the temporary JSON timeline manifest generated by Rollkomat.",
    )
    parser.add_argument(
        "--output",
        type=str,
        help="Destination path for the generated .aaf file.",
    )
    args = parser.parse_args()

    if args.check:
        return check_environment()

    if args.export:
        if not args.manifest or not args.output:
            print(
                json.dumps({"status": "error", "message": "--export requires both --manifest and --output."}),
                file=sys.stderr,
            )
            return 2
        return export_aaf(args.manifest, args.output)

    parser.print_help(sys.stderr)
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
