"""crane vision: raw frames from the player to a YOLO dataset (labels, class maps, seed splits, filters), the checks,
and the render plan (the player argv per seed, resume, an old player refused)."""

import json
import struct
import zlib
from pathlib import Path
from types import SimpleNamespace

import pytest

from crane import cli, vision as V

W, H = 64, 48


def _png(path, w=W, h=H):
    """A small grey PNG with the stdlib alone."""
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data) & 0xFFFFFFFF)
    raw = b''.join(b'\x00' + bytes([120, 130, 140]) * w for _ in range(h))
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 2, 0, 0, 0)) +
                     chunk(b'IDAT', zlib.compress(raw)) + chunk(b'IEND', b''))


def _obj(label, box, visible=1.0, truncated=0.0, oid=None):
    return {'id': oid or f'x.{label}', 'label': label, 'kind': f'roboboat/{label}', 'task': 'entry_gates',
            'box': box, 'box_full': [box[0] - 2, box[1] - 2, box[2] + 2, box[3] + 2], 'visible': visible,
            'truncated': truncated, 'distance_m': 5.0, 'source': 'rays'}


def _raw(root, seed, frames):
    """A raw folder as CourseDataset writes it: dataset.json, frames.jsonl and the images."""
    root.mkdir(parents=True, exist_ok=True)
    lines = []
    for i, objects in enumerate(frames):
        image = f'images/{i:05d}.png'
        _png(root / image)
        lines.append(json.dumps({'frame': i, 'image': image, 'width': W, 'height': H, 'objects': objects}))
    (root / 'frames.jsonl').write_text('\n'.join(lines) + '\n')
    (root / 'dataset.json').write_text(json.dumps({'schema': V.RAW_SCHEMA, 'course': {'name': 'c', 'seed': seed},
                                                   'frames': len(frames), 'frames_asked': len(frames)}))
    return root


def _yolo(path):
    return [line.split() for line in Path(path).read_text().splitlines()]


def test_build_writes_yolo_labels_normalised_and_splits_whole_course_seeds(tmp_path):
    for seed in range(5):
        _raw(tmp_path / 'raw' / f'seed-{seed:04d}', seed,
             [[_obj('red_buoy', [8, 12, 24, 36]), _obj('green_buoy', [40, 4, 60, 20])], []])
    m = V.build([tmp_path / 'raw'], tmp_path / 'yolo', val=0.4)
    assert m['names'] == ['green_buoy', 'red_buoy']
    assert m['split_by'] == 'course_seed' and m['frames'] == {'train': 6, 'val': 4}
    assert m['empty_frames'] == {'train': 3, 'val': 2}
    labels = sorted((tmp_path / 'yolo' / 'labels' / 'train').glob('*.txt'))
    rows = [r for p in labels for r in _yolo(p)]
    assert ['1', '0.250000', '0.500000', '0.250000', '0.500000'] in rows       # red_buoy: 8..24 x 12..36 of 64x48
    # a course seed is in one split only
    seeds = {s: {p.name.split('-')[0] for p in (tmp_path / 'yolo' / 'labels' / s).glob('*.txt')} for s in ('train', 'val')}
    assert seeds['train'] and seeds['val'] and not seeds['train'] & seeds['val']
    data = (tmp_path / 'yolo' / 'data.yaml').read_text()
    assert 'train: images/train' in data and '0: "green_buoy"' in data and 'nc: 2' in data
    assert len(list((tmp_path / 'yolo' / 'images' / 'val').glob('*.png'))) == 4


def test_build_filters_small_hidden_and_cut_off_boxes_and_can_use_the_full_box(tmp_path):
    _raw(tmp_path / 'a', 1, [[_obj('red_buoy', [0, 0, 4, 30]),                      # 4 px wide: too small
                              _obj('red_buoy', [10, 10, 30, 30], visible=0.1),      # mostly hidden
                              _obj('red_buoy', [30, 10, 50, 30], truncated=0.8),
                              _obj('green_buoy', [10, 10, 30, 30])]])
    _raw(tmp_path / 'b', 2, [[_obj('red_buoy', [10, 10, 30, 30])]])
    m = V.build([tmp_path / 'a', tmp_path / 'b'], tmp_path / 'y', val=0.5, max_truncated=0.5)
    assert sum(m['boxes'][s]['red_buoy'] for s in ('train', 'val')) == 1
    m = V.build([tmp_path / 'a', tmp_path / 'b'], tmp_path / 'y', val=0.5, box='full', min_pixels=1, min_visible=0)
    assert sum(m['boxes'][s]['red_buoy'] for s in ('train', 'val')) == 4
    rows = [r for s in ('train', 'val') for p in (tmp_path / 'y' / 'labels' / s).glob('*.txt') for r in _yolo(p)]
    assert ['0', '0.312500', '0.416667', '0.375000', '0.500000'] in rows             # green, full box 8..32 x 8..32


