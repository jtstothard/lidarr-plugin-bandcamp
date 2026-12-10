#!/usr/bin/env python3
"""Exercise publication's byte/coverage verifier with the actual checked package."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

from run import HERE

package, receipt_path = map(Path, sys.argv[1:])
receipt = json.loads(receipt_path.read_text())


def probe(package, receipt_path, expected, *twins):
    result = subprocess.run([sys.executable, str(HERE / 'verify_distribution.py'), str(package), str(receipt_path), *map(str, twins)], capture_output=True, text=True)
    if (result.returncode == 0) != expected:
        raise RuntimeError(result.stdout + result.stderr)


probe(package, receipt_path, True)
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    changed = root / 'changed.zip'
    changed.write_bytes(package.read_bytes() + b'changed after compatibility gate')
    probe(changed, receipt_path, False)
    for field, value in [('passed', False), ('results', receipt['results'][:-1]), ('scans', [])]:
        bad = {**receipt, field: value}
        path = root / (field + '.json')
        path.write_text(json.dumps(bad))
        probe(package, path, False)
    # The net10.0 twin must carry exactly the gated DLL.
    with zipfile.ZipFile(package) as archive:
        dll = archive.read('Lidarr.Plugin.Bandcamp.dll')
    for name, entries in [('twin.zip', {'Lidarr.Plugin.Bandcamp.dll': dll}),
                          ('changed-dll.zip', {'Lidarr.Plugin.Bandcamp.dll': dll + b'changed'}),
                          ('extra-entry.zip', {'Lidarr.Plugin.Bandcamp.dll': dll, 'extra.dll': b'x'})]:
        twin = root / name
        with zipfile.ZipFile(twin, 'w') as archive:
            for entry, content in entries.items():
                archive.writestr(entry, content)
        probe(package, receipt_path, name == 'twin.zip', twin)
print('Original distribution and net10.0 twin verified; changed ZIP, failed gate, incomplete behavior, missing scans, changed twin DLL and extra twin entry rejected.')
