#!/usr/bin/env python3
"""Checks that the archives in Vendor/archives are what the authors of libssh2 and OpenSSL published.

Usage: scripts/deps/check-origin.py [--downloads FOLDER] [--falsify]
  --downloads FOLDER  keep the downloads there, and use what is there already
  --falsify           also change copies of the archives in several ways and check that each one is refused

Downloads both releases, their signatures and the keys of the authors. Then it checks
  1. the checksums, and that they are the ones the authors sign and publish
  2. libssh2: the archive is the published one, and so are the headers that build-deps.sh copied
  3. OpenSSL: every file of the release is in the archive with the same content. Only what lies in
     test/, fuzz/, demos/ and doc/ is left out, and of that every build.info is there, because Configure reads them
Only reads the archives, unpacks nothing and runs nothing from them. Changes nothing in Vendor.
Needs curl and gpg (macOS: brew install gnupg. Windows: part of Git). Written for every system, run on Windows so far. Exit code 0 only when all is right.
"""
import hashlib, io, os, shutil, subprocess, sys, tarfile, tempfile

root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SSH2, SSL = 'libssh2-1.11.1.tar.gz', 'openssl-3.5.10.tar.gz'
TRIMMED, LEFT_OUT = 'openssl-3.5.10-trimmed.tar.gz', ('test', 'fuzz', 'demos', 'doc')
SUMS = {SSH2: 'd9ec76cbe34db98eec3539fe2c899d26b0c837cb3eb466a56b0f109cabf658f7',
        SSL: '809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03'}
# Compared by hand on 2026-12-31. A key that was replaced on one site alone does not pass.
# libssh2, Daniel Stenberg: daniel.haxx.se/address.html and curl.se/docs/verify.html
# OpenSSL: openssl-library.org/source and doc/fingerprints.txt in the source of OpenSSL
KEYS = {SSH2: '27EDEAF22F3ABCEB50DB9A125CC908FDB71E12C2', SSL: 'B146647E45A7B33947AB226B2A2C87D161692D40'}
# tar on a Mac adds a file ._NAME for the attributes of NAME. All in this archive are the same 163 bytes, with only
# com.apple.provenance, a mark that macOS gives to files a program made. Anything else in such a file is refused.
MAC_RECORD = 'b0532bc9d5470d920e2ea44303ae764011b58bc202f3c0ae58fb28dd142a8dbd'
RELEASE = 'https://github.com/openssl/openssl/releases/download/openssl-3.5.10/'
URLS = {SSH2: 'https://libssh2.org/download/' + SSH2, SSH2 + '.asc': f'https://libssh2.org/download/{SSH2}.asc',
        SSL: RELEASE + SSL, SSL + '.asc': RELEASE + SSL + '.asc', SSL + '.sha256': RELEASE + SSL + '.sha256',
        SSH2 + '.key': 'https://daniel.haxx.se/mykey.asc', SSL + '.key': 'https://openssl-library.org/source/pubkeys.asc'}

class Wrong(Exception): pass
def need(right, what):
    if not right: raise Wrong(what)
def read(*path):
    with open(os.path.join(*path), 'rb') as f: return f.read()
def sha(data): return hashlib.sha256(data).hexdigest()

def check_signature(folder, name):
    git = os.path.join(os.environ.get('ProgramFiles', ''), 'Git', 'usr', 'bin', 'gpg.exe')
    gpg = shutil.which('gpg') or (git if os.path.exists(git) else None)
    need(gpg, 'gpg is missing, so the signatures cannot be checked')
    slash = lambda *p: os.path.abspath(os.path.join(*p)).replace('\\', '/')
    with tempfile.TemporaryDirectory(prefix='gpg') as home:   # Never the keys of the user.
        # From inside its folder: the gpg of Git for Windows does not take C:/... for a full path there.
        run = lambda *a: subprocess.run([gpg, '--homedir', '.', '--batch', '--no-autostart', '--status-fd', '1', *a], cwd=home, capture_output=True)
        run('--import', slash(folder, name + '.key'))
        done = run('--verify', slash(folder, name + '.asc'), slash(folder, name))
    # The last word of VALIDSIG is the main key. gpg writes it only for a signature that is right.
    signers = [l.split()[-1] for l in done.stdout.decode('ascii', 'replace').splitlines() if l.startswith('[GNUPG:] VALIDSIG ')]
    need(done.returncode == 0 and signers == [KEYS[name]], f'{name}: no valid signature of {KEYS[name]}\n{done.stderr.decode("utf-8", "replace")}')

