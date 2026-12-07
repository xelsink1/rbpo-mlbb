from pathlib import Path
import os
import shutil
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]
output = root / 'artifacts'
output.mkdir(exist_ok=True)
snapshot = Path(tempfile.mkdtemp(prefix='publishable-', dir=output))
files = subprocess.check_output(
    ['git', 'ls-files', '--cached', '--others', '--exclude-standard', '-z'], cwd=root)
for name in files.split(b'\0'):
    if not name:
        continue
    relative = Path(os.fsdecode(name))
    source = root / relative
    if not source.is_file() or source.is_symlink():
        continue
    target = snapshot / relative
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source, target)
print(snapshot)
