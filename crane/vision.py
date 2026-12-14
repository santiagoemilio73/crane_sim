"""crane vision: labelled camera images from the 3-D sim, for training an object detector.

render  runs the T2 player once per course seed with ``--crane-dataset DIR`` (Assets/Scripts/Course/Runtime/
        CourseDataset.cs): random boat-height views of the generated course under a random sun, each image with one
        line of frames.jsonl giving every course object in view (label, pixel box, visible share, cut-off share).
build   turns one or more such raw folders into a YOLO dataset (images/, labels/, data.yaml), split by course seed so
        no course layout is in both train and val, with optional camera-style photometric copies of train images.
check   counts a raw folder or a built dataset per class and split, checks every label, and draws previews.

Stdlib only, except --augment and previews, which need Pillow and numpy.
"""

import hashlib
import json
import os
import random
import shutil
import signal
import subprocess
import time
from pathlib import Path

from crane.output import FAILED, OK, Output

RAW_SCHEMA = 'crane.vision.raw/1'
BUILT_SCHEMA = 'crane.vision.dataset/1'
DEFAULT_OUT = Path.home() / '.cache' / 'crane' / 'vision'
IMAGE_EXT = ('.png', '.jpg', '.jpeg')


class VisionError(ValueError):
    """A bad input; the message names the fix."""


# ---- raw folders (what the player writes) ------------------------------------------------------------------------

def find_raw(sources):
    """Every raw folder (one with dataset.json of the raw schema) at or under each source, sorted, no repeats."""
    found = []
    for src in sources:
        root = Path(src).expanduser()
        if not root.exists():
            raise VisionError(f'{root} does not exist')
        metas = [root / 'dataset.json'] if (root / 'dataset.json').is_file() else sorted(root.rglob('dataset.json'))
        for meta in metas:
            try:
                doc = json.loads(meta.read_text())
            except (OSError, ValueError):
                continue
            if doc.get('schema') == RAW_SCHEMA and meta.parent not in found:
                found.append(meta.parent)
    if not found:
        raise VisionError(f"no rendered frames under {', '.join(map(str, sources))} (a folder with dataset.json from "
                          'crane vision render)')
    return found


def read_frames(raw):
    """(meta, frames) of one raw folder; frames whose image is missing are dropped (a run cut short)."""
    raw = Path(raw)
    meta = json.loads((raw / 'dataset.json').read_text())
    frames = []
    path = raw / 'frames.jsonl'
    if path.is_file():
        for line in path.read_text().splitlines():
            line = line.strip()
            if not line:
                continue
            try:
                f = json.loads(line)
            except ValueError:
                continue                                   # a line cut off when the player was stopped
            if (raw / f['image']).is_file():
                frames.append(f)
    return meta, frames


def course_seed(meta):
    return (meta.get('course') or {}).get('seed')


# ---- labels ---------------------------------------------------------------------------------------------------

def load_classes(path):
    """--classes FILE: a list of class names (kept in that order, everything else dropped), or a map from the sim's
    label to a class name (null drops it; names keep first-seen order). JSON, or YAML when PyYAML or crane's reader
    can parse it. Returns (names, {label: name or None}) where a None map means every label is its own class."""
    text = Path(path).expanduser().read_text()
    try:
        doc = json.loads(text)
    except ValueError:
        from crane import miniyaml
        doc = miniyaml.safe_load(text)
    if isinstance(doc, dict) and 'names' in doc and isinstance(doc['names'], (list, dict)):
        doc = doc['names']                                # a YOLO data.yaml: its names
        if isinstance(doc, dict):
            doc = [doc[k] for k in sorted(doc, key=int)]
    if isinstance(doc, list):
        names = [str(n) for n in doc]
        return names, {n: n for n in names}
    if isinstance(doc, dict):
        mapping = {str(k): (None if v in (None, '', 'null') else str(v)) for k, v in doc.items()}
        names = []
        for v in mapping.values():
            if v is not None and v not in names:
                names.append(v)
        return names, mapping
    raise VisionError(f'{path}: --classes wants a list of names or a map label: name')


