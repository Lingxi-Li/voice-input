# MIT License
#
# Copyright (c) 2026 Haujet Zhao
# Ported and trimmed from CapsWriter-Offline (commit 124aa3f).
"""Regex-based exact rule substitution with upfront compilation and validation."""

from __future__ import annotations

import logging
import re
from threading import Lock
from typing import Dict

logger = logging.getLogger(__name__)


def _validate_replacement_template(compiled: re.Pattern[str], replacement: str) -> None:
    """Validate regex replacement escapes and group references before activating a rule."""
    i = 0
    n = len(replacement)
    while i < n:
        ch = replacement[i]
        if ch != "\\":
            i += 1
            continue
        if i + 1 >= n:
            raise ValueError("Invalid regex replacement: trailing backslash")
        nxt = replacement[i + 1]
        if nxt == "g":
            if i + 2 >= n or replacement[i + 2] != "<":
                raise ValueError("Invalid regex replacement: expected '<' after \\g")
            close_idx = replacement.find(">", i + 3)
            if close_idx == -1:
                raise ValueError("Invalid regex replacement: unterminated \\g<...> group reference")
            ref = replacement[i + 3 : close_idx]
            if not ref:
                raise ValueError("Invalid regex replacement: empty \\g<> group reference")
            if ref.isdigit():
                group_num = int(ref)
                if group_num > compiled.groups:
                    raise ValueError(f"Invalid regex replacement: group {group_num} out of range")
            elif ref.isidentifier():
                if ref not in compiled.groupindex:
                    raise ValueError(f"Invalid regex replacement: unknown named group {ref!r}")
            else:
                raise ValueError(f"Invalid regex replacement: bad group reference {ref!r}")
            i = close_idx + 1
            continue
        if nxt.isdigit():
            j = i + 1
            while j < n and j < i + 4 and replacement[j].isdigit():
                j += 1
            digits = replacement[i + 1 : j]
            if digits[0] != "0" and len(digits) <= 2:
                group_num = int(digits)
                if group_num > compiled.groups:
                    raise ValueError(f"Invalid regex replacement: group {group_num} out of range")
            i = j
            continue
        i += 2


class RuleCorrector:
    """Applies ordered regular expression substitution rules from hot-rule.txt."""

    def __init__(self) -> None:
        self.patterns: Dict[str, str] = {}
        self._compiled: list[tuple[re.Pattern[str], str]] = []
        self._lock = Lock()

    @staticmethod
    def parse_and_compile(
        rule_text: str,
        *,
        strict: bool = True,
    ) -> tuple[Dict[str, str], list[tuple[re.Pattern[str], str]]]:
        """Parse, compile, and validate all regex rules without mutating active state."""
        new_patterns: dict[str, str] = {}
        new_compiled: list[tuple[re.Pattern[str], str]] = []

        for line_no, line in enumerate(rule_text.splitlines(), start=1):
            if not line.strip() or line.lstrip().startswith("#"):
                continue
            if " = " in line:
                parts = line.split(" = ")
            else:
                stripped_right = line.rstrip()
                if stripped_right.endswith(" =") or stripped_right.endswith("\t="):
                    parts = [stripped_right[:-1].rstrip(), ""]
                else:
                    parts = [line]
            if len(parts) != 2 or not parts[0].strip():
                if strict:
                    raise ValueError(f"Invalid rule syntax on line {line_no}: expected '<pattern> = <replacement>'")
                continue

            pattern = parts[0].strip()
            replacement = parts[1].strip().replace(r"\s", " ")
            try:
                compiled = re.compile(pattern)
                _validate_replacement_template(compiled, replacement)
                compiled.sub(replacement, "")
            except (re.error, IndexError, ValueError) as exc:
                if strict:
                    raise ValueError(f"Invalid regex rule on line {line_no}: {exc}") from exc
                logger.warning("Skipping invalid regex rule on line %d (%s)", line_no, type(exc).__name__)
                continue

            new_patterns[pattern] = replacement
            new_compiled.append((compiled, replacement))

        return new_patterns, new_compiled

    def apply_compiled(self, patterns: Dict[str, str], compiled: list[tuple[re.Pattern[str], str]]) -> int:
        """Atomically swap pre-validated rules into this corrector."""
        with self._lock:
            self.patterns = patterns
            self._compiled = compiled
        logger.info("Loaded %d regex replacement rules", len(patterns))
        return len(patterns)

    def update_rules(self, rule_text: str, *, strict: bool = True) -> int:
        """Compile, validate, and atomically reload regex rules (preserving prior rules on error)."""
        new_patterns, new_compiled = self.parse_and_compile(rule_text, strict=strict)
        return self.apply_compiled(new_patterns, new_compiled)

    def substitute(self, text: str) -> str:
        """Apply all loaded regex rules in declaration order."""
        if not text:
            return text

        with self._lock:
            compiled_rules = list(self._compiled)

        if not compiled_rules:
            return text

        result = text
        for compiled, replacement in compiled_rules:
            try:
                result = compiled.sub(replacement, result)
            except (re.error, IndexError) as exc:
                logger.warning("Regex rule substitution failed (%s)", type(exc).__name__)
        return result
