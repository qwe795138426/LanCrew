#!/usr/bin/env python3
"""Build only from the source ZIP. Never deploy or collect build directories."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parent
VERSION = '0.8.18'
NAME = 'LanCrew-' + VERSION
SOURCE = NAME + '-source'
HELPERS = ('Apply-ModSync.ps1', 'Organize-Workshop.ps1')
FIXED = ('LICENSE', 'NOTICE.md', 'README.md', 'ACCEPTANCE.md', 'Directory.Build.props',
         'NuGet.Config', 'release.py', 'verify-entry.sh', 'verify-endings.sh', 'verify-hud.sh', 'verify-ui.sh',
         'src/LanCrew.csproj', 'src/LanCrew.json', 'src/icons/LICENSE', 'tests/LanCrew.Tests.csproj')
PATTERNS = ('src/*.cs', 'src/Core/*.cs', 'src/Mod/*.cs', 'src/icons/*.svg', 'tests/*.cs', 'tests/*.gd',
            'tests/menu/*.cs', 'tests/view/*.cs', 'tests/saves-ui/*.cs',
            'tests/menu/MenuHarness.csproj', 'tests/view/ViewHarness.csproj', 'tests/saves-ui/SavesUiHarness.csproj')


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def sources():
    paths = [ROOT / name for name in FIXED] + [ROOT / 'src' / name for name in HELPERS]
    for pattern in PATTERNS:
        matches = list(ROOT.glob(pattern))
        require(matches, 'Missing ' + pattern)
        paths.extend(matches)
    files = {}
    for path in paths:
        require(path.is_file() and path.resolve() == path, f'Invalid source {path}')
        files[path.relative_to(ROOT).as_posix()] = path.read_bytes()
    # The local post-test report contains this ZIP's own hash. Freeze the distributed
    # document at the end of the packaged record, keeping --check reproducible.
    files['ACCEPTANCE.md'] = files['ACCEPTANCE.md'].partition(b'\n<!-- LOCAL-RELEASE-RESULTS -->\n')[0]
    manifest = json.loads(files['src/LanCrew.json'])
    require(manifest['id'] == 'LanCrew' and manifest['version'] == VERSION and manifest['has_dll']
            and not manifest['has_pck'] and manifest['dependencies'] == [], 'Invalid manifest')
    require(f'<Version>{VERSION}</Version>'.encode() in files['src/LanCrew.csproj'] and
            f'public const string Version = "{VERSION}";'.encode() in files['src/Plugin.cs'], 'Version mismatch')
    require(sum(p.endswith('.svg') for p in files) == 19, 'Incomplete icon set')
    return files


def audit(name, data):
    # Also inspect managed string literals (UTF-16LE) and the CodeView path.
    text = re.sub(rb'\0{2,}', b' ', data).replace(b'\0', b'') if name.endswith('.dll') else data
    require(not re.search(rb'/(?:home|Users)/[^/\s]+/|[A-Z]:[\\/]Users[\\/]|\b7656119\d{10}\b', text, re.I),
            'Local user data in ' + name)
    if name.endswith('.dll'):
        text = re.sub(rb'Version=\d+\.\d+\.\d+\.\d+, Culture=neutral', b'', text)
    for address in re.findall(rb'(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])', text):
        require(address in (b'127.0.0.1', b'0.0.0.0', b'0.6.0.0', b'0.7.0.0', b'0.7.1.0', b'0.8.0.0', b'0.8.1.0', b'0.8.3.0', b'0.8.4.0', b'0.8.5.0', b'0.8.6.0', b'0.8.7.0', b'0.8.8.0', b'0.8.9.0', b'0.8.10.0', b'0.8.11.0', b'0.8.12.0', b'0.8.13.0', b'0.8.14.0', b'0.8.15.0', b'0.8.16.0', b'0.8.17.0', b'0.8.18.0'), 'Unexpected IPv4 literal in ' + name)


def archive(path, prefix, files, check, dest):
    entries = {prefix + '/' + key: value for key, value in sorted(files.items())}
    for key, data in entries.items():
        audit(key, data)
    if not check:
        with zipfile.ZipFile(path, 'x') as z:
            for name, data in entries.items():
                info = zipfile.ZipInfo(name, (2026, 12, 26, 0, 0, 0))
                info.create_system = 3
                info.external_attr = (0o100755 if name.endswith('.sh') else 0o100644) << 16
                z.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    with zipfile.ZipFile(path) as z:
        require(not z.comment and z.namelist() == list(entries), 'Unexpected ZIP layout ' + path.name)
        for item in z.infolist():
            require(not item.extra and not item.comment and item.file_size == len(entries[item.filename]) and z.read(item) == entries[item.filename],
                    'Content or build mismatch ' + item.filename)
        z.extractall(dest)
    print(hashlib.sha256(path.read_bytes()).hexdigest(), path.name, len(entries), 'files', flush=True)
    return dest / prefix


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='output directory or existing ZIP directory for --check')
    parser.add_argument('--check', action='store_true', help='read both ZIPs and compare with a fresh build')
    parser.add_argument('--test', action='store_true', help='also run Linux integration tests in the extracted source')
    parser.add_argument('--site', action='store_true', help='include copies of local settings and saves in --test')
    args = parser.parse_args()
    require(not args.site or args.test, '--site requires --test')
    out = args.directory.resolve()
    sdk = Path(os.getenv('DOTNET_ROOT', ROOT.parent / 'dotnet')).resolve()
    steam = Path(os.getenv('Steam', Path.home() / '.local/share/Steam/steamapps')).resolve()
    game = Path(os.getenv('Game', steam / 'common/Slay the Spire 2')).resolve()
    require(not out.is_relative_to(game), 'Choose an output outside the game directory')
    require((sdk / 'dotnet').is_file(), 'Set DOTNET_ROOT to the .NET 9 SDK directory')
    if not args.check:
        out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='crew-release-') as tmp:
        work = Path(tmp)
        base = out if args.check else work
        files = sources()
        source = archive(base / (SOURCE + '.zip'), SOURCE, files, args.check, work / 'build')
        env = dict(os.environ, DOTNET_ROOT=str(sdk), Steam=str(steam), Game=str(game),
                   DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1', DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='1',
                   DOTNET_CLI_HOME=str(work / 'cli'), NUGET_PACKAGES=str(work / 'packages'), UseSharedCompilation='false')
        isolated = dict(env, HOME=str(work / 'home'), XDG_CONFIG_HOME=str(work / 'config'),
                        XDG_DATA_HOME=str(work / 'data'), XDG_CACHE_HOME=str(work / 'cache'), TMPDIR=tmp)
        subprocess.run([sdk / 'dotnet', 'build', 'src', '-c', 'Release', '--disable-build-servers',
                        '-p:Game=' + str(game)], check=True, cwd=source, env=isolated)
        release = source / 'src/bin/Release/net9.0'
        dll = (release / 'LanCrew.dll').read_bytes()
        print(hashlib.sha256(dll).hexdigest(), 'LanCrew.dll', flush=True)
        binary = {'LanCrew.dll': dll, 'LICENSE': files['LICENSE'], 'NOTICE.md': files['NOTICE.md'],
                  'ICON-LICENSE': files['src/icons/LICENSE']}
        for name in ('LanCrew.json', *HELPERS):
            binary[name] = (release / name).read_bytes()
            require(binary[name] == files['src/' + name], 'Resource mismatch ' + name)
        install = archive(base / (NAME + '.zip'), 'LanCrew', binary, args.check, work / 'install')
        if args.test:
            env.update(CREW_RELEASE_DIR=str(install), TMPDIR=tmp)
            site = ['--site'] if args.site else []
            # Godot copies only static test scripts/icons to a separate project. Run it
            # alongside the managed suites, wait for it on every path and keep logs ordered.
            with tempfile.TemporaryFile() as output, subprocess.Popen(
                    ['bash', 'verify-hud.sh'], cwd=source, env=isolated,
                    stdout=output, stderr=subprocess.STDOUT) as hud:
                try:
                    subprocess.run(['bash', 'verify-entry.sh', *site, '--all'], cwd=source,
                                   env=dict(env, DOTNET_TieredCompilation='0'), check=True)
                    # CompletionTests checks managed stack frames. Keep the default JIT for this suite.
                    env.pop('DOTNET_TieredCompilation', None)
                    subprocess.run(['bash', 'verify-endings.sh', *site], cwd=source, env=env, check=True)
                    subprocess.run(['bash', 'verify-ui.sh'], cwd=source, env=isolated, check=True)
                finally:
                    status = hud.wait()
                    output.seek(0)
                    print(output.read().decode(errors='replace'), flush=True)
                require(status == 0, f'Godot verification failed: {status}')
        if not args.check:
            for name in (SOURCE + '.zip', NAME + '.zip'):
                with tempfile.NamedTemporaryFile(dir=out, delete=False) as staged:
                    target = Path(staged.name)
                try:
                    target.write_bytes((base / name).read_bytes())
                    target.chmod(0o644)
                    target.replace(out / name)
                finally:
                    target.unlink(missing_ok=True)


if __name__ == '__main__':
    main()
