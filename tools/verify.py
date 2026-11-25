#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Static lexical and decoupling verifier for the standalone NCMDownloader Unity plugin."""

from __future__ import annotations

import os
import re
from typing import List

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PKG_DIR = os.path.join(ROOT, "unity", "Assets", "NCMDownloader")


def read_text(path: str) -> str:
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        return f.read()


def iter_cs_files(folder: str) -> List[str]:
    out: List[str] = []
    for dp, _, fns in os.walk(folder):
        for fn in sorted(fns):
            if fn.endswith(".cs"):
                out.append(os.path.join(dp, fn))
    return out


def scan_cs_lexical(path: str) -> str | None:
    s = read_text(path)
    i, n, line, state = 0, len(s), 1, "code"
    braces, parens = [], []
    while i < n:
        c = s[i]
        if state == "code":
            if c == "/" and i + 1 < n and s[i + 1] == "/":
                state = "line"; i += 2; continue
            if c == "/" and i + 1 < n and s[i + 1] == "*":
                state = "block"; i += 2; continue
            if c == "@" and i + 1 < n and s[i + 1] == '"':
                state = "verbatim"; i += 2; continue
            if c == '"':
                state = "str"; i += 1; continue
            if c == "'":
                state = "chr"; i += 1; continue
            if c == "{": braces.append(line)
            elif c == "}":
                if not braces: return f"line {line}: unmatched '}}'"
                braces.pop()
            elif c == "(": parens.append(line)
            elif c == ")":
                if not parens: return f"line {line}: unmatched ')'"
                parens.pop()
        elif state == "line":
            if c == "\n": state = "code"
        elif state == "block":
            if c == "*" and i + 1 < n and s[i + 1] == "/":
                state = "code"; i += 2; continue
        elif state == "str":
            if c == "\\": i += 2; continue
            if c == '"': state = "code"
            elif c == "\n": return f"line {line}: unterminated string"
        elif state == "verbatim":
            if c == '"' and i + 1 < n and s[i + 1] == '"': i += 2; continue
            if c == '"': state = "code"
        elif state == "chr":
            if c == "\\": i += 2; continue
            if c == "'": state = "code"
            elif c == "\n": return f"line {line}: unterminated char"
        if c == "\n": line += 1
        i += 1
    if state not in ("code", "line"):
        return f"EOF in state {state}"
    if braces:
        return f"unclosed '{{' at line {braces[0]}"
    if parens:
        return f"unclosed '(' at line {parens[0]}"
    return None


def main() -> int:
    errors: List[str] = []
    cs_files = iter_cs_files(PKG_DIR)
    for p in cs_files:
        rel = os.path.relpath(p, ROOT)
        err = scan_cs_lexical(p)
        if err:
            errors.append(f"[LEXICAL] {rel}: {err}")

        txt = read_text(p)
        if re.search(r'\busing\s+(UNMSV|VAMS)\s*;', txt):
            errors.append(f"[COUPLING] {rel} must remain independent (found 'using UNMSV/VAMS;')")
        if re.search(r'\bNewtonsoft\b', txt):
            errors.append(f"[DEPENDENCY] {rel} must not depend on Newtonsoft.Json")

    print(f"NCMDownloader Verify: {len(cs_files)} C# files")
    for e in errors:
        print("ERROR:", e)
    if errors:
        print(f"FAILED with {len(errors)} error(s).")
        return 1
    print("PASSED (0 errors).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