def test_classes_list_map_and_data_yaml_rename_merge_and_drop_labels(tmp_path):
    _raw(tmp_path / 'r', 1, [[_obj('red_buoy', [8, 8, 20, 20]), _obj('red_pole_buoy', [30, 8, 40, 40]),
                              _obj('black_buoy', [44, 8, 60, 20])]])
    as_map = tmp_path / 'map.json'
    as_map.write_text(json.dumps({'red_buoy': 'red', 'red_pole_buoy': 'red', 'black_buoy': None}))
    m = V.build([tmp_path / 'r'], tmp_path / 'y', classes=as_map, val=0)
    assert m['names'] == ['red'] and m['boxes']['train']['red'] == 2 and m['dropped_labels'] == {'black_buoy': 1}
    data = tmp_path / 'model.yaml'
    data.write_text('names:\n  0: black_buoy\n  1: red_buoy\n')
    m = V.build([tmp_path / 'r'], tmp_path / 'y', classes=data, val=0)
    assert m['names'] == ['black_buoy', 'red_buoy'] and m['dropped_labels'] == {'red_pole_buoy': 1}
    rows = _yolo(next((tmp_path / 'y' / 'labels' / 'train').glob('*.txt')))
    assert sorted(r[0] for r in rows) == ['0', '1']


def test_one_course_seed_splits_by_frame_and_says_so(tmp_path):
    _raw(tmp_path / 'r', 3, [[_obj('red_buoy', [8, 8, 20, 20])]] * 10)
    said = []
    m = V.build([tmp_path / 'r'], tmp_path / 'y', val=0.2, log=said.append)
    assert m['split_by'] == 'frame' and m['frames'] == {'train': 8, 'val': 2}
    assert any('one course seed' in s for s in said)


def test_val_seeds_do_not_depend_on_render_order_and_never_take_every_seed():
    assert V.val_units([1, 2, 3, 4, 5], 0.2, 's') == V.val_units([5, 4, 3, 2, 1], 0.2, 's')
    assert len(V.val_units([1, 2], 0.9, 's')) == 1 and V.val_units([1], 0.5, 's') == set()
    assert len(V.val_units(range(20), 0.2, 's')) == 4


def test_build_refuses_a_folder_it_did_not_make_and_replaces_its_own(tmp_path):
    _raw(tmp_path / 'r', 1, [[_obj('red_buoy', [8, 8, 20, 20])]])
    (tmp_path / 'mine').mkdir()
    (tmp_path / 'mine' / 'notes.txt').write_text('keep me')
    with pytest.raises(V.VisionError, match='not empty'):
        V.build([tmp_path / 'r'], tmp_path / 'mine')
    assert (tmp_path / 'mine' / 'notes.txt').read_text() == 'keep me'
    V.build([tmp_path / 'r'], tmp_path / 'y', val=0)
    (tmp_path / 'y' / 'stale.txt').write_text('old')
    V.build([tmp_path / 'r'], tmp_path / 'y', val=0)
    assert not (tmp_path / 'y' / 'stale.txt').exists()


def test_a_frame_cut_off_mid_write_or_without_its_image_is_skipped(tmp_path):
    r = _raw(tmp_path / 'r', 1, [[_obj('red_buoy', [8, 8, 20, 20])]] * 2)
    (r / 'images' / '00001.png').unlink()
    with open(r / 'frames.jsonl', 'a') as f:
        f.write('{"frame": 2, "image": "images/000')
    _, frames = V.read_frames(r)
    assert [f['frame'] for f in frames] == [0]


def test_check_counts_and_reports_problems(tmp_path):
    for seed in (1, 2):
        _raw(tmp_path / 'raw' / str(seed), seed, [[_obj('red_buoy', [8, 8, 20, 20])]])
    report, problems = V.check(tmp_path / 'raw')
    assert report['kind'] == 'raw' and report['boxes'] == {'red_buoy': 2} and not problems
    V.build([tmp_path / 'raw'], tmp_path / 'y', val=0.5)
    report, problems = V.check(tmp_path / 'y')
    assert report['kind'] == 'dataset' and not problems
    bad = next((tmp_path / 'y' / 'labels' / 'train').glob('*.txt'))
    bad.write_text('7 0.5 0.5 0.1 0.1\n0 1.5 0.5 0.1 0.1\n')
    _, problems = V.check(tmp_path / 'y')
    assert any('class 7' in p for p in problems) and any('outside' in p for p in problems)