def files(data):
    """Name: (kind, target of a link, executable, content). Folders are left out."""
    found = {}
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:gz') as t:
        for m in t:
            if m.isdir(): continue
            need(m.name not in found, f'{m.name} is in the archive twice')
            found[m.name] = (m.type, m.linkname, bool(m.mode & 0o111), t.extractfile(m).read() if m.isfile() else b'')
    return found

def check_openssl(ours, published):
    ours, published = files(ours), files(published)
    records = {n for n in ours if n.rsplit('/', 1)[-1].startswith('._') and n not in published}
    bad = sorted(n for n in records if ours[n][0] != tarfile.REGTYPE or sha(ours[n][3]) != MAC_RECORD)
    need(not bad, f'not a plain record of macOS: {bad[:5]}')
    mine = ours.keys() - records
    want = {n for n in published if n.split('/')[1] not in LEFT_OUT or n.endswith('/build.info')}
    need(not mine - want, f'not in the release: {sorted(mine - want)[:5]}')
    need(not want - mine, f'missing, but not one that was left out: {sorted(want - mine)[:5]}')
    different = sorted(n for n in want if ours[n] != published[n])
    need(not different, f'different from the release: {different[:5]}')
    return len(want), len(published) - len(want), len(records)

def check_libssh2(ours, published): need(ours == published, f'{SSH2} is not the published file')

def falsify(folder, trimmed, published):
    """Each change must be refused, or this check proves nothing."""
    def repack(change):
        out = io.BytesIO()
        with tarfile.open(fileobj=io.BytesIO(trimmed)) as t, tarfile.open(fileobj=out, mode='w:gz', compresslevel=1) as to:
            for m in t:
                data = t.extractfile(m).read() if m.isfile() else None
                for name, content, mode in change(m.name, data, m.mode):
                    m.name, m.mode, m.pax_headers = name, mode, {}
                    if content is not None: m.size = len(content)
                    to.addfile(m, io.BytesIO(content) if content is not None else None)
        return out.getvalue()
    top, file = 'openssl-3.5.10/', 'openssl-3.5.10/crypto/mem.c'
    on = lambda name, *result: lambda n, d, m: list(result) if n == name else [(n, d, m)]
    original = files(trimmed)[file][3]
    record = files(trimmed)[top + 'crypto/._mem.c'][3]
    cases = [('nothing changed', None, on('')),
             ('one byte changed', 'different from the release', on(file, (file, original[:-1] + b' ', 0o644))),
             ('a file missing', 'missing, but not one', on(file)),
             ('a build.info missing', 'missing, but not one', on(top + 'doc/build.info')),
             ('a file added', 'not in the release', on(file, (file, original, 0o644), (top + 'crypto/new.c', b'x', 0o644))),
             ('a file twice', 'twice', on(file, (file, original, 0o644), (file, original, 0o644))),
             ('a file executable', 'different from the release', on(file, (file, original, 0o755))),
             ('something else in a record of macOS', 'not a plain record', on(top + 'crypto/._mem.c', (top + 'crypto/._mem.c', record.replace(b'provenance', b'quarantine'), 0o644))),
             ('a file left in doc', 'not in the release', on(file, (file, original, 0o644), (top + 'doc/new.txt', b'x', 0o644)))]
    checks = [(n, says, lambda c=c: check_openssl(repack(c), published)) for n, says, c in cases]
    def signature(change):
        with tempfile.TemporaryDirectory() as d:
            for end in ('', '.asc', '.key'): shutil.copy(os.path.join(folder, SSH2 + end), d)
            change(d); check_signature(d, SSH2)
    def longer(d):
        with open(os.path.join(d, SSH2), 'ab') as f: f.write(b'x')
    checks += [('libssh2 changed', 'not the published file', lambda: check_libssh2(b'x' + read(folder, SSH2), read(folder, SSH2))),
               ('a good signature', None, lambda: signature(lambda d: None)),
               ('signed file changed', 'no valid signature', lambda: signature(longer)),
               ('the key of somebody else', 'no valid signature', lambda: signature(lambda d: shutil.copy(os.path.join(folder, SSL + '.key'), os.path.join(d, SSH2 + '.key'))))]
    wrong = 0
    for name, says, check in checks:
        try: check(); got = None
        except Wrong as e: got = str(e)
        right = got is None if says is None else got is not None and says in got
        wrong += not right
        print(f'  {"right" if right else "WRONG"}: {name}: {"accepted" if got is None else got.splitlines()[0][:110]}')
    need(not wrong, f'{wrong} of {len(checks)} changed copies were judged wrongly')

