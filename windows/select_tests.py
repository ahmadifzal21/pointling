#!/usr/bin/env python3
"""Picks the test classes a change can reach, so a small change runs a small part of the suite. test-affected.ps1 runs
the pick with coverage and checks every changed line; the full suite still runs at every test copy and release.

How it picks. Each run reads every .cs and .xaml file of the app and the tests fresh, and links a file to each file that
declares a type it names. A changed app file picks the test files that use it, or use an app file that uses it, up to 2
steps back. A changed test file picks itself and every test file that uses a type it declares. Any app change also picks
the 2 classes that test the app's wiring. It picks every test (FULL) when:
  - a build file changed (a csproj, props, targets, the sln, global.json, nuget.config, App.xaml, the manifest);
  - a changed file has or had [ModuleInitializer], [assembly: or [module: (they act on every test);
  - a changed file in the app project, or one the app's csproj embeds or copies, is named by no source;
  - a test file was deleted or renamed and no other test file used it;
  - a changed test helper reaches no test, or no test reaches an app change (the 2 wiring classes do not count);
  - a reached test file has tests the picker cannot tie to a class, or a wiring class is missing;
  - the pick would be 70% of the tests or more.
Docs, CI files and scripts outside the two projects pick nothing. Uncommitted and untracked files under windows/ count.

Usage, from anywhere inside the repo or one of its worktrees:
  python windows/select_tests.py                      # what changed since the branch left origin/main, committed or not
  python windows/select_tests.py --base HEAD~1        # since another commit
  python windows/select_tests.py --json               # for test-affected.ps1: the pick, its filter and the changed files
  python windows/select_tests.py --rev a2841b9        # what one commit changed (against its first parent), judged at it
  python windows/select_tests.py --range A..B         # what a range changed, judged at B
  python windows/select_tests.py windows/Clicky.Windows/AI/ErrorText.cs   # these files, as if changed
  python windows/select_tests.py --depth 1            # steps back through the app (default 2; -1 means no limit)
  python windows/select_tests.py --backtest 60 --until a2841b9   # replay the 60 commits before a2841b9 that changed app and test code
  python windows/select_tests.py --selftest           # check the rules on made-up files and a scratch git repo; runs no tests
--repo picks another checkout (default: the git work tree of the current folder). Needs Python 3.10+ and git only.
"""
import argparse, fnmatch, json, os, posixpath, re, subprocess, sys, tempfile
from collections import Counter, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = None  # set in main()
PROD, TESTS = 'windows/Clicky.Windows/', 'windows/Clicky.Windows.Tests/'
CSPROJ = PROD + 'Clicky.Windows.csproj'
NS = 'Clicky.Windows.Tests'
# Files that change how everything builds or runs: any change here runs the whole suite.
FULL_NAMES = {'global.json', 'nuget.config', 'xunit.runner.json', 'directory.build.props',
              'directory.build.targets', 'directory.packages.props', 'packages.lock.json',
              '.editorconfig', 'app.xaml', 'app.manifest'}
FULL_SUFFIX = ('.csproj', '.props', '.targets', '.sln')
FULL_SHARE = 0.7  # at or above this share of all tests, run the suite without a filter
# They run code 3 steps from App.xaml.cs (Companion/ReplyLineSplitter.cs, ProgramCallParser.cs), past the 2-step walk.
WIRING = ('AppShellClickyAppPartsCoverageTests', 'AppShellCrashHandlingTests')
TRIGGER_RE = re.compile(r'\bModuleInitializer(?:Attribute)?\b|^\s*\[\s*(?:assembly|module)\s*:', re.M)  # any spelling, even in a comment
ITEM_RE = re.compile(r'<(?:EmbeddedResource|None|Content)\b[^>]*?\b(?:Include|Update)="([^"]*)"')

TYPE_RE = re.compile(r'^(?:\[[^\]\n]*\]\s*)*((?:(?:public|internal|private|protected|static|sealed|abstract|partial|file|readonly|ref|unsafe)\s+)*)'
                     r'(?:record\s+(?:class|struct)|class|struct|interface|enum|record)\s+([A-Za-z_]\w*)', re.M)
DELEGATE_RE = re.compile(r'^(?:(?:public|internal|file)\s+)*delegate\s+[^;(]*?\s([A-Za-z_]\w*)\s*[<(]', re.M)
IDENT_RE = re.compile(r'[A-Za-z_]\w*')
# Drops comments and prose inside strings ("[App] ..." would tie half the suite to App.xaml.cs). Keeps a string that is
# a bare or dotted name (lookup by name) and the {holes} of interpolated strings, which are code.
# shortcut: multi-line raw strings and odd char literals can confuse it; a Roslyn scan is the upgrade if misses show up.
COMMENT_RE = re.compile(r'"(?:\\.|[^"\\\n])*"|//[^\n]*|/\*.*?\*/', re.S)
NAME_STRING_RE = re.compile(r'"[A-Za-z_][\w.]*"')
ROOT = PROD + 'App.xaml.cs'  # composition root: it uses everything, nothing below it should use it


