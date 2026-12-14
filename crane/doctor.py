"""crane doctor: what is installed and what works on this machine, then the next commands. Never changes anything."""

import importlib.util
import json
import os
import platform
import shutil
import subprocess
import sys
from pathlib import Path

from crane import paths

EXTRAS = {'fast': ['numba'], 'gpu': ['jax'], 'view': ['PySide6', 'pyqtgraph'], 'field': ['mcap', 'mcap_ros2'],
          'setup': ['rich', 'questionary']}


def required_flag():
    """config/sim.yaml's required_flag (read without a YAML parser, as sim_up does)."""
    try:
        for line in (paths.CONFIG / 'sim.yaml').read_text().splitlines():
            if line.startswith('required_flag:'):
                return line.split(':', 1)[1].split('#')[0].strip()
    except OSError:
        pass
    return '--crane-roboboat-contract'


def has_flags(player, flag=None):
    """sim_up's has_flags: a managed assembly beside the player holds the flag (UTF-16LE, as .NET stores it)."""
    needle = (flag or required_flag()).encode('utf-16-le')
    for dll in Path(player).parent.glob('*_Data/Managed/*.dll'):
        try:
            if needle in dll.read_bytes():
                return True
        except OSError:
            continue
    return False


def _found(module):
    try:
        return importlib.util.find_spec(module) is not None
    except (ImportError, ValueError):
        return False


def build_label(player):
    """'build COMMIT12' from the crane-build-manifest.json beside the player, else 'unknown build'."""
    try:
        commit = json.loads((Path(player).parent / 'crane-build-manifest.json').read_text()).get('sourceCommit')
    except (OSError, ValueError):
        commit = None
    return f'build {str(commit)[:12]}' if commit else 'unknown build'


def checks():
    """[(name, state, detail)], state in ok | off | warn | missing | FAIL. Only FAIL breaks the core."""
    rows = []
    py = sys.version_info
    rows.append(('python', 'ok' if py >= (3, 10) else 'FAIL',
                 f'{platform.python_version()} at {sys.executable}' + ('' if py >= (3, 10) else ' (needs >= 3.10)')))
    for mod in ('numpy', 'yaml'):
        rows.append((mod, 'ok' if _found(mod) else 'FAIL', 'core' if _found(mod) else 'core: ./install.sh'))
    for extra, mods in EXTRAS.items():
        have = [m for m in mods if _found(m)]
        state = 'ok' if len(have) == len(mods) else 'off'
        rows.append((f'[{extra}]', state, ', '.join(mods) if state == 'ok' else
                     f'optional, add with ./install.sh --components core,{extra}'))
    rows.append(('crane on PATH', *_on_path()))
    players = [p for p in paths.player_candidates() if p.is_file() and os.access(p, os.X_OK)]
    flagged = [p for p in players if has_flags(p)]
    if flagged:
        rows.append(('player', 'ok', f'{flagged[0]} (has {required_flag()}; {build_label(flagged[0])})'))
    elif players:
        rows.append(('player', 'warn', f'{players[0]} lacks {required_flag()}: crane build player'))
    else:
        rows.append(('player', 'missing', 'no T2 player: crane build player, or set CRANE_PLAYER'))
    from crane.sim.config import shared_host
    if shared_host():
        rows.append(('heavy', 'ok' if os.access(paths.HEAVY, os.X_OK) else 'FAIL', str(paths.HEAVY)))
    else:
        rows.append(('heavy', 'off', 'a personal machine: the player starts at once (HEAVY=on queues it)'))
    rows.append(('stacks', *_stacks()))
    rows.append(('docker', 'ok' if shutil.which('docker') else 'missing', 'the ROS side of crane sim'))
    rows.append(('bridge image', *_bridge_image()))
    rows.append(('xvfb-run', 'ok' if shutil.which('xvfb-run') else 'off',
                 'headless T2 sims' if shutil.which('xvfb-run') else
                 'no headless T2 here: install xvfb (e.g. sudo pacman -S xorg-server-xvfb, sudo apt install xvfb), '
                 'or crane sim use SIM --display window'))
    rows.append(('sim', *_machine_sim()))
    rows.append(('gpu', *_gpu()))
    rows.append(('quality', *_quality()))
    rows.append(('runner', *_runner()))
    rows.append(('memory', *_memory()))
    rows.append(('install', *_install()))
    from crane import install
    for tool, comp, optional, why, hint in install.missing():
        if tool not in {r[0] for r in rows}:
            rows.append((tool, 'off' if optional else 'missing', f'{why} ({comp}): {hint}' if hint else why))
    return rows