def keep(obj, min_visible, min_pixels, max_truncated, box_key):
    box = obj.get(box_key) or obj.get('box')
    if not box or len(box) != 4:
        return None
    x0, y0, x1, y1 = box
    if x1 - x0 < min_pixels or y1 - y0 < min_pixels:
        return None
    if float(obj.get('visible', 1)) < min_visible or float(obj.get('truncated', 0)) > max_truncated:
        return None
    return box


def yolo_line(cls, box, width, height):
    x0, y0, x1, y1 = (max(0.0, min(float(v), lim)) for v, lim in zip(box, (width, height, width, height)))
    cx, cy, w, h = (x0 + x1) / 2 / width, (y0 + y1) / 2 / height, (x1 - x0) / width, (y1 - y0) / height
    return f'{cls} {cx:.6f} {cy:.6f} {w:.6f} {h:.6f}'


def val_units(units, val, salt):
    """The units (course seeds) that go to val: the round(val * n) of them, at least one when there are two or more,
    with the smallest salted hash, so the choice does not depend on the order they were rendered in."""
    units = list(units)
    if val <= 0 or len(units) < 2:
        return set()
    k = min(len(units) - 1, max(1, round(val * len(units))))
    ranked = sorted(units, key=lambda u: hashlib.sha256(f'{salt}:{u}'.encode()).hexdigest())
    return set(ranked[:k])


# ---- build -------------------------------------------------------------------------------------------------------

