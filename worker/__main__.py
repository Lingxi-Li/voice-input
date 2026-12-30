"""CLI entrypoint for the voice-input Python ASR worker."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from .config import load_config
from .logging_setup import setup_logging
from .runtime import run_worker


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="python -m worker",
        description="Run the voice-input local Qwen3-ASR Named Pipe worker.",
    )
    parser.add_argument(
        "--pipe",
        required=True,
        help="Local Windows Named Pipe name or full \\\\.\\pipe\\<name> path.",
    )
    parser.add_argument(
        "--config",
        default="config.json",
        help="Path to config.json (default: config.json).",
    )
    parser.add_argument(
        "--connect-timeout",
        type=float,
        default=15.0,
        help="Seconds to wait when connecting to the front-end Named Pipe server.",
    )
    parser.add_argument(
        "--no-file-log",
        action="store_true",
        help="Disable file logging (log to stderr only).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    config = load_config(Path(args.config))
    setup_logging(
        level=config.logging.level,
        log_dir=None if args.no_file_log else config.logging.dir,
        to_stderr=True,
    )
    return run_worker(
        pipe_name=args.pipe,
        config=config,
        connect_timeout_sec=args.connect_timeout,
    )


if __name__ == "__main__":
    sys.exit(main())