def _runner():
    """(state, detail) of the runner crane jobs uses (crane/jobs/runner.py)."""
    from crane.jobs import runner
    try:
        r = runner.load()
    except runner.RunnerError as error:
        return 'missing', f'{error}; fix: {error.fix}' if error.fix else str(error)
    where = runner.config_path()
    return 'ok', f'{r.name} ({where})' if where.is_file() else f'{r.name}: jobs run here (no {where})'


def _stacks():
    """The team stacks on the stack path (crane/sim/stacks.py), or off: crane sim runs its own bridge stack."""
    from crane.sim import stacks
    try:
        own = paths.CONFIG / 'stacks'
        found = {n: p for n, p in stacks.files().items() if p.parent != own}
    except stacks.StackError as error:
        return 'warn', str(error)
    if found:
        return 'ok', ', '.join(f'{n} ({p})' for n, p in found.items())
    return 'off', 'optional: no team stack on the stack path (CRANE_STACKS, stacks: in crane.yaml); crane sim runs its bridge'


def _on_path():
    """A standalone `crane` (install.sh's ~/.local/bin/crane link) on PATH; a host tool can run bin/crane."""
    found = shutil.which('crane')
    if found:
        return 'ok', found
    link = paths.HOME / '.local' / 'bin' / 'crane'
    if link.exists():
        return 'warn', f'{link} exists but its dir is not on PATH: export PATH="$HOME/.local/bin:$PATH" in ~/.bashrc'
    return 'warn', f'no standalone crane (bin/crane still runs): cd {paths.ROOT} && ./install.sh --yes --no-clone'


def _bridge_image():
    from crane import miniyaml
    try:
        spec = (miniyaml.safe_load((paths.CONFIG / 'stacks' / 'bridge.yaml').read_text())['T2']['ros']['image'])
    except (OSError, KeyError, TypeError, ValueError):
        return 'off', 'no config/stacks/bridge.yaml'
    img = os.environ.get(spec.get('env') or '') or spec.get('default')
    if not shutil.which('docker'):
        return 'off', f'{img}: needs docker'
    try:
        found = subprocess.run(['docker', 'image', 'inspect', img], capture_output=True, timeout=20).returncode == 0
    except (OSError, subprocess.TimeoutExpired):
        found = False
    return ('ok', f'{img} (crane sim --stack bridge)') if found else \
        ('off', f'{img} not built: docker build -t {img} {paths.ROOT / (spec.get("build") or "docker/bridge")}')


def _machine_sim():
    from crane.sim import recipe
    try:
        name = recipe.default_name()
        r = recipe.resolve(name)
    except (recipe.RecipeError, OSError) as error:
        return 'warn', f'{recipe.machine_path()}: {error}'
    v = r.values
    what = f"{v['domain']} {v.get('fidelity') or v['tier']}" + (f", display {v['display']}" if v.get('display') else '')
    return ('ok', f'{name} ({what}; crane sim up starts it)') if name else \
        ('off', f'no default sim ({what}); pick one: crane sim list, crane sim use SIM')


def _gpu():
    smi = shutil.which('nvidia-smi')
    if not smi:
        return 'missing', 'no nvidia-smi: T0/T1 run on CPU'
    try:
        out = subprocess.run([smi, '--query-gpu=name,driver_version,memory.total', '--format=csv,noheader'],
                             capture_output=True, text=True, timeout=10)
    except (OSError, subprocess.TimeoutExpired) as error:
        return 'warn', f'nvidia-smi failed: {error}'
    first = out.stdout.strip().splitlines()[:1]
    return ('ok', first[0]) if out.returncode == 0 and first else ('warn', 'nvidia-smi found no GPU')


# ---- the render quality this device starts on (mirrors Assets/Scripts/Performance/CraneTierPolicy.cs) -----------