def code_only(text):
    def keep(m):
        t = m.group(0)
        if t[0] != '"':
            return ' '
        return t if NAME_STRING_RE.fullmatch(t) else ' '.join(re.findall(r'\{([^{}]*)\}', t)) or ' '
    return COMMENT_RE.sub(keep, text)


def git(*args):
    return subprocess.run(['git', '-C', REPO, '-c', 'core.quotePath=false', *args], capture_output=True, text=True,
                          encoding='utf-8', errors='replace', check=True).stdout


def find_repo():
    """The git work tree of the current folder (a worktree is its own), else the one holding this script."""
    for folder in (os.getcwd(), HERE):
        r = subprocess.run(['git', '-C', folder, 'rev-parse', '--show-toplevel'], capture_output=True, text=True)
        if r.returncode == 0:
            return r.stdout.strip()
    sys.exit('select_tests.py: not inside a git work tree; run it from the repo or pass --repo.')


def in_scope(p):
    return p.startswith((PROD, TESTS)) and p.endswith(('.cs', '.xaml')) \
        and not any(s in p for s in ('/bin/', '/obj/', '/TestResults/'))


def read_text(path):
    with open(path, encoding='utf-8-sig', errors='replace') as f:  # -sig: a BOM would hide a trigger at the top
        return f.read()


def read_tree(rev=None):
    """{repo path: text} for the app and test sources, from disk (rev None) or from a git revision."""
    if rev is None:
        out = {}
        for top in (PROD, TESTS):
            for root, dirs, files in os.walk(os.path.join(REPO, top)):
                dirs[:] = [d for d in dirs if d not in ('bin', 'obj', 'TestResults')]
                for f in files:
                    p = os.path.relpath(os.path.join(root, f), REPO).replace('\\', '/')
                    if in_scope(p):
                        out[p] = read_text(os.path.join(REPO, p))
        return out
    paths = [p for p in git('ls-tree', '-r', '--name-only', rev, '--', PROD, TESTS).splitlines() if in_scope(p)]
    proc = subprocess.run(['git', '-C', REPO, 'cat-file', '--batch'], input=''.join(f'{rev}:{p}\n' for p in paths).encode(),
                          capture_output=True, check=True)
    data, i, out = proc.stdout, 0, {}
    for p in paths:
        j = data.index(b'\n', i)
        size = int(data[i:j].split()[2])
        out[p] = data[j + 1:j + 1 + size].decode('utf-8-sig', 'replace').replace('\r\n', '\n')
        i = j + 1 + size + 1
    return out


def read_csproj(rev=None):
    if rev is None:
        path = os.path.join(REPO, CSPROJ)
        return read_text(path) if os.path.isfile(path) else ''
    r = subprocess.run(['git', '-C', REPO, 'show', f'{rev}:{CSPROJ}'], capture_output=True)
    return r.stdout.decode('utf-8-sig', 'replace') if r.returncode == 0 else ''


def build_items(csproj):
    """Repo paths (or globs) the app's csproj embeds or copies. Package folders ($(...)) are outside the repo."""
    out = set()
    for value in ITEM_RE.findall(csproj):
        for entry in value.split(';'):
            entry = entry.strip().replace('\\', '/')
            if entry and '$(' not in entry:
                out.add(posixpath.normpath(posixpath.join(posixpath.dirname(CSPROJ), entry)))
    return out


def test_classes(text):
    """{top-level class: estimated test count}. File-scoped namespaces put top-level types at column 0. Tests seen
    before any such class count under None: the picker cannot name their class."""
    counts, cls, theory = Counter(), None, None
    for line in text.splitlines():
        m = TYPE_RE.match(line)
        if m:
            cls = m.group(2)
        s = line.strip()
        if theory is not None and not s.startswith(('[', '//')):
            counts[theory] += max(rows, 1)  # a Theory runs once per InlineData row (MemberData counted as 1)
            theory = None
        if s.startswith('[Fact'):
            counts[cls] += 1
        elif s.startswith('[Theory'):
            theory, rows = cls, 0
        elif s.startswith('[InlineData') and theory is not None:
            rows += 1
    return dict(counts)


