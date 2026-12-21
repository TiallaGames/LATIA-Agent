"""Create/reuse a local-only signing identity without using the login Keychain.
No user password, system trust change or exported private key is retained.
The app's dedicated build credential stays in an owner-only file outside Git.
"""
import hashlib
import json
import os
from pathlib import Path
import secrets
import shlex
import subprocess
import sys
import tempfile

if sys.platform != "darwin":
    raise SystemExit("Local macOS signing requires macOS.")
root = Path.home() / ".local/share/TIALLA/CodeSigning"
root.mkdir(parents=True, exist_ok=True)
root.chmod(0o700)
metadata = root / "local-identity.json"
keychain = root / "llatia-local-signing.keychain-db"
if metadata.exists():
    data = json.loads(metadata.read_text())
    if data.get("keychain") != str(keychain) or not keychain.exists():
        raise SystemExit("Existing local signing metadata needs repair; it was not overwritten.")
    print("Reusing the existing local signing identity:", data["sha1"])
    raise SystemExit(0)
if keychain.exists():
    raise SystemExit("An incomplete build keychain exists; it was not overwritten.")
original = shlex.split(subprocess.check_output(["/usr/bin/security", "list-keychains", "-d", "user"], text=True))
old_umask = os.umask(0o077)
try:
    with tempfile.TemporaryDirectory(prefix="llatia-signing-") as temporary:
        directory = Path(temporary)
        key, certificate, bundle = [directory / name for name in ("identity.key", "identity.crt", "identity.p12")]
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:3072", "-nodes", "-sha256", "-days", "3650",
            "-subj", "/CN=LLATIA Local Build Identity/O=TIALLA Local Development",
            "-addext", "basicConstraints=critical,CA:FALSE", "-addext", "keyUsage=critical,digitalSignature",
            "-addext", "extendedKeyUsage=critical,codeSigning", "-keyout", str(key), "-out", str(certificate)],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        password, export_password = secrets.token_hex(32), secrets.token_hex(32)
        subprocess.run(["openssl", "pkcs12", "-export", "-legacy", "-inkey", str(key), "-in", str(certificate),
            "-name", "LLATIA Local Build Identity", "-out", str(bundle), "-passout", "stdin"],
            input=(export_password + "\n").encode(), check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        commands = [f'create-keychain -p "{password}" "{keychain}"', f'set-keychain-settings -lut 600 "{keychain}"',
            f'unlock-keychain -p "{password}" "{keychain}"',
            f'import "{bundle}" -k "{keychain}" -P "{export_password}" -T /usr/bin/codesign',
            f'set-key-partition-list -S apple-tool:,apple: -s -k "{password}" "{keychain}"']
        subprocess.run(["/usr/bin/security", "-i"], input=("\n".join(commands) + "\n").encode(),
            check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        der = subprocess.check_output(["openssl", "x509", "-in", str(certificate), "-outform", "DER"])
        identity = hashlib.sha1(der).hexdigest().upper()
        probe = subprocess.run(["/usr/bin/security", "find-certificate", "-c", "LLATIA Local Build Identity", str(keychain)],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if probe.returncode:
            raise SystemExit("Local identity setup failed; no user credentials were accessed.")
        credential = root / "build-keychain.pass"
        credential.write_text(password)
        credential.chmod(0o600)
        keychain.chmod(0o600)
        metadata.write_text(json.dumps({"name": "LLATIA Local Build Identity", "sha1": identity,
            "keychain": str(keychain), "passwordFile": str(credential)}, indent=2) + "\n")
        metadata.chmod(0o600)
        print("Created local signing identity:", identity)
finally:
    subprocess.run(["/usr/bin/security", "list-keychains", "-d", "user", "-s", *original],
        check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(["/usr/bin/security", "lock-keychain", str(keychain)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    os.umask(old_umask)