QUALITIES = ('full', 'balanced', 'minimal')
SOFTWARE = ('llvmpipe', 'softpipe', 'lavapipe', 'swiftshader', 'software')
AMD_APU = ('radeon graphics', 'radeon(tm) graphics', 'vega 3', 'vega 6', 'vega 7', 'vega 8', 'vega 10', 'vega 11',
           'renoir', 'cezanne', 'rembrandt', 'phoenix', 'barcelo', 'lucienne', 'picasso', 'raven', 'vangogh',
           'van gogh', 'mendocino', 'hawk point', 'strix', '780m', '760m', '740m', '680m', '660m', '610m')


def integrated_or_software(name):
    """CraneTierPolicy.IsIntegratedOrSoftware on a device name (vendor folded in)."""
    d = (name or '').lower()
    if any(s in d for s in SOFTWARE):
        return True
    if 'intel' in d:
        return 'arc' not in d
    if 'amd' in d or 'radeon' in d or 'advanced micro' in d:
        return any(a in d for a in AMD_APU)
    return False


def start_quality(name, vram_mb=0):
    """CraneTierPolicy.StartTier: the quality a device with no cached result starts on."""
    if integrated_or_software(name) or 0 < vram_mb < 3500:
        return QUALITIES[-1]
    return QUALITIES[1] if 0 < vram_mb < 7000 else QUALITIES[0]


def _player_data():
    """Where the player keeps its saved quality (Unity's persistentDataPath for DefaultCompany/ASV)."""
    if os.name == 'nt':
        return Path(os.environ.get('USERPROFILE') or paths.HOME) / 'AppData' / 'LocalLow' / 'DefaultCompany' / 'ASV'
    return Path(os.environ.get('XDG_CONFIG_HOME') or paths.HOME / '.config') / 'unity3d' / 'DefaultCompany' / 'ASV'


def graphics_devices():
    """[(name, kind)] from vulkaninfo --summary (kind: discrete, integrated, cpu, virtual), else lspci's display
    controllers (kind unknown), else []."""
    found = []
    try:
        # Mesa and NVIDIA cache shaders under ~/.cache when a Vulkan instance starts: a check leaves nothing behind
        env = {**os.environ, 'MESA_SHADER_CACHE_DISABLE': 'true', '__GL_SHADER_DISK_CACHE': '0'}
        out = subprocess.run(['vulkaninfo', '--summary'], capture_output=True, text=True, timeout=15, env=env).stdout
        kind = None
        for line in out.splitlines():
            if 'deviceType' in line:
                kind = line.split('=')[-1].strip().replace('PHYSICAL_DEVICE_TYPE_', '').replace('_GPU', '').lower()
            elif 'deviceName' in line and kind:
                found.append((line.split('=', 1)[-1].strip(), kind))
                kind = None
    except (OSError, subprocess.TimeoutExpired):
        pass
    if found:
        return found
    try:
        out = subprocess.run(['lspci'], capture_output=True, text=True, timeout=10).stdout
    except (OSError, subprocess.TimeoutExpired):
        return []
    return [(line.split(': ', 1)[-1], '') for line in out.splitlines()
            if any(k in line for k in ('VGA compatible', '3D controller', 'Display controller'))]


def _vram_mb():
    smi = shutil.which('nvidia-smi')
    if not smi:
        return 0
    try:
        out = subprocess.run([smi, '--query-gpu=memory.total', '--format=csv,noheader,nounits'],
                             capture_output=True, text=True, timeout=10).stdout.split()
        return int(float(out[0])) if out else 0
    except (OSError, ValueError, subprocess.TimeoutExpired):
        return 0


