# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = Path(__file__).parent.resolve()


class TestStorage(unittest.TestCase):
    def test_storage_boot(self):
        # Card, FAT, missing path and bad header handling of the DS storage backend.
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)/('storage.exe' if sys.platform == 'win32' else 'storage')
            cc = shutil.which('cc') or shutil.which('clang') or 'cc'
            subprocess.run([cc, '-Wall', '-Wextra', '-Werror', HERE/'storage.c', '-o', path], check=True)
            subprocess.run([path], check=True, stdout=subprocess.PIPE)


if __name__ == '__main__':
    unittest.main()