def build(sources, out, classes=None, val=0.2, salt='crane', min_visible=0.3, min_pixels=6, max_truncated=1.0,
          box='visible', augment=0, copy=False, log=None):
    """Write a YOLO dataset to OUT from raw folders; returns its manifest (also OUT/manifest.json)."""
    say = log or (lambda *_: None)
    raws = find_raw(sources)
    out = Path(out).expanduser().resolve()
    if out.exists() and any(out.iterdir()):
        if not _ours(out):
            raise VisionError(f'{out} is not empty and is not a crane vision dataset; pick a new --out')
        shutil.rmtree(out)                                 # an earlier build of ours: rebuilt whole
    box_key = {'visible': 'box', 'full': 'box_full'}[box]
    names, mapping = load_classes(classes) if classes else (None, None)

    # Every frame first: the labels seen fix the class list when none is given, and the units fix the split.
    items = []
    for raw in raws:
        meta, frames = read_frames(raw)
        if meta.get('black_frames'):
            say(f"warning: {raw} has {meta['black_frames']} all-black pictures; crane vision check {raw} says more")
        seed = course_seed(meta)
        for f in frames:
            items.append((raw, meta, seed, f))
    if not items:
        raise VisionError('the raw folders hold no frames yet; run crane vision render first')
    if names is None:
        names = sorted({o['label'] for _, _, _, f in items for o in f.get('objects') or []})
        mapping = {n: n for n in names}
    index = {n: i for i, n in enumerate(names)}

    units = sorted({(str(raw), seed) for raw, _, seed, _ in items}, key=str)
    seeds = sorted({seed for _, _, seed, _ in items}, key=str)
    by_frame = len(seeds) < 2 and val > 0
    held = val_units(seeds, val, salt)
    if by_frame:
        say(f'warning: one course seed only, so val is the last {val:.0%} of frames of each folder; the same '
            'buoys appear in both splits. Render more seeds for an honest val score.')

    counts = {s: {n: 0 for n in names} for s in ('train', 'val')}
    frames_in = {'train': 0, 'val': 0}
    empty = {'train': 0, 'val': 0}
    dropped = {}
    rng = random.Random(salt)
    to_augment = []
    per_raw = {}
    for raw, _, _, f in items:
        per_raw.setdefault(str(raw), []).append(f['frame'])
    for raw, meta, seed, f in items:
        if by_frame:
            frames_here = sorted(per_raw[str(raw)])
            cut = frames_here[int(len(frames_here) * (1 - val))] if len(frames_here) > 1 else None
            split = 'val' if cut is not None and f['frame'] >= cut else 'train'
        else:
            split = 'val' if seed in held else 'train'
        width, height = f['width'], f['height']
        lines = []
        for o in f.get('objects') or []:
            name = mapping.get(o['label']) if o['label'] in mapping else None
            if name is None or name not in index:
                dropped[o['label']] = dropped.get(o['label'], 0) + 1
                continue
            b = keep(o, min_visible, min_pixels, max_truncated, box_key)
            if b is None:
                continue
            lines.append(yolo_line(index[name], b, width, height))
            counts[split][name] += 1
        tag = f"s{seed if seed is not None else 'x'}-{_short(raw)}-{f['frame']:05d}"
        src = Path(raw) / f['image']
        image = out / 'images' / split / (tag + src.suffix)
        label = out / 'labels' / split / (tag + '.txt')
        image.parent.mkdir(parents=True, exist_ok=True)
        label.parent.mkdir(parents=True, exist_ok=True)
        _place(src, image, copy)
        label.write_text(''.join(line + '\n' for line in lines))
        frames_in[split] += 1
        empty[split] += not lines
        if split == 'train' and augment:
            to_augment.append((image, label))

    augmented = 0
    if augment:
        augmented = augment_images(to_augment, augment, rng, say)
        frames_in['train'] += augmented

    data_yaml = out / 'data.yaml'
    data_yaml.write_text('# made by crane vision build; train with e.g. `yolo detect train data=data.yaml`\n'
                         f'path: {json.dumps(str(out))}\ntrain: images/train\nval: images/val\n'
                         f'nc: {len(names)}\nnames:\n' + ''.join(f'  {i}: {json.dumps(n)}\n' for i, n in enumerate(names)))
    manifest = {
        'schema': BUILT_SCHEMA, 'out': str(out), 'format': 'yolo', 'names': names,
        'sources': [str(r) for r in raws], 'course_seeds': seeds, 'split_by': 'frame' if by_frame else 'course_seed',
        'frames': frames_in, 'empty_frames': empty, 'augmented': augmented, 'boxes': counts,
        'dropped_labels': dropped,
        'settings': {'val': val, 'salt': salt, 'min_visible': min_visible, 'min_pixels': min_pixels,
                     'max_truncated': max_truncated, 'box': box, 'augment': augment,
                     'classes': str(classes) if classes else None},
        'units': len(units),
    }
    (out / 'manifest.json').write_text(json.dumps(manifest, indent=1) + '\n')
    return manifest


def _ours(out):
    try:
        return json.loads((out / 'manifest.json').read_text()).get('schema') == BUILT_SCHEMA
    except (OSError, ValueError, AttributeError):
        return False


def _short(raw):
    return hashlib.sha256(str(Path(raw).resolve()).encode()).hexdigest()[:6]


def _place(src, dst, copy):
    if dst.exists():
        dst.unlink()
    if not copy:
        try:
            os.link(src, dst)
            return
        except OSError:
            pass
    shutil.copy2(src, dst)


# ---- augmentation (Pillow + numpy) ----------------------------------------------------------------------------------

def _imaging():
    try:
        import numpy as np
        from PIL import Image, ImageFilter
    except ImportError as error:
        raise VisionError(f'--augment and previews need Pillow and numpy ({error.name} is missing): '
                          'pip install pillow numpy') from None
    return np, Image, ImageFilter


