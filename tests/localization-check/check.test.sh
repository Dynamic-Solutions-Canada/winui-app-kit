#!/usr/bin/env bash
# Checks which keys scripts/check-localization.py, the catalog check apps run in validate, counts as used,
# with Python's standard unittest. See README.md beside this file.
set -euo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
python3 -I "$here/test_key_detection.py" -v
