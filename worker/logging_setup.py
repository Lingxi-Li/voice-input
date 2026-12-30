"""Privacy-preserving logging configuration for the voice-input worker.

Dictated text must never be emitted to any log record at any level.
"""

from __future__ import annotations

import logging
from logging.handlers import RotatingFileHandler
from pathlib import Path


def setup_logging(level: str = "INFO", log_dir: Path | None = None, *, to_stderr: bool = True) -> logging.Logger:
    """Configure root worker logging with INFO default and optional rotating file output."""
    numeric_level = getattr(logging, level.upper(), logging.INFO)
    root = logging.getLogger("worker")
    root.setLevel(numeric_level)
    root.propagate = False

    # Clear existing handlers to allow safe reconfiguration in tests.
    for handler in list(root.handlers):
        root.removeHandler(handler)
        try:
            handler.close()
        except Exception:
            pass

    formatter = logging.Formatter(
        fmt="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
        datefmt="%Y-%m-%d %H:%M:%S",
    )

    if to_stderr:
        stream_handler = logging.StreamHandler()
        stream_handler.setLevel(numeric_level)
        stream_handler.setFormatter(formatter)
        root.addHandler(stream_handler)

    if log_dir is not None:
        log_dir.mkdir(parents=True, exist_ok=True)
        file_handler = RotatingFileHandler(
            log_dir / "worker.log",
            maxBytes=5 * 1024 * 1024,
            backupCount=3,
            encoding="utf-8",
        )
        file_handler.setLevel(numeric_level)
        file_handler.setFormatter(formatter)
        root.addHandler(file_handler)

    return root