def camera_look(img, rng):
    """One photometric copy as a real boat camera might give it: exposure and gamma, white balance, sensor noise,
    focus or motion blur, then JPEG compression. Geometry is unchanged, so the labels stay valid."""
    np, Image, ImageFilter = _imaging()
    a = np.asarray(img.convert('RGB'), dtype=np.float32) / 255.0
    gain, gamma = rng.uniform(0.6, 1.4), rng.uniform(0.75, 1.35)
    wb = np.array([rng.uniform(0.9, 1.1), 1.0, rng.uniform(0.9, 1.1)], dtype=np.float32)
    a = np.clip(a ** gamma * gain * wb, 0, 1)
    sigma = rng.uniform(0, 0.03)
    if sigma > 0.002:
        noise = np.random.default_rng(rng.randrange(1 << 30)).normal(0, sigma, a.shape).astype(np.float32)
        a = np.clip(a + noise, 0, 1)
    out = Image.fromarray((a * 255 + 0.5).astype(np.uint8))
    blur = rng.random()
    if blur < 0.3:
        out = out.filter(ImageFilter.GaussianBlur(rng.uniform(0.4, 1.6)))
    elif blur < 0.5:
        k = [0.0] * 25
        row = rng.randrange(5)
        for i in range(5):
            k[row * 5 + i] = 1 / 5                         # a short horizontal smear: the boat yawing
        out = out.filter(ImageFilter.Kernel((5, 5), k, 1))
    return out, rng.randint(35, 92)


def augment_images(pairs, copies, rng, say):
    """COPIES camera-look copies of each train (image, label) pair, saved as JPEG beside it; returns how many."""
    _, Image, _ = _imaging()
    made = 0
    for image, label in pairs:
        with Image.open(image) as img:
            img.load()
            for k in range(copies):
                look, quality = camera_look(img, rng)
                stem = f'{image.stem}-aug{k}'
                look.save(image.with_name(stem + '.jpg'), quality=quality)
                shutil.copyfile(label, label.with_name(stem + '.txt'))
                made += 1
    say(f'augmented: {made} camera-look copies of {len(pairs)} train images')
    return made


# ---- check -------------------------------------------------------------------------------------------------------

def check(source, previews=0, out=None):
    """(report, problems) for a built dataset (data.yaml) or raw folders; draws PREVIEWS images with their boxes."""
    root = Path(source).expanduser()
    problems = []
    if (root / 'data.yaml').is_file() and (root / 'manifest.json').is_file():
        manifest = json.loads((root / 'manifest.json').read_text())
        names = manifest['names']
        report = {'kind': 'dataset', 'path': str(root), 'names': names, 'splits': {}}
        drawn = []
        for split in ('train', 'val'):
            counts, sizes, frames, empty = {n: 0 for n in names}, [], 0, 0
            img_dir, lbl_dir = root / 'images' / split, root / 'labels' / split
            images = sorted(p for p in img_dir.glob('*') if p.suffix.lower() in IMAGE_EXT) if img_dir.is_dir() else []
            for img in images:
                frames += 1
                lbl = lbl_dir / (img.stem + '.txt')
                if not lbl.is_file():
                    problems.append(f'{img}: no label file')
                    continue
                rows = [r.split() for r in lbl.read_text().splitlines() if r.strip()]
                empty += not rows
                for r in rows:
                    if len(r) != 5:
                        problems.append(f'{lbl}: a line without 5 fields')
                        continue
                    c, *v = r
                    if not c.isdigit() or int(c) >= len(names):
                        problems.append(f'{lbl}: class {c} is not in names')
                        continue
                    x, y, w, h = map(float, v)
                    if not (0 <= x <= 1 and 0 <= y <= 1 and 0 < w <= 1 and 0 < h <= 1):
                        problems.append(f'{lbl}: box {v} is outside the image')
                        continue
                    counts[names[int(c)]] += 1
                    sizes.append(min(w, h))
                if previews and len(drawn) < previews and rows:
                    drawn.append((img, [(names[int(r[0])], _from_yolo(r[1:])) for r in rows if len(r) == 5
                                        and r[0].isdigit() and int(r[0]) < len(names)]))
            report['splits'][split] = {'frames': frames, 'empty_frames': empty, 'boxes': counts,
                                       'small_side_pct': _percentiles(sizes)}
        if not any(s['frames'] for s in report['splits'].values()):
            problems.append('no images in images/train or images/val')
        if not report['splits'].get('val', {}).get('frames'):
            problems.append('no val images: the training score would only measure memory (render more course seeds)')
        missing = [n for n in names if not sum(s['boxes'][n] for s in report['splits'].values())]
        if missing:
            problems.append(f"classes with no box at all: {', '.join(missing)}")
    else:
        raws = find_raw([root])
        counts, frames, empty, drawn, black = {}, 0, 0, [], 0
        for raw in raws:
            meta, fs = read_frames(raw)
            if meta.get('black_frames'):
                black += meta['black_frames']
                problems.append(f"{raw}: {meta['black_frames']} of {meta.get('frames')} pictures are all black (the "
                                'camera drew nothing; read its player.log for CRANE_DATASET_CAMERA)')
            for f in fs:
                frames += 1
                objs = f.get('objects') or []
                empty += not objs
                for o in objs:
                    counts[o['label']] = counts.get(o['label'], 0) + 1
                    b = o.get('box') or []
                    if len(b) != 4 or not (0 <= b[0] < b[2] <= f['width'] and 0 <= b[1] < b[3] <= f['height']):
                        problems.append(f"{raw}/{f['image']}: {o['id']} box {b} is outside the image")
                if previews and len(drawn) < previews and objs:
                    w, h = f['width'], f['height']
                    drawn.append((raw / f['image'], [(o['label'], [o['box'][0] / w, o['box'][1] / h, o['box'][2] / w,
                                                                   o['box'][3] / h]) for o in objs]))
        report = {'kind': 'raw', 'path': str(root), 'folders': len(raws), 'frames': frames, 'empty_frames': empty,
                  'black_frames': black, 'boxes': dict(sorted(counts.items()))}
        if not frames:
            problems.append('no frames yet')
    if previews:
        dest = Path(out).expanduser() if out else root / 'previews'
        report['previews'] = draw_previews(drawn, dest)
    return report, problems


