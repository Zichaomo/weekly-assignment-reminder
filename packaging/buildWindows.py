"""Build an offline Windows x64 installer using pinned, local build inputs."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
from urllib.parse import urlsplit
import uuid
import zipfile

BUILD = Path(__file__).resolve().parent
ROOT = BUILD.parent
PYTHON_VERSION = "3.14.11"
PYTHON_SHA256 = "8a4fa1ea5416120d30b6488ac4757cd0ccca3f132e3b7da22d696ccad30090ae"
EXE = "HomeworkReminder.Desktop.exe"
UPDATE_WORKER = "HomeworkReminder.UpdateWorker.exe"
PACK_ID = "BUCTHomeworkReminder.Desktop"
REQUIREMENTS = BUILD / "requirements-win-x64.txt"
PYTHON_SEARCH_PATH = ".\nDLLs\nLib\nLib\\site-packages\n..\\current\\data\n..\\data\n"


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def python_runtime_id():
    requirements = REQUIREMENTS.read_text(encoding="utf-8")
    return hashlib.sha256(f"{PYTHON_SHA256}\n{PYTHON_SEARCH_PATH}\n{requirements}".encode("utf-8")).hexdigest()


def runtime_manifest(version, *, update_only):
    return {"version": version, "architecture": "win-x64", "python": PYTHON_VERSION,
            "python_layout": "shared" if update_only else "embedded", "python_runtime_id": python_runtime_id()}


def update_configuration(feed, public_key):
    if feed is None and public_key is None:
        return {}
    if not feed or not public_key:
        raise ValueError("Specify the HTTPS update feed and public key together.")
    endpoint = urlsplit(feed)
    if (endpoint.scheme != "https" or not endpoint.hostname or endpoint.username is not None
            or endpoint.query or endpoint.fragment or not endpoint.path.endswith("/")
            or any(ch.isspace() or ch in "\\?#" for ch in feed)):
        raise ValueError("Use a fixed HTTPS directory URL ending in /, without credentials, query or fragment.")
    endpoint.port
    if public_key.stat().st_size > 8192:
        raise ValueError("The update public key file is too large.")
    pem = public_key.read_text(encoding="ascii")
    if not re.fullmatch(r"-----BEGIN PUBLIC KEY-----\n[A-Za-z0-9+/=\n]+\n-----END PUBLIC KEY-----\s*", pem):
        raise ValueError("Use an RSA SubjectPublicKeyInfo PUBLIC KEY PEM for the update publisher.")
    return {"update_feed": feed, "update_public_key": pem}


def copy_backend(payload):
    source_root = (ROOT / "data").resolve()
    target_root = payload / "data"
    for entry in json.loads((BUILD / "backend-files.json").read_text(encoding="utf-8")):
        source_path = (source_root / entry).resolve(strict=True)
        target = target_root / source_path.relative_to(source_root)
        if source_path != source_root / entry or source_path.suffix not in {".py", ".js", ".css", ".html"}:
            raise ValueError(f"Unsafe backend manifest entry: {entry}")
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source_path, target)


def copy_python(payload, archive, wheels):
    if digest(archive) != PYTHON_SHA256:
        raise ValueError(f"python.{PYTHON_VERSION}.nupkg SHA-256 mismatch")
    runtime = payload / "python"
    with zipfile.ZipFile(archive) as package:
        for member in package.infolist():
            source = Path(member.filename)
            if member.is_dir() or not source.parts or source.parts[0] != "tools":
                continue
            relative = Path(*source.parts[1:])
            if relative.parts[0] in {"include", "libs"} or relative.parts[:2] == ("Lib", "site-packages"):
                continue
            target = runtime / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            with package.open(member) as data, target.open("wb") as stream:
                shutil.copyfileobj(data, stream)
    (runtime / "python314._pth").write_text(PYTHON_SEARCH_PATH, encoding="ascii")
    (runtime / "python-runtime.id").write_text(python_runtime_id(), encoding="ascii")
    run([sys.executable, "-B", "-m", "pip", "--isolated", "install", "--disable-pip-version-check",
         "--require-hashes", "--only-binary=:all:", "--no-deps", "--no-index", "--find-links", wheels,
         "--no-compile", "--target", runtime / "Lib" / "site-packages", "-r", REQUIREMENTS], 100)
    run([runtime / "python.exe", "-B", "-c",
         "import sys, pathlib, sqlite3, playwright.sync_api, PIL.Image, greenlet, runtime_paths; "
         f"assert sys.version.split()[0] == '{PYTHON_VERSION}'; "
         "assert pathlib.Path(playwright.sync_api.__file__).is_relative_to(pathlib.Path(sys.executable).parent)"], 20)
    if not (runtime / "pythonw.exe").is_file():
        raise ValueError("The official Windows distribution is missing pythonw.exe")


def run(args, timeout, env=None):
    subprocess.run(list(map(str, args)), cwd=ROOT, env=env, check=True, timeout=timeout)


def publish_release(packed, output, *, require_msi=False, update_only=False):
    files = sorted(path for path in packed.iterdir() if path.is_file())
    if update_only:
        files = [path for path in files if path.name in ("releases.win.json", f"{PACK_ID}-{output.name}-full.nupkg")]
        if not any(path.suffix == ".nupkg" for path in files):
            raise RuntimeError("Velopack did not produce a complete app update package")
    elif not any(path.name == f"{PACK_ID}-win-Setup.exe" for path in files):
        raise RuntimeError("Velopack did not produce a Windows installer")
    if require_msi and not any(path.suffix == ".msi" for path in files):
        raise RuntimeError("Velopack did not produce an MSI installer")
    if output.exists():
        raise FileExistsError(output)

    # Velopack can move files from its private build directory, preserving its
    # Windows ACL. Fresh files inherit permissions from the release directory.
    staging = output.with_name(f".{output.name}-{uuid.uuid4().hex}")
    staging.mkdir(parents=True)
    for path in files:
        shutil.copyfile(path, staging / path.name)
    assets = [staging / path.name for path in files if path.suffix in {".exe", ".nupkg", ".zip", ".msi"}]
    (staging / "SHA256SUMS.txt").write_text(
        "".join(f"{digest(path)}  {path.name}\n" for path in assets), encoding="ascii")
    staging.rename(output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", type=Path, required=True)
    parser.add_argument("--vpk", type=Path, required=True)
    parser.add_argument("--python-archive", type=Path)
    parser.add_argument("--wheels", type=Path)
    parser.add_argument("--update-only", action="store_true", help="Build an application update using the installed Python runtime.")
    parser.add_argument("--nuget-source", action="append", default=[])
    parser.add_argument("--version", required=True)
    parser.add_argument("--update-feed", help="Fixed HTTPS update feed directory, ending in /.")
    parser.add_argument("--update-public-key", type=Path, help="Publisher's RSA PUBLIC KEY PEM.")
    parser.add_argument("--per-user-msi", action="store_true", help="Also build a per-user Windows Installer package.")
    args = parser.parse_args()
    if os.name != "nt" or sys.version_info[:2] != (3, 14) or struct.calcsize("P") != 8:
        parser.error("Build using Windows x64 Python 3.14.")
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?", args.version):
        parser.error("Provide a SemVer version without build metadata.")
    if args.update_only and args.per_user_msi:
        parser.error("The MSI contains the offline runtime. Build it separately from the app update.")
    if not args.update_only and (args.python_archive is None or args.wheels is None):
        parser.error("The offline installer requires --python-archive and --wheels.")
    try:
        update = update_configuration(args.update_feed, args.update_public_key)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    for field in ("dotnet", "vpk", "python_archive", "wheels"):
        if path := getattr(args, field):
            setattr(args, field, path.resolve(strict=True))

    releases = BUILD / "releases"
    output = (releases / "updates" if args.update_only else releases) / args.version
    if output.exists():
        parser.error(f"Release output already exists at {output}. Choose a new version.")
    work = BUILD / ".work"
    work.mkdir(exist_ok=True)
    payload = Path(tempfile.mkdtemp(prefix="payload-", dir=work))
    scratch = Path(tempfile.mkdtemp(prefix="tool-", dir=work))
    env = dict(os.environ, DOTNET_ROOT=str(args.dotnet.parent), DOTNET_ROOT_X64=str(args.dotnet.parent),
               TEMP=str(scratch), TMP=str(scratch), DOTNET_GENERATE_ASPNET_CERTIFICATE="false")
    publish = ["-c", "Release", "-r", "win-x64", "--self-contained", "true", "--nologo",
               "-p:NuGetAudit=false", "-p:UseSharedCompilation=false", f"-p:Version={args.version}"]
    for source in args.nuget_source:
        publish.extend(("--source", source))
    run([args.dotnet, "publish", ROOT / "desktop" / "HomeworkReminder.Desktop", *publish,
         "-p:InstallerBuild=true", "--output", payload], 170, env)
    worker = scratch / "update-worker"
    run([args.dotnet, "publish", ROOT / "desktop" / "HomeworkReminder.UpdateWorker", *publish,
         "--output", worker], 170, env)
    worker_env = {key: value for key, value in env.items() if not key.upper().startswith("DOTNET_ROOT")}
    worker_env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(scratch / "worker-runtime-check")
    run([worker / UPDATE_WORKER, "--self-test"], 30, worker_env)
    shutil.copyfile(worker / UPDATE_WORKER, payload / UPDATE_WORKER)
    copy_backend(payload)
    if not args.update_only:
        copy_python(payload, args.python_archive, args.wheels)
    shutil.copyfile(ROOT / "LICENSE", payload / "LICENSE")
    (payload / "installed-runtime.json").write_text(json.dumps({
        **runtime_manifest(args.version, update_only=args.update_only), **update,
    }) + "\n", encoding="utf-8")

    packed = scratch / "release"
    pack = [args.vpk, "--skip-updates", "pack", "--packId", PACK_ID, "--packTitle", "每周作业提醒",
            "--packVersion", args.version, "--packDir", payload, "--mainExe", EXE, "--runtime", "win-x64",
            "--shortcuts", "StartMenuRoot", "--outputDir", packed]
    if args.update_only:
        pack.append("--noInst")
    elif args.per_user_msi:
        pack.extend(("--msi", "--instLocation", "PerUser"))
    run(pack, 170, env)
    publish_release(packed, output, require_msi=args.per_user_msi, update_only=args.update_only)
    print(f"Payload: {payload} ({sum(path.stat().st_size for path in payload.rglob('*') if path.is_file())} bytes)")
    print(f"Release and checksums: {output}")


if __name__ == "__main__":
    main()