class Map:
    """text[f]: source. tests[f]: {class: count}. unparsed: test files with tests outside a class it can name.
    declares[type]: files declaring it. rdeps[f]: files using a type f declares. items: what the app's csproj embeds or
    copies."""

    def __init__(self, tree, csproj=''):
        self.text, self.items = tree, build_items(csproj)
        found = {p: test_classes(t) for p, t in tree.items() if p.startswith(TESTS) and p.endswith('.cs')}
        self.unparsed = {p for p, c in found.items() if None in c}
        self.tests = {p: {k: n for k, n in c.items() if k} for p, c in found.items() if c and None not in c}
        self.total = sum(sum(c.values()) for c in found.values())
        self.declares = defaultdict(set)
        for p, t in tree.items():
            if p.endswith('.cs'):
                # A file-local type is invisible to other files: a same-named type there is another type.
                for n in {n for mods, n in TYPE_RE.findall(t) if 'file' not in mods.split()} | set(DELEGATE_RE.findall(t)):
                    self.declares[n].add(p)
        self.rdeps = defaultdict(set)
        for p, t in tree.items():
            owner = p + '.cs' if p.endswith('.xaml') and p + '.cs' in tree else p  # XAML markup belongs to its code-behind
            for n in set(IDENT_RE.findall(code_only(t) if p.endswith('.cs') else t)) & self.declares.keys():
                for q in self.declares[n]:
                    if q != owner and not (owner.startswith(PROD) and (q.startswith(TESTS) or q == ROOT)):
                        self.rdeps[q].add(owner)

    def referencing(self, name):
        """Source files whose text mentions a file name (embedded resources, fixtures, helper scripts)."""
        return {p for p, t in self.text.items() if name in t}


def load_map(rev=None):
    return Map(read_tree(rev), read_csproj(rev))


def closure(seeds, rdeps, depth=None, stop=lambda p: False):
    seen, frontier, d = set(seeds), set(seeds), 0
    while frontier and (depth is None or d < depth):
        frontier = {y for x in frontier for y in rdeps.get(x, ()) if not stop(y)} - seen
        seen |= frontier
        d += 1
    return seen


def select(changes, m, depth=None, old=None):
    """changes: [(status, path, old path or None)]. old: the Map of the base revision (old text, users of deleted files).
    Returns dict(full=bool, reasons=[...], notes=[...], files={test file: {class: count}})."""
    full, notes, seeds = [], [], set()
    old_text = old.text if old else {}

    def add(p):
        name = p.rsplit('/', 1)[-1]
        if name.lower() in FULL_NAMES or name.endswith(FULL_SUFFIX):
            full.append(f'{p}: build or app-wide file')
        elif p.endswith('.cs') and p.startswith((PROD, TESTS)):
            if TRIGGER_RE.search(m.text.get(p, '')) or TRIGGER_RE.search(old_text.get(p, '')):
                full.append(f'{p}: has or had [ModuleInitializer], [assembly: or [module:, which act on every test')
            elif p in m.text:
                seeds.add(p)
                if p.startswith(PROD) and not m.rdeps.get(p):  # nothing uses it and no test names it
                    folder = p.rsplit('/', 1)[0] + '/'
                    seeds.update(q for q in m.text if q.startswith(folder) and '/' not in q[len(folder):])
                    notes.append(f'{p}: no links in the map, added its whole folder')
            elif p in old_text:  # deleted or renamed away: whoever used its types still compiles against them
                users = old.rdeps.get(p, set()) & m.text.keys()
                if p.startswith(TESTS) and not users:
                    full.append(f'{p}: test file gone and no other test file used it, so its tests are gone')
                seeds.update(users)
                notes.append(f'{p}: gone; {len(users)} former users kept')
            else:
                full.append(f'{p}: not in the map and no base revision to look it up')
        elif p.endswith('.xaml') and p + '.cs' in m.text:
            seeds.add(p + '.cs')
        elif p.startswith('windows/') or any(fnmatch.fnmatch(p, i) for i in m.items):
            users = m.referencing(name)
            seeds.update(u + '.cs' if u.endswith('.xaml') and u + '.cs' in m.text else u for u in users)  # walk from the code-behind
            if users:
                notes.append(f'{p}: named by {len(users)} source files')
            elif p.startswith(PROD) or any(fnmatch.fnmatch(p, i) for i in m.items):
                full.append(f'{p}: in the app project or embedded or copied by its build, and no source names it')
        # anything else (docs, reports, CI, other scripts) is not compiled into the app or tests

    for _, p, old_p in changes:
        add(p)
        if old_p:
            add(old_p)
    prod_change = any(s.startswith(PROD) for s in seeds) or any(p and p.startswith(PROD) for c in changes for p in c[1:])
    files = {}
    if not full:
        # App changes ripple up through app users. A changed test file, or a test helper the walk reaches, passes its
        # change on to every test file that uses a type it declares.
        hit = closure({s for s in seeds if s.startswith(PROD)}, m.rdeps, depth, stop=lambda p: p.startswith(TESTS))
        users = {t for p in hit for t in m.rdeps.get(p, ()) if t.startswith(TESTS)}
        users |= closure({s for s in seeds if s.startswith(TESTS)} | {u for u in users if u not in m.tests}, m.rdeps)
        full += [f'{p}: has tests the picker cannot tie to a top-level class (a block-scoped namespace?)' for p in sorted(users & m.unparsed)]
        if (seeds or prod_change) and not any(t in m.tests for t in users):  # before the wiring classes, which reach everything
            full.append('no test reaches this change')
        if prod_change:
            users |= {f for n in WIRING for f in m.declares.get(n, ())}
            full += [f'wiring class {n} not found: update WIRING in select_tests.py' for n in WIRING if n not in m.declares]
        files = {t: m.tests[t] for t in sorted(users) if t in m.tests}
        if files and sum(sum(c.values()) for c in files.values()) >= FULL_SHARE * m.total:
            full.append(f'the pick is {FULL_SHARE:.0%} or more of all tests')
    if full:
        return dict(full=True, reasons=full, notes=notes, files=dict(m.tests))
    return dict(full=False, reasons=[], notes=notes, files=files)