def _from_yolo(v):
    x, y, w, h = map(float, v)
    return [x - w / 2, y - h / 2, x + w / 2, y + h / 2]


def _percentiles(values):
    if not values:
        return {}
    v = sorted(values)
    return {p: round(v[min(len(v) - 1, int(p / 100 * len(v)))] * 100, 2) for p in (5, 50, 95)}


def draw_previews(drawn, dest):
    """Each (image, [(label, normalised box)]) drawn with its boxes into DEST; returns the folder."""
    _, Image, _ = _imaging()
    from PIL import ImageDraw
    dest.mkdir(parents=True, exist_ok=True)
    for path, boxes in drawn:
        with Image.open(path) as img:
            img = img.convert('RGB')
            d = ImageDraw.Draw(img)
            W, H = img.size
            for label, (x0, y0, x1, y1) in boxes:
                colour = _colour(label)
                d.rectangle([x0 * W, y0 * H, x1 * W, y1 * H], outline=colour, width=2)
                d.text((x0 * W + 2, max(0, y0 * H - 11)), label, fill=colour)
            img.save(dest / (Path(path).stem + '.jpg'), quality=90)
    return str(dest)


def _colour(label):
    h = hashlib.sha256(label.encode()).digest()
    return (80 + h[0] % 176, 80 + h[1] % 176, 80 + h[2] % 176)


# ---- render (the T2 player) --------------------------------------------------------------------------------------

def dataset_flags(out, frames, size=None, fov=None, height=None, range_=None, sun=None, seed=None, empty=None):
    a = ['--crane-dataset', str(out), '--crane-dataset-frames', str(frames), '--crane-dataset-quit']
    for flag, value in (('--crane-dataset-size', size), ('--crane-dataset-fov', fov),
                        ('--crane-dataset-height', height), ('--crane-dataset-range', range_),
                        ('--crane-dataset-sun', sun), ('--crane-dataset-seed', seed),
                        ('--crane-dataset-empty', empty)):
        if value is not None:
            a += [flag, str(value)]
    return a


def complete(seed_dir, frames):
    try:
        meta = json.loads((Path(seed_dir) / 'dataset.json').read_text())
    except (OSError, ValueError):
        return False
    return meta.get('schema') == RAW_SCHEMA and meta.get('frames', 0) >= frames


