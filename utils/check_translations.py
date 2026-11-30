#!/usr/bin/env python3
"""
Translation report for DS4Windows (read-only).

Usage:  python utils/check_translations.py [culture]      (default culture: pt-BR)

Reports:
  1. Coverage of the culture vs the English base (Translations/Strings.resx).
  2. Keys used in XAML ({lex:Loc ...}) and C# (Translations.Strings.X, Loc.Get/Format,
     new LocText("key", ...)) that are missing from the base  -> shows as the key name.
  3. Keys used that have no translation in the culture        -> shows in English.
  4. Placeholder mismatches ({0}, {1:F1}...) between English and the culture
     -> string.Format would fall back / break at runtime.
  5. Literal (untranslatable) texts left in XAML, per file.
Exit code 1 when (2) or (4) is not empty, so it can gate a build.
"""
import glob
import os
import re
import sys
from xml.etree import ElementTree as ET

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
APP = os.path.join(ROOT, "DS4Windows")
TR = os.path.join(APP, "Translations")

# Texts that are names, not words (left as literals on purpose).
KEEP_LITERALS = {"Mouse Aim", "Mouse Aim Lab", "DS4Windows"}

PLACEHOLDER = re.compile(r"\{(\d+)(?:[,:][^}]*)?\}")
XAML_ATTR = re.compile(r'\b(Text|Content|Header|ToolTip|Title)="([^"{][^"]*)"')
USE_PATTERNS = [
    re.compile(r"lex:Loc\s+(?:Key=)?([A-Za-z0-9_.]+)(?![=:A-Za-z0-9_.])"),
    re.compile(r"Translations\.Strings\.(?!ResourceManager\b|Culture\b)([A-Za-z0-9_]+)"),
    re.compile(r'\bLoc\.(?:Get|Format)\(\s*"([^"]+)"'),
    re.compile(r'new\s+LocText\(\s*"([^"]+)"'),
]


def load_resx(path):
    if not os.path.exists(path):
        return {}
    out = {}
    for data in ET.parse(path).getroot().findall("data"):
        if data.get("type") or data.get("mimetype"):
            continue
        value = data.find("value")
        out[data.get("name")] = value.text or "" if value is not None else ""
    return out


def placeholders(text):
    return sorted(set(PLACEHOLDER.findall(text or "")))


def source_files(pattern):
    for path in glob.glob(os.path.join(APP, pattern), recursive=True):
        rel = os.path.relpath(path, APP)
        if rel.startswith(("obj" + os.sep, "bin" + os.sep)) or ".bak" in rel:
            continue
        yield path


def main():
    culture = sys.argv[1] if len(sys.argv) > 1 else "pt-BR"
    base = load_resx(os.path.join(TR, "Strings.resx"))
    loc = load_resx(os.path.join(TR, f"Strings.{culture}.resx"))

    used = {}
    for path in list(source_files("**/*.xaml")) + list(source_files("**/*.cs")):
        text = open(path, encoding="utf-8-sig", errors="ignore").read()
        if path.endswith(".xaml"):
            text = re.sub(r"<!--.*?-->", "", text, flags=re.S)  # commented-out markup is not shown
        for pat in USE_PATTERNS:
            for key in pat.findall(text):
                used.setdefault(key, os.path.relpath(path, APP))

    missing_base = sorted(k for k in used if k not in base)
    missing_loc = sorted(k for k in used if k in base and k not in loc)
    bad_ph = sorted(k for k in loc if k in base and placeholders(base[k]) != placeholders(loc[k]))

    print(f"== Coverage {culture}: {len(loc)}/{len(base)} keys ({100 * len(loc) // max(1, len(base))}%)")
    print(f"== Keys used in code/XAML: {len(used)}")

    print(f"\n== Used but MISSING in Strings.resx (shows the raw key): {len(missing_base)}")
    for k in missing_base:
        print(f"   {k}   ({used[k]})")

    print(f"\n== Used but not translated to {culture} (shows English): {len(missing_loc)}")
    for k in missing_loc[:400]:
        print(f"   {k}")

    print(f"\n== Placeholder mismatch English vs {culture}: {len(bad_ph)}")
    for k in bad_ph:
        print(f"   {k}: en={placeholders(base[k])} {culture}={placeholders(loc[k])}")

    print("\n== Literal texts left in XAML (not translatable):")
    total = 0
    for path in sorted(source_files("**/*.xaml")):
        text = open(path, encoding="utf-8-sig", errors="ignore").read()
        n = sum(1 for m in XAML_ATTR.finditer(text)
                if re.search("[A-Za-z]{2}", m.group(2)) and m.group(2) not in KEEP_LITERALS)
        if n:
            total += n
            print(f"   {n:4}  {os.path.relpath(path, APP)}")
    print(f"   {total:4}  total")

    return 1 if (missing_base or bad_ph) else 0


if __name__ == "__main__":
    sys.exit(main())