def dotnet_filter(result):
    if result['full']:
        return ''
    # Outer.Method, and Outer+Nested.Method for a nested test class (its [Facts] count under the outer class).
    return '|'.join(f'FullyQualifiedName~{NS}.{c}.|FullyQualifiedName~{NS}.{c}+' for f in result['files'].values() for c in sorted(f))


def parse_name_status(text):
    out = []
    for line in text.splitlines():
        parts = line.split('\t')
        if len(parts) >= 2 and parts[0]:
            st = parts[0][0]
            out.append((st, parts[2], parts[1]) if st in 'RC' and len(parts) == 3 else (st, parts[1], None))
    return out


def working_changes(base):
    """Committed, staged and unstaged changes since base, plus untracked files under windows/ (test-affected.ps1
    lists the same files with the same git commands, and goes FULL if the lists differ)."""
    ch = parse_name_status(git('diff', '--no-color', '--name-status', '-M', base))
    return ch + [('A', p, None) for p in git('ls-files', '--others', '--exclude-standard', '--', 'windows').splitlines()]


def changed_paths(changes):
    return sorted({p for c in changes for p in c[1:] if p})


def changes_from_args(a):
    """(changes, base revision, revision to judge or None for the work tree)."""
    if a.rev or a.range:
        old, _, new = (a.rev + '^', '', a.rev) if a.rev else a.range.partition('..')
        new = new or 'HEAD'
        return parse_name_status(git('diff', '--no-color', '--name-status', '-M', old, new)), old, new  # against the 1st parent
    if a.files:
        rel = lambda f: os.path.relpath(os.path.abspath(f), REPO).replace('\\', '/') if os.path.exists(f) else f.replace('\\', '/')
        return [('M' if os.path.exists(f) else 'D', rel(f), None) for f in a.files], 'HEAD', None
    if a.base:
        base = a.base
    else:
        r = subprocess.run(['git', '-C', REPO, 'merge-base', 'origin/main', 'HEAD'], capture_output=True, text=True)
        if r.returncode != 0:
            sys.exit('select_tests.py: no merge base with origin/main (git fetch origin, or pass --base <commit>).')
        base = r.stdout.strip()
    return working_changes(base), base, None


def report(result, m, changes):
    n = sum(sum(c.values()) for c in result['files'].values())
    lines = [f"changed files: {len(changed_paths(changes))}", f"mode: {'FULL' if result['full'] else 'SELECTED'}"]
    lines += [f'  full because {r}' for r in result['reasons']] + [f'  note: {x}' for x in result['notes']]
    if result['full']:
        lines.append('command: dotnet test windows/Clicky.Windows.Tests')
    elif not result['files']:
        lines.append('No app or test code changed: nothing to run.')
    else:
        lines.append(f"test files: {len(result['files'])} of {len(m.tests)}  tests: ~{n} of ~{m.total}")
        lines += [f'  {f[len(TESTS):]} ({sum(c.values())})' for f, c in result['files'].items()]
        lines.append(f'command: dotnet test windows/Clicky.Windows.Tests --filter "{dotnet_filter(result)}"')
    return '\n'.join(lines)


# ---------------------------------------------------------------- backtest