def render_plan(args):
    """[(seed, seed_dir, argv)] for every seed still to render."""
    from crane import player, select
    from crane.sim import config
    cfg = player.load_domain(args.domain or 'boat')
    t2 = player.tier_cfg(cfg)
    exe = config.find_player(t2, args.player)
    if not config.has_flag(exe, '--crane-dataset-frames'):
        raise VisionError(f'{exe} was built before crane vision and cannot render datasets; build this checkout\'s '
                          'player (crane build player) or give --player PATH')
    display = args.display or 'headless'
    if display == 'headless' and not shutil.which('xvfb-run'):
        raise VisionError('headless rendering needs xvfb-run (install xvfb), or run from the desktop with '
                          '--display window')
    out = Path(args.out).expanduser() if args.out else DEFAULT_OUT / 'raw'
    plan = []
    for seed in select.parse_seeds(args.seeds):
        seed_dir = (out / f'seed-{seed:04d}').resolve()
        if not args.force and complete(seed_dir, args.frames):
            continue
        extra = dataset_flags(seed_dir, args.frames, args.size, args.fov, args.camera_height, args.range,
                              None if args.sun == 'auto' else args.sun, args.view_seed, args.empty)
        argv = player.resolve(cfg, seed=seed, profile=args.profile, out=seed_dir, extra=extra)
        from crane.sim.world import launch_cmd
        plan.append((seed, seed_dir, launch_cmd(t2, [], display, exe, argv)))
    return out, plan


