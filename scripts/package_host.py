"""Build and acceptance-test the framework-dependent DAWVC SSH host ZIP."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
KIT = ROOT / "packaging/self-host"


def check(ok, message):
    if not ok:
        raise RuntimeError(message)


def verify_policy(dll, work):
    """Provision via the packaged CLI and check the shipped policy over stdio."""
    source = work / "source"
    source.mkdir()
    (source / "song.flp").write_bytes(b"synthetic DAWVC project")
    repo = work / "bare song"
    cli = ["dotnet", str(dll)]
    subprocess.run([*cli, "init", "--dir", source, "--primary", "song.flp"],
                   check=True, timeout=30)
    subprocess.run([*cli, "init", "--bare", "--from", source, "--dir", repo],
                   check=True, timeout=30)
    policy = json.loads((dll.parent / "serve.example.json").read_text(encoding="utf-8"))
    entry = policy["Repositories"]["projects/song"]
    check(entry["AllowPush"] is False, "example must default to read-only")
    entry["Path"] = str(repo)
    config = work / "test policy.json"
    config.write_text(json.dumps(policy), encoding="utf-8")

    def frame(operation, **fields):
        data = json.dumps(dict(Version=2, Operation=operation, **fields)).encode()
        return struct.pack(">i", len(data)) + data

    result = subprocess.run([*cli, "serve", "--config", config], capture_output=True,
                            input=frame("hello", Repository="projects/song") + frame("begin", Branch="main"),
                            timeout=30)
    check(result.returncode == 8, "expected read-only push rejection")
    output = result.stdout
    replies = []
    while output:
        length, = struct.unpack(">i", output[:4])
        check(0 < length <= len(output) - 4, "invalid response size")
        replies.append(json.loads(output[4:4 + length]))
        output = output[4 + length:]
    check(len(replies) == 2 and replies[0]["Capabilities"]["Write"] is False
          and replies[1]["Error"] == "denied", "unexpected receiver policy response")


def package(version, output):
    check(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?", version),
          "expected a numeric version with optional prerelease suffix")
    output.mkdir(parents=True, exist_ok=True)
    name = f"dawvc-host-v{version}-net10.zip"
    with tempfile.TemporaryDirectory(dir=output) as temp:
        work = Path(temp).resolve()
        stage = work / "publish"
        subprocess.run(["dotnet", "publish", "src/DawVcs.Cli/DawVcs.Cli.csproj",
                        "-c", "Release", "--no-self-contained", "-p:UseAppHost=false",
                        f"-p:Version={version}", f"-p:InformationalVersion={version}",
                        "-o", stage], cwd=ROOT, check=True)
        archive = work / name
        with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
            for path in sorted(stage.rglob("*")):
                if path.is_file() and path.suffix != ".pdb":
                    bundle.write(path, path.relative_to(stage))
            for path in (ROOT / "LICENSE", KIT / "README.md", KIT / "serve.example.json"):
                bundle.write(path, path.name)

        # Only extract the archive built in this invocation, in an isolated directory.
        extracted = work / "extracted host"
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(extracted)
        dll = extracted / "dawvc.dll"
        reported = subprocess.check_output(["dotnet", dll, "--version"], text=True, timeout=30)
        check(reported.strip().partition("+")[0] == version, "packaged version mismatch")
        verify_policy(dll, work)
        for protocol in ("1", "2"):
            subprocess.run([sys.executable, ROOT / "tests/host-conformance/run.py",
                            "--version", protocol, "--dll", dll], check=True, cwd=work, timeout=300)

        with archive.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        checksum = work / f"{name}.sha256"
        checksum.write_text(f"{digest}  {name}\n", encoding="ascii", newline="\n")
        archive.replace(output / name)
        checksum.replace(output / checksum.name)
        print(f"Verified {output / name}  SHA-256 {digest}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", default=ET.parse(ROOT / "Directory.Build.props").findtext(".//Version"))
    parser.add_argument("--output", type=Path, default=ROOT / "artifacts")
    args = parser.parse_args()
    package(args.version, args.output)