def backtest(n, until, depths=(0, 1, 2, 3, None)):
    """Replays the last n non-merge commits up to `until` that changed both app and test .cs files: each gets only its
    non-test changes, with the map rebuilt at its own tree. Did the pick include the test files the commit edited?"""
    log = git('log', '--no-merges', until, '-M', '--name-status', '--format=@@%h', '--', 'windows/')
    commits = []
    for block in log.split('@@')[1:]:
        sha, _, body = block.partition('\n')
        ch = parse_name_status(body)
        if any(p.startswith(PROD) and p.endswith('.cs') for _, p, _ in ch) and any(p.startswith(TESTS) and p.endswith('.cs') for _, p, _ in ch):
            commits.append((sha.strip(), ch))
    commits = commits[:n]
    cache, rows = {}, []

    def tree_map(rev):
        if rev not in cache:
            cache[rev] = load_map(rev)
        return cache[rev]

    for sha, ch in commits:
        prod_all = [c for c in ch if not c[1].startswith(TESTS)]
        prod_cs = [c for c in prod_all if c[1].startswith(PROD) and c[1].endswith('.cs')]
        touched = [(st, p) for st, p, _ in ch if p.startswith(TESTS) and p.endswith('.cs')]
        m, old = tree_map(sha), tree_map(sha + '^')
        existing = [p for st, p in touched if st in 'MR' and p in m.tests]
        added = [p for st, p in touched if st in 'AC' and p in m.tests]
        for depth in depths:
            for variant, chg in (('cs', prod_cs), ('all', prod_all)):
                r = select(chg, m, depth, old)
                sel = set(r['files'])
                rows.append(dict(sha=sha, depth=depth, variant=variant, full=r['full'], existing=existing, added=added,
                                 miss=[p for p in existing if p not in sel], added_miss=[p for p in added if p not in sel],
                                 files=len(sel), tests=sum(sum(c.values()) for c in r['files'].values()), total_tests=m.total))
    return commits, rows


