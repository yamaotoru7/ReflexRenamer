"""Reflex Renamer の版上げ（リリースのスキルの補助）。

python -I .claude/skills/release/release.py current       今の版を出す
python -I .claude/skills/release/release.py bump [版]     src/ReflexRenamer/ReflexRenamer.csproj の <Version> と
                                                          installer/ReflexRenamer.iss の既定の AppVersion を書き換え、新しい版を出す
                                                          （省略で末尾の数を +1）
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
CSPROJ = os.path.join(ROOT, 'src', 'ReflexRenamer', 'ReflexRenamer.csproj')
ISS = os.path.join(ROOT, 'installer', 'ReflexRenamer.iss')

sys.stdout.reconfigure(encoding='utf-8')
sys.stderr.reconfigure(encoding='utf-8')


def read(p):
    return open(p, encoding='utf-8-sig', newline='').read()


def write(p, s, bom):
    open(p, 'w', encoding='utf-8-sig' if bom else 'utf-8', newline='').write(s)


def has_bom(p):
    return open(p, 'rb').read(3) == b'\xef\xbb\xbf'


def current():
    m = re.search(r'<Version>(\d+\.\d+\.\d+)</Version>', read(CSPROJ))
    if not m:
        sys.exit('ReflexRenamer.csproj に <Version> がない')
    return m.group(1)


def cmd_bump(version=None):
    old = current()
    if version is None:
        a, b, c = map(int, old.split('.'))
        version = f'{a}.{b}.{c + 1}'
    if not re.fullmatch(r'\d+\.\d+\.\d+', version):
        sys.exit(f'版の形が違う: {version}（例 0.1.1）')
    if tuple(map(int, version.split('.'))) <= tuple(map(int, old.split('.'))):
        sys.exit(f'版 {version} は今の版 {old} より新しくない')
    iss = read(ISS)
    new_iss = re.sub(r'#define AppVersion "[^"]*"', f'#define AppVersion "{version}"', iss, count=1)
    if new_iss == iss:
        sys.exit('installer/ReflexRenamer.iss に #define AppVersion がない')
    csproj = read(CSPROJ)
    write(CSPROJ, csproj.replace(f'<Version>{old}</Version>', f'<Version>{version}</Version>'), has_bom(CSPROJ))
    write(ISS, new_iss, has_bom(ISS))
    print(version)


if __name__ == '__main__':
    a = sys.argv[1:]
    if a[:1] == ['bump'] and len(a) <= 2:
        cmd_bump(*a[1:])
    elif a == ['current']:
        print(current())
    else:
        print(__doc__)
        sys.exit(2)
