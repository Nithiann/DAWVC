# DAWVC SSH receiver installation

This ZIP contains the DAWVC CLI and its dependencies, including the transient
SSH receiver. Each authenticated SSH connection runs one process. No DAWVC
account, web service, database server or permanent DAWVC daemon is required.

## 1. Prepare a dedicated host

Use a PC, server or NAS with a supported .NET 10 runtime and an OpenSSH server.
Check that `dotnet --list-runtimes` lists Microsoft.NETCore.App 10.x. The SDK
and Python are only needed to build and test the ZIP from source. Keep the
host online during transfers. Use a dedicated unprivileged SSH account.
Install OpenSSH and manage keys through your OS. Do not expose a public
listener solely for this setup. A private network or VPN works.

Verify the ZIP against its trusted matching .zip.sha256 file before extraction.
On Linux run `sha256sum -c <filename>.zip.sha256` in the download directory.
On Windows compare `Get-FileHash -Algorithm SHA256 <filename>.zip` with the
first field of that file. Stop on any mismatch. Extract the **whole ZIP**
to a new administrator-controlled directory. Keep the runtimes directory
and all DLLs together. Keep policies, keys and repositories outside it.

| Host | Example install directory | Repository | Policy |
|---|---|---|---|
| Linux PC or server | /opt/dawvc | /srv/dawvc/song | /etc/dawvc/serve.json |
| Windows PC or server | C:\DAWVC | D:\DawVcs\Song | C:\ProgramData\DAWVC\serve.json |
| NAS with Linux and .NET 10 | /opt/dawvc | /volume1/dawvc/song | /etc/dawvc/serve.json |

For a NAS, check CPU/runtime compatibility and vendor support for forced SSH
commands. Use persistent local storage with reliable exclusive locks and
atomic same-directory renames. Test these on disposable data before production.
If the NAS only provides SMB, run the receiver on a compatible PC or server.
A mounted share needs separate lock and rename qualification across writers.
A share alone cannot run the SSH receiver.

Check the available commands offline from the extracted directory with
`dotnet dawvc.dll --help`. For the SSH policy path and forced command example,
use `dotnet dawvc.dll serve --help`. In examples that start with `dawvc`,
substitute the absolute paths to dotnet and dawvc.dll on the host.

## 2. Create a bare repository

Start from an existing DAWVC project with a commit on main. Make it readable
on the host for provisioning, e.g. via a temporary read-only mount. Run these
commands locally as an operator. Substitute your actual paths. Choose an
absent or empty destination. No project history is uploaded by init.

Linux or compatible NAS

```sh
dotnet /opt/dawvc/dawvc.dll --version
dotnet /opt/dawvc/dawvc.dll init --bare --from /mnt/source/song --dir /srv/dawvc/song
```

Windows PowerShell

```powershell
dotnet C:\DAWVC\dawvc.dll --version
dotnet C:\DAWVC\dawvc.dll init --bare --from E:\Music\Song --dir D:\DawVcs\Song
```

To seed all history immediately, use `dotnet <path-to-dawvc.dll> clone <source> <destination> --bare`
instead. Both methods preserve repository identity. After provisioning, the
host no longer needs the source mount. Grant the service account read access
to the repository. For push, also grant creation, writing, renaming and
deletion within that repository, including lock and quarantine files.

## 3. Authorize one test key

Copy serve.example.json to the policy location. Set Path to the absolute
repository directory. In Windows JSON use `"D:\\DawVcs\\Song"`. The example
maps projects/song and defaults to read-only. Keep AllowPush false initially.
Protect the policy, executable tree and authorized keys against modification
by the service account. Only the operator should change these files.

For a POSIX host add a restricted key to the service account's authorized_keys.
Replace the placeholder with the client's public key material. Verify the
absolute path to dotnet on the host. Use a separate policy per key if needed.

```text
restrict,command="/usr/bin/dotnet /opt/dawvc/dawvc.dll serve --config /etc/dawvc/serve.json" ssh-ed25519 <public-key> producer
```

For Windows OpenSSH with the default command shell, a dedicated account
named dawvc can use this sshd_config block. Confirm the dotnet path and
command quoting on your host. This policy applies to all keys for that account.

```text
Match User dawvc
    AuthenticationMethods publickey
    PasswordAuthentication no
    DisableForwarding yes
    PermitTTY no
    ForceCommand "C:\Program Files\dotnet\dotnet.exe" C:\DAWVC\dawvc.dll serve --config C:\ProgramData\DAWVC\serve.json
```

Validate SSH configuration with `sshd -t` before reloading. Keep administrative
access separate. Restrict other login methods, shell access and forwarding.
Never pass SSH_ORIGINAL_COMMAND to a shell. Keep stdout free of banners.
Use administrator-controlled executable paths and OS quotas.

## 4. Check access from the client

Verify the SSH host key fingerprint independently and provision known_hosts.
Load the client key into the agent. From the original project, using an unused
remote name, run the following with the actual SSH account and hostname.

```sh
dawvc remote add studio dawvc://dawvc@host/projects/song
dawvc fetch studio
dawvc push studio main --dry-run
```

Fetch should succeed. The push preview should report read-only access.
To enable uploads set AllowPush to true in the operator-owned policy for
this writer. New connections load the updated file. Repeat the preview,
then publish and check a fresh clone in an empty location.

```sh
dawvc push studio main --dry-run
dawvc push studio main
dawvc clone dawvc://dawvc@host/projects/song ../Song-check
```

Compare the clone with the committed source. For a different port use
`dawvc://dawvc@host:2222/projects/song`. On failure check the host key, agent,
forced command, runtime, absolute paths and account permissions locally.
A rejected stale branch requires a fresh fetch. If publication acknowledgement
was lost, inspect the remote tip before retrying.

## 5. Maintain and restore

Pause new sessions and drain existing writers before backups or upgrades.
Back up the complete bare directory, including dawvc.yaml, objects, HEAD and
refs, plus policy and SSH configuration separately. Test restores to a fresh
directory using an isolated read-only alias and a clone. Never remove live locks.
For upgrades extract to a fresh versioned directory, verify the version and
switch the forced command after draining sessions. Keep the previous install
for rollback with compatible repositories. Recheck permissions and clone
before reopening writes. Update all writers together.