def run_one(seed_dir, argv, timeout):
    """Run one player to completion in its own process group; (exit code, seconds). Kills the group on timeout."""
    seed_dir.mkdir(parents=True, exist_ok=True)
    for stale in ('frames.jsonl', 'dataset.json'):
        (seed_dir / stale).unlink(missing_ok=True)
    started = time.monotonic()
    with open(seed_dir / 'stdout.log', 'wb') as log:
        proc = subprocess.Popen(argv, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
        try:
            code = proc.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            os.killpg(proc.pid, signal.SIGTERM)
            try:
                proc.wait(timeout=15)
            except subprocess.TimeoutExpired:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.wait()
            code = 75
        except KeyboardInterrupt:
            os.killpg(proc.pid, signal.SIGTERM)
            raise
    return code, time.monotonic() - started


def _player_error(seed_dir):
    for name in ('player.log', 'stdout.log'):
        try:
            for line in Path(seed_dir, name).read_text(errors='replace').splitlines():
                if 'CRANE_DATASET_FAILED' in line or 'CRANE_COURSE_FAILED' in line:
                    return line.strip()[:300]
        except OSError:
            continue
    return None


# ---- handlers ----------------------------------------------------------------------------------------------------

def render_main(args):
    """crane vision render --seeds S --frames N [--out DIR] ..."""
    o = Output.of(args)
    try:
        out, plan = render_plan(args)
    except (VisionError, ValueError) as error:
        return o.usage('vision render', str(error))
    except Exception as error:                       # SimError, ConfigError: their messages name the fix
        return o.usage('vision render', str(error))
    if o.dry_run:
        for seed, seed_dir, argv in plan:
            o.say(f'seed {seed}: {" ".join(argv)}')
        o.doc({'schema': 'crane.vision.render/1', 'out': str(out), 'dry_run': True,
               'seeds': [{'seed': s, 'dir': str(d), 'argv': a} for s, d, a in plan]})
        return OK
    if not plan:
        o.say(f'nothing to render: every seed in {out} already has {args.frames} frames (--force renders again)')
        o.next(f'crane vision build {out} --out {DEFAULT_OUT / "yolo"}')
        o.doc({'schema': 'crane.vision.render/1', 'out': str(out), 'seeds': []})
        return OK
    timeout = args.timeout or 180 + 4 * args.frames
    rows, failed = [], 0
    o.line(f'rendering {len(plan)} course seed(s), {args.frames} frames each, into {out}')
    for seed, seed_dir, argv in plan:
        code, took = run_one(seed_dir, argv, timeout)
        frames = 0
        try:
            frames = json.loads((seed_dir / 'dataset.json').read_text()).get('frames', 0)
        except (OSError, ValueError):
            pass
        ok = code == 0 and frames > 0
        failed += not ok
        why = None if ok else ('timed out' if code == 75 else _player_error(seed_dir) or f'player exit {code}')
        rows.append({'seed': seed, 'dir': str(seed_dir), 'frames': frames, 'seconds': round(took, 1), 'ok': ok,
                     'error': why})
        o.line(f"  seed {seed}: {frames} frames in {took:.0f} s" + ('' if ok else f'  FAILED: {why} '
                                                                          f'(log {seed_dir / "player.log"})'))
    o.doc({'schema': 'crane.vision.render/1', 'out': str(out), 'seeds': rows})
    if failed == len(rows):
        return o.fail('vision render', 'no seed rendered', f'read {rows[0]["dir"]}/player.log')
    o.next(f'crane vision check {out} --previews 12', f'crane vision build {out} --out {DEFAULT_OUT / "yolo"}')
    return FAILED if failed else OK


def build_main(args):
    """crane vision build RAW... --out DIR [--classes FILE] [--val F] ..."""
    o = Output.of(args)
    out = Path(args.out).expanduser() if args.out else DEFAULT_OUT / 'yolo'
    if not 0 <= args.val < 1:
        return o.usage('vision build', f'--val wants a share from 0 to below 1, got {args.val}')
    try:
        manifest = build(args.sources, out, args.classes, args.val, args.salt, args.min_visible, args.min_pixels,
                         args.max_truncated, args.box, args.augment, args.copy, log=o.line)
    except (VisionError, OSError) as error:
        return o.usage('vision build', str(error))
    if o.doc(manifest):
        return OK
    f = manifest['frames']
    o.say(f"{manifest['out']}: {f['train']} train and {f['val']} val images, {len(manifest['names'])} classes, "
          f"split by {manifest['split_by'].replace('_', ' ')} ({len(manifest['course_seeds'])} course seeds)")
    rows = [['class', 'train', 'val']] + [[n, manifest['boxes']['train'][n], manifest['boxes']['val'][n]]
                                          for n in manifest['names']]
    o.table(rows)
    if manifest['dropped_labels']:
        o.line('dropped by --classes: ' + ', '.join(f'{k} ({v})' for k, v in sorted(manifest['dropped_labels'].items())))
    o.next(f'crane vision check {manifest["out"]} --previews 12',
           f'yolo detect train data={manifest["out"]}/data.yaml model=yolov8n.pt imgsz=640')
    return OK


def check_main(args):
    """crane vision check SRC [--previews N]"""
    o = Output.of(args)
    try:
        report, problems = check(args.source, args.previews, args.previews_out)
    except (VisionError, OSError, ValueError, KeyError) as error:
        return o.usage('vision check', str(error))
    report['problems'] = problems
    if o.doc(report):
        return FAILED if problems else OK
    if report['kind'] == 'dataset':
        rows = [['class'] + list(report['splits'])]
        for n in report['names']:
            rows.append([n] + [s['boxes'][n] for s in report['splits'].values()])
        rows.append(['(images)'] + [s['frames'] for s in report['splits'].values()])
        rows.append(['(no boxes)'] + [s['empty_frames'] for s in report['splits'].values()])
        o.say(f"{report['path']}: YOLO dataset, {len(report['names'])} classes")
    else:
        rows = [['label', 'boxes']] + [[k, v] for k, v in report['boxes'].items()]
        rows.append(['(frames)', report['frames']])
        rows.append(['(no boxes)', report['empty_frames']])
        o.say(f"{report['path']}: {report['folders']} rendered folder(s)")
    o.table(rows)
    if report.get('previews'):
        o.say(f"previews: {report['previews']}")
    for p in problems[:20]:
        o.say(f'problem: {p}')
    if len(problems) > 20:
        o.say(f'... and {len(problems) - 20} more')
    return FAILED if problems else OK
