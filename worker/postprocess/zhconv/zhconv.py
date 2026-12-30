# MIT License
#
# Copyright (c) 2026 Haujet Zhao (CapsWriter-Offline port, commit 124aa3f)
# Original zhconv library: https://github.com/gumblex/zhconv (MIT License)
"""Chinese Simplified/Traditional conversion module."""

from __future__ import annotations

import json
from pathlib import Path

__version__ = "1.4.3"

Locales: dict[str, tuple[str, ...]] = {
    "zh-cn": ("zh-cn", "zh-hans", "zh-sg", "zh"),
    "zh-hk": ("zh-hk", "zh-hant", "zh-tw", "zh"),
    "zh-tw": ("zh-tw", "zh-hant", "zh-hk", "zh"),
    "zh-sg": ("zh-sg", "zh-hans", "zh-cn", "zh"),
    "zh-my": ("zh-my", "zh-sg", "zh-hans", "zh-cn", "zh"),
    "zh-mo": ("zh-mo", "zh-hk", "zh-hant", "zh-tw", "zh"),
    "zh-hant": ("zh-hant", "zh-tw", "zh-hk", "zh"),
    "zh-hans": ("zh-hans", "zh-cn", "zh-sg", "zh"),
    "zh": ("zh",),
}

_DEFAULT_DICT = "zhcdict.json"

zhcdicts: dict | None = None
dict_zhcn: dict[str, str] | None = None
dict_zhsg: dict[str, str] | None = None
dict_zhtw: dict[str, str] | None = None
dict_zhhk: dict[str, str] | None = None
pfsdict: dict[str, frozenset[str]] = {}


def loaddict(filename: str = _DEFAULT_DICT) -> None:
    """Load the MediaWiki conversion dictionary JSON into memory."""
    global zhcdicts
    if zhcdicts is not None:
        return
    if filename == _DEFAULT_DICT:
        resource_path = Path(__file__).parent / filename
        with open(resource_path, "rb") as f:
            zhcdicts = json.loads(f.read().decode("utf-8"))
    else:
        with open(filename, "rb") as f:
            zhcdicts = json.loads(f.read().decode("utf-8"))
    assert zhcdicts is not None
    zhcdicts["SIMPONLY"] = frozenset(zhcdicts["SIMPONLY"])
    zhcdicts["TRADONLY"] = frozenset(zhcdicts["TRADONLY"])


def getpfset(convdict: dict[str, str]) -> frozenset[str]:
    pfset: list[str] = []
    for word in convdict:
        for ch in range(len(word)):
            pfset.append(word[: ch + 1])
    return frozenset(pfset)


def getdict(locale: str) -> dict[str, str]:
    """Return (and cache) the conversion mapping for a given locale."""
    global dict_zhcn, dict_zhsg, dict_zhtw, dict_zhhk
    if zhcdicts is None:
        loaddict(_DEFAULT_DICT)
    assert zhcdicts is not None

    if locale == "zh-cn":
        if dict_zhcn is None:
            dict_zhcn = zhcdicts["zh2Hans"].copy()
            dict_zhcn.update(zhcdicts["zh2CN"])
        got = dict_zhcn
    elif locale == "zh-tw":
        if dict_zhtw is None:
            dict_zhtw = zhcdicts["zh2Hant"].copy()
            dict_zhtw.update(zhcdicts["zh2TW"])
        got = dict_zhtw
    elif locale in ("zh-hk", "zh-mo"):
        if dict_zhhk is None:
            dict_zhhk = zhcdicts["zh2Hant"].copy()
            dict_zhhk.update(zhcdicts["zh2HK"])
        got = dict_zhhk
    elif locale in ("zh-sg", "zh-my"):
        if dict_zhsg is None:
            dict_zhsg = zhcdicts["zh2Hans"].copy()
            dict_zhsg.update(zhcdicts["zh2SG"])
        got = dict_zhsg
    elif locale == "zh-hans":
        got = zhcdicts["zh2Hans"]
    elif locale == "zh-hant":
        got = zhcdicts["zh2Hant"]
    else:
        got = {}

    if locale not in pfsdict:
        pfsdict[locale] = getpfset(got)
    return got


def convert(s: str, locale: str, update: dict[str, str] | None = None) -> str:
    """Convert Chinese text to the target locale using maximal forward matching."""
    if locale == "zh" or locale not in Locales:
        return s
    zhdict = getdict(locale)
    pfset = pfsdict[locale]
    newset: set[str] = set()
    if update:
        for word in update:
            for ch in range(len(word)):
                newset.add(word[: ch + 1])

    out: list[str] = []
    n = len(s)
    pos = 0
    while pos < n:
        i = pos
        frag = s[pos]
        maxword: str | None = None
        maxpos = 0
        while i < n and (frag in pfset or frag in newset):
            if update and frag in update:
                maxword = update[frag]
                maxpos = i
            elif frag in zhdict:
                maxword = zhdict[frag]
                maxpos = i
            i += 1
            frag = s[pos : i + 1]
        if maxword is None:
            maxword = s[pos]
            pos += 1
        else:
            pos = maxpos + 1
        out.append(maxword)
    return "".join(out)
