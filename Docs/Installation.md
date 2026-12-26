# Installation & Setup Guide

For a host machine, follow the [SSH receiver installation guide](../packaging/self-host/README.md).
The Windows client requirements below apply to the self-contained CLI download.

**Target Platform:** Windows 11 x64  
**Runtime Requirement:** None (Self-contained single executable)  
**License:** MIT

---

## 1. System Requirements

- **Operating System:** Windows 11 x64 (or Windows 10 build 19041+)
- **Architecture:** x64
- **Runtime:** Completely self-contained. **No** .NET Runtime, SDK, or C++ redistributable installation is required.
- **DAW Support:** FL Studio 2026.x baseline (with backward compatibility and opaque fallback for unknown versions).

---

## 2. Installation Steps

### Step 1: Download the Release Archive
Download the latest distribution archive and checksum file from the [GitHub Releases](https://github.com/Nithiann/DAWVC/releases) page:
- `dawvc-v0.1.0-preview.3-win-x64.zip`
- `SHA256SUMS.txt`

### Step 2: Verify Cryptographic Checksum
Open PowerShell and verify the archive's integrity against the published SHA-256 hash:

```powershell
$expectedHash = (Get-Content SHA256SUMS.txt).Split(' ')[0]
$actualHash = (Get-FileHash dawvc-v0.1.0-preview.3-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()

if ($actualHash -eq $expectedHash) {
    Write-Host "Verification successful: SHA-256 matches!" -ForegroundColor Green
} else {
    Write-Error "Verification FAILED: Hash mismatch! Expected $expectedHash but got $actualHash"
}
```

### Step 3: Extract and Place Binary
Extract the contents to a permanent location, such as `C:\Tools\dawvc` or `%LOCALAPPDATA%\Programs\dawvc`:

```powershell
Expand-Archive -Path dawvc-v0.1.0-preview.3-win-x64.zip -DestinationPath "C:\Tools\dawvc"
```

The directory will contain:
- `dawvc.exe` (Self-contained executable)
- `README.md`
- `LICENSE`

### Step 4: Add to User PATH
To run `dawvc` from any terminal, add its directory to your User `PATH`:

```powershell
[Environment]::SetEnvironmentVariable(
    "Path",
    [Environment]::GetEnvironmentVariable("Path", [EnvironmentVariableTarget]::User) + ";C:\Tools\dawvc",
    [EnvironmentVariableTarget]::User
)
```

Restart your terminal (PowerShell, Windows Terminal, or CMD).

### Step 5: Verify Installation
Verify that DAWVC runs properly:

```powershell
dawvc --version
# Output: 0.1.0-preview.3

dawvc --help
```

---

## 3. Upgrading DAWVC

To upgrade to a new preview version:
1. Download the new release ZIP.
2. Extract the new `dawvc.exe` and overwrite the previous executable in `C:\Tools\dawvc`.
3. Verify repository compatibility by running `dawvc fsck` in any existing repository.

---

## 4. Uninstallation

Because DAWVC is distributed as a clean, portable single executable with no system registry hooks or background daemons:
1. Remove `C:\Tools\dawvc` (or your custom directory).
2. Remove the directory from your User `PATH` environment variable.
3. Repositories tracked with DAWVC keep their internal metadata inside `.dawvc/` within their project folders. To remove version control from a project without deleting music files, simply delete the `.dawvc` folder in that project.

## Optional SSH synchronization

Clients using `dawvc://` need the OpenSSH `ssh` executable in PATH. Hosts need
OpenSSH server and a compatible DAWVC deployment with `serve`; neither requires
a permanent DAWVC background process. OpenSSH is an external OS prerequisite,
not a bundled NuGet dependency. Configure trusted host keys and public-key/agent
authentication before use. See [Self-hosting SSH](Self_Hosting_SSH.md) for
operator configuration, OS permissions, forced commands and platform limitations.


## Preview acceptance and deployment qualification

See [Preview acceptance](Preview_Acceptance.md) for automated packaged-CLI evidence
and the separate real Windows/FL Studio/two-PC/OpenSSH/NAS checklist. Synthetic
single-host success does not certify native playback or deployment-specific
locking/rename behavior. Those release gates remain pending until measured on
actual supported setups; no GUI or additional DAW support is implied.