def _quality():
    """The render quality the player starts on here: its saved choice (manual, or auto measured on this
    device), else what auto picks from the GPU; with the GPU it judged by. Render only, never physics."""
    devices = [d for d in graphics_devices() if d[1] != 'cpu'] or graphics_devices()
    if not devices:
        return 'warn', 'no GPU found (vulkaninfo, lspci): the T2 player needs Vulkan; crane sim up --tier T1 needs none'
    name, kind = next((d for d in devices if d[1] == 'discrete'), devices[0])
    gpu = f"{name}{f' ({kind})' if kind else ''}"
    try:
        saved = json.loads((_player_data() / 'crane-sim-profile.json').read_text())
    except (OSError, ValueError):
        saved = {}
    if saved.get('profile') in QUALITIES:
        how = 'chosen' if saved.get('source') == 'manual' else 'measured here'
        return 'ok', f"{saved['profile']} ({how}) on {gpu}"
    if kind == 'cpu' or integrated_or_software(name):
        return 'ok', f"{start_quality(name)} (auto; an integrated or software GPU) on {gpu}"
    return 'ok', f"{start_quality(name, _vram_mb())} (auto, from the GPU; measured on first use) on {gpu}"


MEMORY_WARN_GB = 12     # the player, the ROS side (and Docker Desktop's VM) and an integrated GPU share it


def total_memory():
    """This machine's RAM in bytes, else None."""
    try:
        if os.name == 'nt':
            import ctypes

            class Status(ctypes.Structure):
                _fields_ = [('dwLength', ctypes.c_ulong), ('dwMemoryLoad', ctypes.c_ulong)] + \
                    [(n, ctypes.c_ulonglong) for n in ('total', 'avail', 'tpage', 'apage', 'tvirt', 'avirt', 'x')]
            st = Status(dwLength=ctypes.sizeof(Status))
            return st.total if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(st)) else None
        for line in Path('/proc/meminfo').read_text().splitlines():
            if line.startswith('MemTotal:'):
                return int(line.split()[1]) * 1024
    except (OSError, ValueError, AttributeError):
        pass
    try:
        return os.sysconf('SC_PAGE_SIZE') * os.sysconf('SC_PHYS_PAGES')
    except (OSError, ValueError, AttributeError):
        return None


def _memory():
    total = total_memory()
    if not total:
        return 'warn', 'unknown'
    gb = total / 2 ** 30
    if gb < MEMORY_WARN_GB - 0.5:
        return 'warn', (f'{gb:.0f} GB: the T2 sim may swap and run slower than real time (the player, the ROS side '
                        f'and an integrated GPU share it); crane sim up --tier T1 needs far less')
    return 'ok', f'{gb:.0f} GB'


def _install():
    from crane import install
    rec = install.read()
    if not rec:
        kind = 'dev checkout' if paths.IS_CHECKOUT else 'release'
        return 'off', f'no install record ({kind} here; install.sh writes {install.record_path()})'
    return 'ok', f"{rec['kind']} {rec.get('version')}" + (f" ({str(rec['commit'])[:12]})" if rec.get('commit') else '') \
        + f", {','.join(rec.get('components') or [])}"


def next_commands(rows):
    """The next commands for this machine's state."""
    state = dict((r[0], r[1]) for r in rows)
    domains = sorted(p.stem for p in paths.DOMAINS.glob('*.yaml'))
    source = f'--domain {"toy" if "toy" in domains else domains[0]}' if domains else '--config DOMAIN.yaml'
    out = [f'crane run {source} --seeds 0:3']
    if state.get('player') == 'ok' and state.get('docker') == 'ok':
        out.append('crane sim up' if state.get('sim') == 'ok' else 'crane sim list ; crane sim use SIM ; crane sim up')
    elif state.get('player') != 'ok':
        out.append(f'crane build player   (a Unity editor), or set CRANE_PLAYER to a player that has {required_flag()}')
    if 'boat' in domains:
        out.append('crane run --domain boat --tier T1 --seeds 0:2')
    out.append('crane board ~/.cache/crane/runs     the web replay board')
    return out


def main(args=None):
    from crane.output import Output, table
    out = Output.of(args) if args is not None else Output()
    rows = checks()
    ok = not any(r[1] == 'FAIL' for r in rows)
    nxt = next_commands(rows)
    if out.doc({'schema': 'crane.doctor/1', 'ok': ok,
                'checks': [{'name': n, 'state': s, 'detail': d} for n, s, d in rows], 'next': nxt}):
        return 0 if ok else 1
    out.line('crane doctor')
    for line in table([r for r in rows if not out.quiet or r[1] == 'FAIL']):
        out.say(line)
    out.next(*nxt)
    return 0 if ok else 1
