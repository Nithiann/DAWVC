# Independent DAWVC interoperability fixture

This Linux test receiver implements [v1](../../Docs/Remote_Protocol.md) and
[v2](../../Docs/Remote_Protocol_v2.md) directly in Python. It reads a supplied
repository YAML document as opaque text. It uses Python's SQLite module,
the blake3 package, its own frame and envelope codecs, and an independent
graph walk. It imports no DAWVC code or conformance runner. Only the test
harness starts the CLI.

**Use temporary synthetic data only.** Never expose this fixture as a service.
It assumes a single trusted test identity. The aliases projects/song and
conformance/write grant writes, conformance/read grants reads, and all others
are denied. There is no account management or production isolation.
SQLite is a test implementation choice. The receiver serializes writers with
BEGIN IMMEDIATE, stages uploads in memory, and commits verified objects and
the branch update in one transaction. Closing the connection rolls back
unfinished work.

The fixture implements a restricted profile for small tests. It accepts short
ASCII branch names with letters, digits, underscores and hyphens, and limits
each session to 1,024 requests, 60 seconds, 2 MiB per object and 32 MiB of
transfer. It does not model every metadata or filesystem constraint.

## Compare the same CLI

From the repository root on Linux, use Python 3.11+ and the .NET 10 SDK.

```sh
python3 -m venv /tmp/dawvc-interop
/tmp/dawvc-interop/bin/python -m pip install -r tests/independent-host/requirements.txt
dotnet build -c Release
/tmp/dawvc-interop/bin/python scripts/test_ssh_loopback.py --compare-hosts --stdio
/tmp/dawvc-interop/bin/python scripts/test_ssh_loopback.py --compare-hosts
```

The first invocation substitutes a local process for ssh. The second requires
an unprivileged user, ssh, ssh-keygen, /usr/sbin/sshd and a writable private
home directory. It uses temporary keys, a forced command and an isolated
localhost port. See the [OpenSSH setup notes](../../Docs/Self_Hosting_SSH.md#repeating-the-linux-openssh-smoke-test).

Both routes run one Release DLL against three fresh targets in order.

| Target | Expected exchange |
|---|---|
| Reference receiver | v2, filesystem bare repository |
| Independent receiver | v2, fresh SQLite database |
| Independent receiver with --legacy | Reject the v2 offer, then serve a new v1 connection |

Each run creates a synthetic FLP, commits, pushes, fetches through a read-only
alias and checks that writing through it fails with exit 8. Normal and bare
clones must restore identical bytes. Fetch leaves the workspace unchanged
and Pull installs the updated content. A divergent push must fail with exit 9.
The explicit merge then travels through Push and Pull. Both clients must pass
fsck and agree on main and the project bytes. The OpenSSH route also requires
unknown and changed host keys to fail. The script exits nonzero on any failure.

## Run the standalone wire checks

These checks require Python and blake3 only. Use a fresh directory per run.

```sh
work=$(mktemp -d)
for version in 1 2; do
  /tmp/dawvc-interop/bin/python tests/host-conformance/run.py --version "$version" --command \
    /tmp/dawvc-interop/bin/python tests/independent-host/receiver.py \
    "$work/host-$version.sqlite" tests/independent-host/dawvc.yaml || exit 1
done
```

Expect six PASS lines per version. The [suite guide](../host-conformance/README.md)
describes the vectors and results. These commands leave the test databases
in the temporary directory for inspection. See the [compatibility policy](../../Docs/Host_Compatibility.md)
for the scope of the evidence.