def test_check_reports_black_pictures(tmp_path):
    r = _raw(tmp_path / 'r', 1, [[_obj('red_buoy', [8, 8, 20, 20])]])
    meta = json.loads((r / 'dataset.json').read_text())
    (r / 'dataset.json').write_text(json.dumps({**meta, 'black_frames': 1}))
    report, problems = V.check(r)
    assert report['black_frames'] == 1 and any('all black' in p for p in problems)


def test_cli_build_and_check_json(tmp_path, capsys):
    for seed in (1, 2):
        _raw(tmp_path / 'raw' / str(seed), seed, [[_obj('red_buoy', [8, 8, 20, 20])]])
    assert cli.main(['vision', 'build', str(tmp_path / 'raw'), '--out', str(tmp_path / 'y'), '--json']) == 0
    doc = json.loads(capsys.readouterr().out)
    assert doc['schema'] == V.BUILT_SCHEMA and doc['frames'] == {'train': 1, 'val': 1}
    assert cli.main(['vision', 'check', str(tmp_path / 'y'), '--json']) == 0
    assert json.loads(capsys.readouterr().out)['problems'] == []
    assert cli.main(['vision', 'build', str(tmp_path / 'nothing'), '--out', str(tmp_path / 'z')]) == 2


def _player(tmp_path, with_dataset=True):
    exe = tmp_path / 'player' / 'CRANE.x86_64'
    managed = tmp_path / 'player' / 'CRANE_Data' / 'Managed'
    managed.mkdir(parents=True)
    exe.write_text('#!/bin/sh\n')
    exe.chmod(0o755)
    flags = '--crane-roboboat-contract ' + ('--crane-dataset-frames' if with_dataset else '')   # what find_player and render look for
    (managed / 'Crane.Course.dll').write_bytes(flags.encode('utf-16-le'))
    return exe


def _render_args(tmp_path, exe, **kw):
    a = dict(domain='boat', player=str(exe), display='window', out=str(tmp_path / 'raw'), seeds='0:3', frames=10,
             force=False, size='640x480', fov=None, camera_height=None, range=None, sun='auto', view_seed=None,
             empty=None, profile='interactive-high')
    a.update(kw)
    return SimpleNamespace(**a)


def test_render_plan_passes_the_course_seed_and_dataset_flags_and_resumes(tmp_path):
    exe = _player(tmp_path)
    out, plan = V.render_plan(_render_args(tmp_path, exe))
    assert [s for s, _, _ in plan] == [0, 1, 2]
    seed, seed_dir, argv = plan[1]
    assert argv[argv.index(str(exe)) - 1:argv.index(str(exe))] == ['SDL_VIDEODRIVER=x11']
    assert argv[argv.index('--crane-course-seed') + 1] == '1'
    assert argv[argv.index('--crane-dataset') + 1] == str(seed_dir) and seed_dir.name == 'seed-0001'
    assert argv[argv.index('--crane-dataset-size') + 1] == '640x480' and '--crane-dataset-quit' in argv
    assert '--crane-dataset-sun' not in argv and argv[argv.index('--crane-profile') + 1] == 'interactive-high'
    _raw(seed_dir, 1, [[]] * 10)                                  # seed 1 already complete
    _, plan = V.render_plan(_render_args(tmp_path, exe))
    assert [s for s, _, _ in plan] == [0, 2]
    _, plan = V.render_plan(_render_args(tmp_path, exe, force=True))
    assert [s for s, _, _ in plan] == [0, 1, 2]


def test_render_refuses_a_player_built_before_crane_vision(tmp_path):
    with pytest.raises(V.VisionError, match='built before crane vision'):
        V.render_plan(_render_args(tmp_path, _player(tmp_path, with_dataset=False)))


def test_camera_look_keeps_the_size_and_changes_the_pixels(tmp_path):
    pytest.importorskip('numpy')
    Image = pytest.importorskip('PIL.Image')
    import random
    img = Image.new('RGB', (W, H), (120, 130, 140))
    out, quality = V.camera_look(img, random.Random(1))
    assert out.size == (W, H) and 35 <= quality <= 92 and out.tobytes() != img.tobytes()
