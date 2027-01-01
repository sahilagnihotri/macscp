"""Builds and tests your own changed files on top of the last commit, in a copy, so that the half finished work of somebody else in the same folder cannot break your build.

Usage: python scripts/test-own.py LABEL PATH... [-- arguments for the test programs]
  LABEL  names the copy, artifacts/own/LABEL. Kept, so the next run builds faster.
  PATH   changed, new or deleted files or folders, relative to platform/windows.
Example: python scripts/test-own.py queue src/MacSCP.Core/Transfers tests/MacSCP.Core.Tests/QueueTests.cs -- --filter-class "*QueueTests"
Options before LABEL: --release, --core or --app for one of the two test programs.
Needs the test container (scripts/test.ps1 starts it). At most three of these run at once, others wait. The real sources are only read.
The copy is complete, so its own scripts/falsify.py checks your new tests: python artifacts/own/LABEL/platform/windows/scripts/falsify.py "name of a defect"
Exit code 0 when everything passed, 8 when no test matched.
"""
import io, msvcrt, os, subprocess, sys, tarfile, time
here = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
repo = os.path.dirname(os.path.dirname(here))
own = os.path.join(here, 'artifacts', 'own')
args, tests = sys.argv[1:], []
if '--' in args: args, tests = args[:args.index('--')], args[args.index('--') + 1:]
flags, args = {a for a in args if a.startswith('--')}, [a.replace('\\', '/').strip('/') for a in args if not a.startswith('--')]
if len(args) < 2 or flags - {'--release', '--core', '--app'}: sys.exit(__doc__)
label, paths = args[0], args[1:]
if not label.replace('-', '').isalnum() or any('..' in p.split('/') or os.path.isabs(p) for p in paths): sys.exit(__doc__)
os.makedirs(own, exist_ok=True)

def lock(names):
    while True:
        for name in names:
            f = open(os.path.join(own, name + '.lock'), 'w')
            try: msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1); return f
            except OSError: f.close()
        time.sleep(2)

mine = lock([label])
copy = os.path.join(own, label)
want = {}   # path in the copy: contents
tree = subprocess.run(['git', '-C', repo, 'archive', 'HEAD', 'platform/windows', 'shared'], check=True, capture_output=True).stdout
with tarfile.open(fileobj=io.BytesIO(tree)) as t:
    for m in t.getmembers():
        if m.isfile(): want[m.name] = t.extractfile(m).read()
for p in paths:
    full, name = os.path.join(here, p), 'platform/windows/' + p
    for k in [k for k in want if k == name or k.startswith(name + '/')]: del want[k]
    files = [full] if os.path.isfile(full) else [os.path.join(d, f) for d, _, fs in os.walk(full) for f in fs]
    for f in files:
        k = os.path.relpath(f, repo).replace('\\', '/')
        if not {'obj', 'bin', 'artifacts'} & set(k.split('/')): want[k] = open(f, 'rb').read()
keys = os.path.join(repo, 'shared', 'test-server', '.keys')
for d, _, fs in os.walk(keys):
    for f in fs: want[os.path.relpath(os.path.join(d, f), repo).replace('\\', '/')] = open(os.path.join(d, f), 'rb').read()
for d, ds, fs in os.walk(copy):
    ds[:] = [x for x in ds if x not in ('obj', 'bin', 'artifacts')]
    for f in fs:
        if os.path.relpath(os.path.join(d, f), copy).replace('\\', '/') not in want: os.remove(os.path.join(d, f))
for k, data in want.items():   # Only what differs, so that the build stays incremental.
    to = os.path.join(copy, k)
    if os.path.exists(to) and open(to, 'rb').read() == data: continue
    os.makedirs(os.path.dirname(to), exist_ok=True)
    with open(to, 'wb') as f: f.write(data)

slot = lock(["slot1", "slot2", "slot3"])
root = os.path.join(copy, 'platform', 'windows')
kind = 'Release' if '--release' in flags else 'Debug'
built = subprocess.run(['dotnet', 'build', os.path.join(root, 'MacSCP.slnx'), '-c', kind, '-v', 'quiet', '-nologo']).returncode
if built: sys.exit(built)
one = {'--core', '--app'} & flags
running = []
for name, sub in (('Core', ''), ('App', 'win-x64')):   # Side by side, like scripts/test.ps1.
    if one and '--' + name.lower() not in flags: continue
    exe = os.path.join(root, 'tests', f'MacSCP.{name}.Tests', 'bin', kind, 'net11.0-windows', sub, f'MacSCP.{name}.Tests.exe')
    running.append(subprocess.Popen([exe, '--timeout', '25m', '--fail-skips', 'on', '--progress', 'off', '--parallel', 'all', *tests], stdout=subprocess.PIPE, stderr=subprocess.STDOUT))
codes = []
sys.stdout.reconfigure(errors='replace')   # A test may write what the console cannot show.
for r in running:
    sys.stdout.write(r.communicate()[0].decode('utf-8', 'replace')); codes.append(r.returncode)
bad = [c for c in codes if c not in (0, 8)]
sys.exit(bad[0] if bad else 8 if all(c == 8 for c in codes) else 0)
