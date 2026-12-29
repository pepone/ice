#!/usr/bin/env python3
# Copyright (c) ZeroC, Inc.
"""Runs ../bench.py with the languages.json and workloads.json of this directory. Takes the options of bench.py."""

import pathlib
import sys

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import bench  # noqa: E402

bench.PERF = HERE
sys.exit(bench.main())