def summarize(rows):
    groups = defaultdict(list)
    for r in rows:
        groups[(r['variant'], 'all' if r['depth'] is None else r['depth'])].append(r)
    out = ['| input | depth | recall (edited) | recall (added) | commits with a miss | FULL runs | median tests (share) | mean share | median files |',
           '|---|---|---|---|---|---|---|---|---|']
    for (variant, depth), rs in sorted(groups.items(), key=lambda kv: (kv[0][0], str(kv[0][1]))):
        ex = sum(len(r['existing']) for r in rs); exh = ex - sum(len(r['miss']) for r in rs)
        ad = sum(len(r['added']) for r in rs); adh = ad - sum(len(r['added_miss']) for r in rs)
        mid = sorted(rs, key=lambda r: r['tests'])[len(rs) // 2]
        files = sorted(r['files'] for r in rs)
        out.append(f"| {variant} | {depth} | {exh}/{ex} | {adh}/{ad} | {sum(1 for r in rs if r['miss'])} | {sum(r['full'] for r in rs)} | "
                   f"{mid['tests']} ({mid['tests'] / mid['total_tests']:.0%}) | {sum(r['tests'] / r['total_tests'] for r in rs) / len(rs):.0%} | "
                   f"{files[len(files) // 2]} |")
    misses = sorted({(r['sha'], p) for r in rows if r['depth'] == 2 and r['variant'] == 'all' for p in r['miss']})
    out += [f'missed at depth 2 (all): {sha} {p[len(TESTS):]}' for sha, p in misses]
    return '\n'.join(out)


# ---------------------------------------------------------------- self-check

def selftest():
    global FULL_SHARE
    FULL_SHARE = 2  # the made-up suite is tiny; keep the share cut-off out of the way
    tree = {
        PROD + 'A/Core.cs': 'namespace X;\npublic sealed class Core { }\n',
        PROD + 'A/User.cs': 'namespace X;\ninternal sealed class User { Core c; string r = "Clicky.Prompts.companion.md"; }\n',
        PROD + 'B/Lonely.cs': 'namespace X;\npublic static class Lonely { }\n',
        PROD + 'B/Other.cs': 'namespace X;\npublic static class Other { }\n',
        TESTS + 'UserTests.cs': 'namespace T;\npublic sealed class UserTests\n{\n    [Fact]\n    public void A() { new User(); }\n'
                                '    [Theory]\n    [InlineData(1)]\n    [InlineData(2)]\n    public void B(int x) { }\n}\n',
        TESTS + 'OtherTests.cs': 'namespace T;\npublic sealed class OtherTests\n{\n    [Fact]\n    public void A() { Other.X(); Fakes.Y(); }\n}\n',
        TESTS + 'Fakes.cs': 'namespace T;\ninternal static class Fakes { }\n',
        # A test file with tests that also declares a helper other test files use.
        TESTS + 'KitTests.cs': 'namespace T;\npublic sealed class KitTests\n{\n    [Fact]\n    public void A() { }\n}\n'
                               'internal sealed class Kit { }\n',
        TESTS + 'UsesKitTests.cs': 'namespace T;\npublic sealed class UsesKitTests\n{\n    [Fact]\n    public void A() { new Kit(); }\n}\n',
        TESTS + 'RigTests.cs': 'namespace T;\npublic sealed class RigTests\n{\n    [Fact]\n    public void A() { new Rig(); }\n}\n'
                               'file sealed class Rig { }\n',
        TESTS + 'OtherRigTests.cs': 'namespace T;\npublic sealed class OtherRigTests\n{\n    [Fact]\n    public void A() { new Rig(); }\n}\n'
                                    'file sealed class Rig { }\n',
        TESTS + 'Init.cs': 'namespace T;\ninternal static class Init\n{\n    [System.Runtime.CompilerServices.ModuleInitializer]\n'
                           '    internal static void I() { }\n}\n',
        TESTS + 'AppShellCrashHandlingTests.cs': 'namespace T;\npublic sealed class AppShellCrashHandlingTests\n{\n    [Fact]\n    public void A() { }\n}\n',
        TESTS + 'AppShellClickyAppPartsCoverageTests.cs':
            'namespace T;\npublic sealed class AppShellClickyAppPartsCoverageTests\n{\n    [Fact]\n    public void A() { }\n}\n',
        # A window whose XAML merges a style file, and a window no test uses whose XAML names an image.
        PROD + 'G/Card.xaml': '<Window x:Class="X.Card"><ResourceDictionary Source="CardStyles.xaml" /></Window>\n',
        PROD + 'G/Card.xaml.cs': 'namespace X;\npublic partial class Card { }\n',
        PROD + 'G/CardStyles.xaml': '<ResourceDictionary />\n',
        PROD + 'G/Lone.xaml': '<Window x:Class="X.Lone"><Image Source="lone.png" /></Window>\n',
        PROD + 'G/Lone.xaml.cs': 'namespace X;\npublic partial class Lone { }\n',
        TESTS + 'CardTests.cs': 'namespace T;\n[Trait("Area", "Guide")] public sealed class CardTests\n{\n    [Fact]\n    public void A() { new Card(); }\n}\n',
        # A block-scoped namespace: the picker cannot name the class its tests are in.
        PROD + 'C/Odd.cs': 'namespace X;\npublic sealed class Odd { }\n',
        TESTS + 'BlockTests.cs': 'namespace T\n{\n    public sealed class BlockTests\n    {\n        [Fact]\n        public void A() { new Odd(); }\n    }\n}\n',
        TESTS + 'OddTests.cs': 'namespace T;\npublic sealed class OddTests\n{\n    [Fact]\n    public void A() { new Odd(); }\n}\n',
    }
    csproj = '<EmbeddedResource Include="Companion\\Prompts\\companion.md" />\n<None Include="..\\..\\LICENSE;$(Pkg)\\v\\*.npy" />\n' \
             '<None Update="Voice\\helper.py" />'
    m = Map(tree, csproj)
    wiring = {TESTS + 'AppShellCrashHandlingTests.cs', TESTS + 'AppShellClickyAppPartsCoverageTests.cs'}
    assert m.tests[TESTS + 'UserTests.cs'] == {'UserTests': 3}, m.tests
    assert m.items == {PROD + 'Companion/Prompts/companion.md', 'LICENSE', PROD + 'Voice/helper.py'}, m.items
    pick = lambda *ps, mp=m, old=None: select([('M', p, None) for p in ps], mp, old=old)
    assert set(pick(PROD + 'A/Core.cs')['files']) == {TESTS + 'UserTests.cs'} | wiring  # reached through User
    assert select([('M', PROD + 'A/Core.cs', None)], m, depth=0)['full']  # no test within 0 steps; the wiring classes do not count
    assert set(pick(TESTS + 'Fakes.cs')['files']) == {TESTS + 'OtherTests.cs'}  # helper -> its users
    assert set(pick(TESTS + 'KitTests.cs')['files']) == {TESTS + 'KitTests.cs', TESTS + 'UsesKitTests.cs'}  # helper in a test file
    assert set(pick(TESTS + 'UserTests.cs')['files']) == {TESTS + 'UserTests.cs'}  # a test-only change skips the wiring classes
    assert set(pick(TESTS + 'RigTests.cs')['files']) == {TESTS + 'RigTests.cs'}  # file-local types of the same name do not link
    assert set(pick(PROD + 'B/Lonely.cs')['files']) == {TESTS + 'OtherTests.cs'} | wiring  # no links -> its folder
    assert set(pick(PROD + 'Companion/Prompts/companion.md')['files']) == {TESTS + 'UserTests.cs'} | wiring  # named by User
    assert pick('windows/Clicky.Windows/Clicky.Windows.csproj')['full'] and pick(PROD + 'App.xaml')['full']
    assert pick(TESTS + 'Init.cs')['full']
    assert pick('LICENSE')['full'] and pick(PROD + 'Voice/helper.py')['full']  # copied by the build, named by no source
    assert pick('reports/notes.md')['files'] == {} and not pick('reports/notes.md')['full']
    assert pick('windows/select_tests.py')['files'] == {} and not pick('windows/select_tests.py')['full']
    assert dotnet_filter(pick(TESTS + 'UserTests.cs')) == \
        'FullyQualifiedName~Clicky.Windows.Tests.UserTests.|FullyQualifiedName~Clicky.Windows.Tests.UserTests+'  # + : nested classes
    # XAML: a style file picks the tests of the window that merges it; an image only an untested window names runs everything.
    assert m.tests[TESTS + 'CardTests.cs'] == {'CardTests': 1}  # an attribute on the class line
    assert set(pick(PROD + 'G/CardStyles.xaml')['files']) == {TESTS + 'CardTests.cs'} | wiring
    assert pick(PROD + 'G/lone.png')['full']
    # Tests the picker cannot tie to a class: changed or reached, everything runs.
    assert m.unparsed == {TESTS + 'BlockTests.cs'} and pick(TESTS + 'BlockTests.cs')['full'] and pick(PROD + 'C/Odd.cs')['full']
    moduled = Map({**tree, TESTS + 'UserTests.cs': '[module: System.Runtime.CompilerServices.SkipLocalsInit]\n' + tree[TESTS + 'UserTests.cs']})
    assert pick(TESTS + 'UserTests.cs', mp=moduled)['full']
    with tempfile.TemporaryDirectory() as tmp:  # Visual Studio saves new files with a BOM
        path = os.path.join(tmp, 'AssemblyInfo.cs')
        with open(path, 'w', encoding='utf-8-sig') as f:
            f.write('[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]\n')
        assert TRIGGER_RE.search(read_text(path))
    # The old text counts: a removed [ModuleInitializer] runs everything, and so does deleting its file.
    no_init = Map({**tree, TESTS + 'Init.cs': 'namespace T;\ninternal static class Init { }\n'}, csproj)
    assert pick(TESTS + 'Init.cs', mp=no_init, old=m)['full']
    assert not pick(TESTS + 'Fakes.cs', old=m)['full']
    without = lambda p: Map({k: v for k, v in tree.items() if k != p}, csproj)
    assert select([('D', TESTS + 'Init.cs', None)], without(TESTS + 'Init.cs'), old=m)['full']
    # A deleted app file keeps its former users; a deleted test file nobody used runs everything.
    assert set(select([('D', PROD + 'B/Other.cs', None)], without(PROD + 'B/Other.cs'), old=m)['files']) == {TESTS + 'OtherTests.cs'} | wiring
    assert select([('D', TESTS + 'UserTests.cs', None)], without(TESTS + 'UserTests.cs'), old=m)['full']
    assert select([('M', TESTS + 'Unused.cs', None)], Map({**tree, TESTS + 'Unused.cs': 'namespace T;\nclass Unused { }\n'}))['full']
    assert pick(PROD + 'A/Core.cs', mp=without(TESTS + 'AppShellCrashHandlingTests.cs'))['full']  # a wiring class renamed away
    FULL_SHARE = 0.7
    scratch_repo_check()
    print('selftest ok')


def scratch_repo_check():
    """--json from a subfolder of a worktree of a scratch repo: the repo root comes from git, uncommitted and untracked
    files count, and the default base is where the branch left origin/main. Then a committed rename of a test file nobody
    uses, which needs the base revision's map from git. Ignores the user's git config."""
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        empty = os.path.join(tmp, 'empty.gitconfig')
        open(empty, 'w').close()
        env = dict(os.environ, GIT_CONFIG_GLOBAL=empty, GIT_CONFIG_NOSYSTEM='1', GIT_AUTHOR_NAME='t', GIT_AUTHOR_EMAIL='t@t',
                   GIT_COMMITTER_NAME='t', GIT_COMMITTER_EMAIL='t@t')
        run = lambda cwd, *args: subprocess.run(args, cwd=cwd, env=env, capture_output=True, text=True, check=True).stdout
        main_dir, wt = os.path.join(tmp, 'repo'), os.path.join(tmp, 'wt')
        facts = ''.join(f'    [Fact]\n    public void F{i}() {{ }}\n' for i in range(5))
        files = {PROD + 'A/Core.cs': 'namespace X;\npublic sealed class Core { }\n',
                 TESTS + 'CoreTests.cs': 'namespace T;\npublic sealed class CoreTests\n{\n    [Fact]\n    public void A() { new Core(); }\n}\n',
                 TESTS + 'BigTests.cs': 'namespace T;\npublic sealed class BigTests\n{\n' + facts + '}\n',
                 'docs/notes.md': 'notes\n'}
        files.update({TESTS + n + '.cs': f'namespace T;\npublic sealed class {n}\n{{\n    [Fact]\n    public void A() {{ }}\n}}\n' for n in WIRING})
        for p, t in files.items():
            os.makedirs(os.path.dirname(os.path.join(main_dir, p)), exist_ok=True)
            with open(os.path.join(main_dir, p), 'w', newline='\n') as f:
                f.write(t)
        run(main_dir, 'git', 'init', '-q', '-b', 'main')
        run(main_dir, 'git', 'add', '.')
        run(main_dir, 'git', 'commit', '-q', '-m', 'base')
        base = run(main_dir, 'git', 'rev-parse', 'HEAD').strip()
        run(main_dir, 'git', 'update-ref', 'refs/remotes/origin/main', base)
        run(main_dir, 'git', 'worktree', 'add', '-q', '-b', 'feature', wt)
        with open(os.path.join(wt, 'docs', 'notes.md'), 'a') as f:
            f.write('more\n')
        run(wt, 'git', 'commit', '-q', '-am', 'docs')
        with open(os.path.join(wt, PROD, 'A', 'Core.cs'), 'a') as f:
            f.write('// uncommitted\n')
        with open(os.path.join(wt, TESTS, 'NewTests.cs'), 'w') as f:
            f.write('namespace T;\npublic sealed class NewTests\n{\n    [Fact]\n    public void A() { }\n}\n')
        out = json.loads(run(os.path.join(wt, PROD, 'A'), sys.executable, os.path.abspath(__file__), '--json'))
        assert out['base'] == base, out
        assert out['changed'] == ['docs/notes.md', TESTS + 'NewTests.cs', PROD + 'A/Core.cs'], out['changed']  # sorted by code point
        assert not out['full'] and out['classes'] == sorted([*WIRING, 'CoreTests', 'NewTests']), out
        assert out['filter'].startswith('FullyQualifiedName~Clicky.Windows.Tests.AppShellClickyAppPartsCoverageTests.|'), out
        run(wt, 'git', 'mv', TESTS + 'BigTests.cs', TESTS + 'HugeTests.cs')
        run(wt, 'git', 'commit', '-q', '-m', 'rename')
        out = json.loads(run(wt, sys.executable, os.path.abspath(__file__), '--json'))
        assert out['full'] and TESTS + 'HugeTests.cs' in out['changed'], out
        assert f'{TESTS}BigTests.cs: test file gone and no other test file used it, so its tests are gone' in out['reasons'], out


def main():
    global REPO
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('files', nargs='*', help='repo paths to treat as changed')
    ap.add_argument('--repo', help='the checkout to read (default: the git work tree of the current folder)')
    ap.add_argument('--base', help='compare the work tree with this commit (default: git merge-base origin/main HEAD)')
    ap.add_argument('--range'); ap.add_argument('--rev')
    ap.add_argument('--depth', type=int, default=2)  # backtest: 2 steps catch every behaviour change seen; -1 = no limit
    ap.add_argument('--json', action='store_true')
    ap.add_argument('--backtest', type=int, metavar='N')
    ap.add_argument('--until', default='HEAD', help='--backtest replays commits up to this one')
    ap.add_argument('--selftest', action='store_true')
    a = ap.parse_args()
    if a.selftest:
        return selftest()
    REPO = a.repo or find_repo()
    if a.backtest:
        commits, rows = backtest(a.backtest, a.until)
        print(f'{len(commits)} commits up to {a.until}')
        print(summarize(rows))
        return
    changes, base, new = changes_from_args(a)
    m = load_map(new)
    try:
        old = load_map(base)
    except subprocess.CalledProcessError:
        old = None
    r = select(changes, m, None if a.depth < 0 else a.depth, old)
    if a.json:
        classes = [] if r['full'] else sorted(c for f in r['files'].values() for c in f)
        print(json.dumps(dict(r, filter=dotnet_filter(r), classes=classes, total_tests=m.total, changed=changed_paths(changes),
                              base=git('rev-parse', base).strip()), indent=1))
    else:
        print(report(r, m, changes))


if __name__ == '__main__':
    main()