def main(folder, also_falsify):
    for name, url in URLS.items():
        to = os.path.join(folder, name)
        if os.path.exists(to): continue
        # Into another name first: a broken download must not be taken for the file next time.
        code = subprocess.run(['curl', '-fsSL', '--proto', '=https', '--proto-redir', '=https', '--retry', '2', '-m', '300', '-o', to + '.new', url]).returncode
        need(code == 0, f'could not download {url}')
        os.replace(to + '.new', to)
    for name in (SSH2, SSL):
        need(sha(read(folder, name)) == SUMS[name], f'{name}: the download has another checksum than the one noted here')
        check_signature(folder, name)
        print(f'ok: {name} is signed by its authors, sha256 {SUMS[name]}')
    need(read(folder, SSL + '.sha256').split()[0].decode() == SUMS[SSL], f'{SSL}: the authors publish another checksum')

    vendor = os.path.join(root, 'Vendor', 'archives')
    noted = {name: value for value, name in (l.split() for l in read(vendor, 'SHA256SUMS').decode().splitlines() if l and l[0] != '#')}
    need(noted == {n: sha(read(vendor, n)) for n in (SSH2, TRIMMED)}, 'SHA256SUMS does not fit the archives')
    check_libssh2(read(vendor, SSH2), read(folder, SSH2))
    released = files(read(folder, SSH2))
    headers = 'libssh2.h', 'libssh2_sftp.h', 'libssh2_publickey.h'
    for h in headers:   # Git may have changed the line ends on Windows.
        need(read(root, 'Sources', 'CSSH', 'include', h).replace(b'\r\n', b'\n') == released[f'libssh2-1.11.1/include/{h}'][3], f'Sources/CSSH/include/{h} is not the published one')
    print(f'ok: {SSH2} is the published file, byte for byte, and so are the {len(headers)} copied headers')
    trimmed, published = read(vendor, TRIMMED), read(folder, SSL)
    same, left_out, records = check_openssl(trimmed, published)
    print(f'ok: {TRIMMED}: {same} files, all identical to the release. Left out: {left_out} files in {", ".join(LEFT_OUT)}, all but build.info. Added by tar on a Mac: {records} records ._*')
    if also_falsify: falsify(folder, trimmed, published)

args = sys.argv[1:]
also = '--falsify' in args
if also: args.remove('--falsify')
if args and (len(args) != 2 or args[0] != '--downloads'): sys.exit(__doc__)
try:
    if args: os.makedirs(args[1], exist_ok=True); main(args[1], also)
    else:
        with tempfile.TemporaryDirectory(prefix='macscp-origin-') as folder: main(folder, also)
except Wrong as e: sys.exit(f'FAILED: {e}')
print('PASSED')
