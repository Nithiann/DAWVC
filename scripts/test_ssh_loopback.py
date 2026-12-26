"""Linux OpenSSH smoke test; run unprivileged after a Release build.

Real SSH requires ssh, sshd and ssh-keygen. Use --stdio for local pipes only.
Set DAWVC_DOTNET to select a dotnet executable outside PATH.
"""
import argparse
import getpass
import json
import os
from pathlib import Path
import shlex
import socket
import struct
import subprocess
import sys
import tempfile
import time


def exercise(backend, stdio):
    route = "local pipes" if stdio else "localhost OpenSSH"
    print(f"Testing {backend} over {route}", flush=True)
    repo = Path(__file__).resolve().parents[1]
    dotnet = os.environ.get("DAWVC_DOTNET", "dotnet")
    dll = repo / "src/DawVcs.Cli/bin/Release/net10.0/dawvc.dll"
    account = getpass.getuser()
    if os.name != "posix" or (not stdio and os.getuid() == 0):
        raise SystemExit("Run this Linux OpenSSH test as an unprivileged account.")

    # Avoid /tmp: StrictModes correctly rejects world-writable ancestors for keys.
    with tempfile.TemporaryDirectory(prefix=".dawvc-ssh-smoke-", dir=None if stdio else Path.home()) as temp:
        root = Path(temp)
        root.chmod(0o700)
        local, remote = root / "local", root / "remote"
        local.mkdir()
        remote.mkdir()
        data = bytes([199, 11]) + b"25.2.5.5319"
        (local / "Song.flp").write_bytes(
            bytes.fromhex("464c68640600000000000a006000")
            + b"FLdt" + struct.pack("<I", len(data)) + data
        )

        def cli(*args, env=None, expected=0):
            result = subprocess.run(
                [dotnet, str(dll), *map(str, args)], cwd=repo, env=env,
                capture_output=True, text=True, timeout=45,
            )
            assert result.returncode == expected, (
                args, result.returncode, result.stdout, result.stderr
            )

            return result

        cli("init", "--dir", local, "--primary", "Song.flp")
        cli("commit", "-m", "SSH smoke", "--dir", local)
        if backend == "reference":
            cli("init", "--bare", "--from", local, "--dir", remote)
            assert not (remote / ".dawvc").exists()
            policy = root / "policy.json"
            policy.write_text(json.dumps({"Repositories": {
                "projects/song": {"Path": str(remote), "AllowPush": True},
                "conformance/read": {"Path": str(remote), "AllowPush": False},
            }}))
            command = [dotnet, str(dll), "serve", "--config", str(policy)]
        else:
            # Share only the repository configuration. No .NET repository layout.
            config_copy = remote / "project.yaml"
            config_copy.write_bytes((local / "dawvc.yaml").read_bytes())
            command = [sys.executable, str(repo / "tests/independent-host/receiver.py"),
                       str(remote / "test.sqlite"), str(config_copy)]
            if backend == "legacy":
                command.append("--legacy")

        def sync(url, env):
            cli("push", "--dir", local, env=env)
            reader = url.replace("/projects/song", "/conformance/read")
            cli("remote", "add", "reader", reader, "--dir", local)
            cli("fetch", "reader", "--dir", local, env=env)
            cli("push", "reader", "main", "--dir", local, env=env, expected=8)
            clone = root / "clone"
            cli("clone", url, clone, env=env)
            assert (clone / "Song.flp").read_bytes() == (local / "Song.flp").read_bytes()
            bare_copy = root / "bare-copy"
            cli("clone", url, bare_copy, "--bare", env=env)
            assert not (bare_copy / ".dawvc").exists()
            assert not (bare_copy / "Song.flp").exists()
            copy_worktree = root / "copy-worktree"
            cli("clone", bare_copy, copy_worktree)
            assert (copy_worktree / "Song.flp").read_bytes() == (local / "Song.flp").read_bytes()
            empty_receiver = root / "empty-receiver"
            cli("init", "--bare", "--from", url, "--dir", empty_receiver, env=env)
            assert not list((empty_receiver / "refs/heads").iterdir())
            cli("remote", "add", "seed", empty_receiver, "--dir", local)
            cli("push", "seed", "--dir", local)
            print("Bare init/clone from remote and first publication: passed.", flush=True)
            first_bytes = (clone / "Song.flp").read_bytes()
            (local / "Song.flp").write_bytes(first_bytes.replace(b"25.2.5.5319", b"25.2.5.5320"))
            cli("commit", "-m", "SSH update", "--dir", local)
            cli("push", "--dir", local, env=env)
            cli("fetch", "--dir", clone, env=env)
            assert (clone / "Song.flp").read_bytes() == first_bytes
            cli("pull", "--dir", clone, env=env)
            assert (clone / "Song.flp").read_bytes() == (local / "Song.flp").read_bytes()
            # Make two independent versions, then join their histories explicitly.
            (clone / "Song.flp").write_bytes(first_bytes.replace(b"25.2.5.5319", b"25.2.5.5321"))
            cli("commit", "-m", "Collaborator version", "--dir", clone)
            cli("push", "--dir", clone, env=env)
            (local / "Song.flp").write_bytes(first_bytes.replace(b"25.2.5.5319", b"25.2.5.5322"))
            cli("commit", "-m", "Local independent version", "--dir", local)
            cli("push", "--dir", local, env=env, expected=9)
            cli("fetch", "--dir", local, env=env)
            cli("merge", "origin/main", "--take", "incoming", "-m", "Choose collaborator version", "--dir", local)
            assert (local / "Song.flp").read_bytes() == (clone / "Song.flp").read_bytes()
            cli("push", "--dir", local, env=env)
            cli("pull", "--dir", clone, env=env)
            cli("fsck", "--dir", local)
            cli("fsck", "--dir", clone)
            head = Path(".dawvc/refs/heads/main")
            assert (local / head).read_bytes() == (clone / head).read_bytes()
            assert (local / "Song.flp").read_bytes() == (clone / "Song.flp").read_bytes()
            print("Explicit merge resolves divergence and resumes Push/Pull: passed.", flush=True)
            return clone

        shim = root / "bin"
        shim.mkdir()
        executable = shim / "ssh"
        env = os.environ.copy()
        env["PATH"] = str(shim) + os.pathsep + env["PATH"]
        if stdio:
            # Replace only the ssh executable. The CLI still negotiates framed sessions.
            executable.write_text("#!/bin/sh\nexec " + shlex.join(command) + "\n")
            executable.chmod(0o700)
            url = "dawvc://fixture.invalid/projects/song"
            cli("remote", "add", "origin", url, "--dir", local)
            clone = sync(url, env)
            if backend == "independent":
                song = local / "Song.flp"
                song.write_bytes(song.read_bytes().replace(b"25.2.5.5321", b"25.2.5.5323"))
                cli("commit", "-m", "Lost acknowledgement", "--dir", local)
                executable.write_text("#!/bin/sh\nexec " + shlex.join(command + ["--drop-publish-ack"]) + "\n")
                failed = cli("push", "--dir", local, "--json", "--progress-json", env=env, expected=8)
                result = json.loads(failed.stdout)
                assert result["publicationUncertain"] and result["exitCode"] == 8
                assert result["warnings"][0]["code"] == "PUBLICATION_UNCERTAIN"
                assert json.loads(failed.stderr.splitlines()[-1])["phase"] == "failed"
                executable.write_text("#!/bin/sh\nexec " + shlex.join(command) + "\n")
                assert (clone / "Song.flp").read_bytes() != song.read_bytes()
                cli("pull", "--dir", clone, env=env)
                assert (clone / "Song.flp").read_bytes() == song.read_bytes()
                print("Unacknowledged push reported uncertainty and remote publication verified.", flush=True)
            return

        for name in ("hostkey", "identity"):
            subprocess.run(
                ["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", str(root / name)],
                check=True,
            )
        authorized = root / "authorized_keys"
        authorized.write_text((root / "identity.pub").read_text())
        authorized.chmod(0o600)
        wrapper = root / "serve"
        wrapper.write_text("#!/bin/sh\nexec " + shlex.join(command) + "\n")
        wrapper.chmod(0o700)
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
        config = root / "sshd_config"
        config.write_text(f"""Port {port}
ListenAddress 127.0.0.1
HostKey {json.dumps(str(root / 'hostkey'))}
AuthorizedKeysFile {json.dumps(str(authorized))}
StrictModes yes
PasswordAuthentication no
KbdInteractiveAuthentication no
UsePAM no
PidFile {json.dumps(str(root / 'sshd.pid'))}
AllowUsers {account}
AllowTcpForwarding no
X11Forwarding no
ForceCommand {shlex.quote(str(wrapper))}
LogLevel VERBOSE
""")
        with (root / "sshd.log").open("w+") as log:
            daemon = subprocess.Popen(
                ["/usr/sbin/sshd", "-D", "-e", "-f", str(config)],
                stdout=log, stderr=log,
            )
            try:
                for _ in range(30):
                    if daemon.poll() is not None:
                        log.seek(0)
                        raise RuntimeError("sshd startup failed: " + log.read())
                    try:
                        with socket.create_connection(("127.0.0.1", port), timeout=0.2):
                            break
                    except OSError:
                        time.sleep(0.1)
                known, sshconfig = root / "known_hosts", root / "ssh_config"
                sshconfig.write_text(
                    f"Host *\n IdentityFile {json.dumps(str(root / 'identity'))}\n"
                    f" IdentitiesOnly yes\n UserKnownHostsFile {json.dumps(str(known))}\n"
                    " GlobalKnownHostsFile /dev/null\n"
                )
                executable.write_text(
                    "#!/bin/sh\nexec /usr/bin/ssh -F "
                    + shlex.quote(str(sshconfig)) + ' "$@"\n'
                )
                executable.chmod(0o700)
                url = f"dawvc://{account}@127.0.0.1:{port}/projects/song"
                cli("remote", "add", "origin", url, "--dir", local)
                cli("push", "--dir", local, env=env, expected=8)
                print("Unknown host key: refused (exit 8).", flush=True)
                public = (root / "hostkey.pub").read_text().split()
                known.write_text(f"[127.0.0.1]:{port} {public[0]} {public[1]}\n")
                clone = sync(url, env)
                subprocess.run(
                    ["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", str(root / "wronghost")],
                    check=True,
                )
                wrong = (root / "wronghost.pub").read_text().split()
                known.write_text(f"[127.0.0.1]:{port} {wrong[0]} {wrong[1]}\n")
                cli("fetch", "--dir", clone, env=env, expected=8)
                print("Changed host key: refused (exit 8).", flush=True)
                print("Real OpenSSH push/clone/fetch/pull and byte identity: passed.", flush=True)
            finally:
                daemon.terminate()
                try:
                    daemon.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    daemon.kill()
                    daemon.wait()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--compare-hosts", action="store_true",
                        help="also exercise the Python receiver and v1-only fallback")
    parser.add_argument("--stdio", action="store_true", help="run via local pipes without SSH authentication")
    options = parser.parse_args()
    if not __debug__:
        parser.error("checks require Python assertions enabled")
    exercise("reference", options.stdio)
    if options.compare_hosts:
        exercise("independent", options.stdio)
        exercise("legacy", options.stdio)
