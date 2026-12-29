"""Execute the real PowerShell entrypoint against in-memory release metadata and a fake installer."""
import hashlib
import os
from pathlib import Path
import subprocess
import zipfile

from sandbox import Sandboxed

SCRIPT = Path(__file__).resolve().parents[1] / "scripts/bootstrap.ps1"
MOCK = r"""
$ErrorActionPreference = 'Stop'
function Invoke-RestMethod($Uri) {
    if (-not $Uri.EndsWith($env:Endpoint)) { throw 'wrong release' }
    @{assets = @(
        @{name='emuwarden-1.0.zip'; browser_download_url='archive'},
        @{name='emuwarden-1.0.zip.sha256'; browser_download_url='digest'}
    )}
}
function Invoke-WebRequest([switch]$UseBasicParsing, $Uri, $OutFile) {
    Copy-Item -LiteralPath (Join-Path $env:TEMP $Uri) -Destination $OutFile
}
& ([scriptblock]::Create([IO.File]::ReadAllText($env:Bootstrap))) -Version $env:Tag
"""


class Bootstrap(Sandboxed):
    def test_checksum_before_install(self):
        archive = self.box / "archive"
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr("install.cmd", '@echo ok>"%TEMP%\\ran"\r\n')
        digest = hashlib.sha256(archive.read_bytes()).hexdigest()
        wrong = digest[:-1] + ("0" if digest[-1] != "0" else "1")
        for tag, record, expected in (
                ("latest", wrong, "SHA-256 mismatch"),
                ("latest", digest + "  other.zip", "Invalid SHA-256"),
                ("latest", digest[:63], "Invalid SHA-256"),
                ("v1.0", digest + "  emuwarden-1.0.zip", ""),
                ("latest", digest.upper(), "")):
            with self.subTest(record=record):
                (self.box / "digest").write_text(record)
                marker = self.box / "ran"
                marker.unlink(missing_ok=True)
                env = dict(os.environ, TEMP=str(self.box), TMP=str(self.box), Bootstrap=str(SCRIPT),
                           Tag=tag, Endpoint="latest" if tag == "latest" else "tags/v1.0")
                result = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", MOCK],
                                        env=env, capture_output=True, timeout=30, cwd=self.box)
                self.assertEqual(marker.exists(), not expected, result.stderr)
                self.assertEqual(result.returncode == 0, not expected, result.stderr)
                self.assertIn(expected.encode(), result.stderr)
                self.assertFalse(list(self.box.glob("emuwarden-*")))
