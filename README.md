# MezzoRecovery Agent (`mra`)

[![Tests](https://github.com/Jandini/MezzoRecovery.Agent/actions/workflows/agent-tests.yml/badge.svg)](https://github.com/Jandini/MezzoRecovery.Agent/actions/workflows/agent-tests.yml)
[![AOT Publish](https://github.com/Jandini/MezzoRecovery.Agent/actions/workflows/agent-aot.yml/badge.svg)](https://github.com/Jandini/MezzoRecovery.Agent/actions/workflows/agent-aot.yml)

`mra` is the privileged Linux recovery host agent for the [MezzoRecovery](https://mezzorecovery.com) platform. It runs as a systemd service, connects outbound to the MezzoRecovery API via SignalR, and reports live status. One agent per machine.

## Architecture

`mra` is the only part of the platform that touches tape hardware. It holds one outbound SignalR connection to the Api, receives commands on it, and reports back. Image bytes go straight to object storage through pre-signed URLs. The agent never holds storage credentials.

```mermaid
flowchart LR
  Api["MezzoRecovery.Api"] -->|"commands: StartTapeRun, CancelTapeRun, PauseTapeRunUpload, ..."| Loop
  subgraph mra
    Loop["AgentConnectionLoop"] --> Runner["TapeRunRunner"]
    Loop --> Dev["Device discovery, status poller, media loader"]
    Runner -->|".tic per tape file"| Hash["TapeFileHasher"]
    Hash --> Up["TapeFileUploader"]
  end
  Runner -->|"MezzoRecovery.Tape + TapeDrive"| Drive[["/dev/nst*"]]
  Dev -->|"reports: devices, preflight"| Api
  Runner -->|"reports: progress, files, completion"| Api
  Up -->|"sign parts, complete (JWT REST)"| Api
  Up -->|"PUT parts"| S3[("Object storage")]
```

- **Runs.** A Clone run reads the tape into one compact `.tic` file per tape file under `<cache>/runs/<runId>/`, hashes each file (SHA-256) and uploads it in 64 MiB parts. A Read run only reads and measures. One run per drive at a time.
- **Independent phases.** Reading can be stopped while uploads continue. Uploads can be paused, resumed or stopped without touching the drive.
- **Resume.** After a restart or reconnect the agent asks the Api for pending uploads, combines the server's completed parts with its local checkpoint file, and sends only what is missing.
- **Native AOT.** No reflection. Every type sent or received must be listed in a source-generated JSON context, or it fails at run time: protocol types in `AgentProtocolJsonContext` from the `MezzoRecovery.Contracts` package, agent-local types (config, credentials, upload checkpoints) in `AgentJsonContext` (`Contracts/`).

Full description, message tables and sequence diagrams: [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md), sections 5 to 7. Open issues: [docs/ISSUES-AND-IMPROVEMENTS.md](../docs/ISSUES-AND-IMPROVEMENTS.md). In this repository: reports that are still best effort (ARC-04), the upload path computed from the current cache setting (BUG-11), the password login of the deploy (SEC-09) and optional auto-update (FUN-08). Completed work: [docs/COMPLETED-IMPROVEMENTS.md](../docs/COMPLETED-IMPROVEMENTS.md); BUG-03 there records that uploaded `.tic` files are kept on purpose.

## Requirements

- Linux x86_64 with systemd
- Root access for install and service management
- Network access to `https://io.mezzorecovery.com`

No .NET runtime required — `mra` is a self-contained Native AOT binary.

## Installation

Generate an enrollment code in the MezzoRecovery UI (Agents page), then run on the target Linux machine:

```bash
curl -fsSL https://mezzorecovery.com/agent/install | sudo bash -s CODE
```

Replace `CODE` with the 8-character code shown in the UI (e.g. `MK7P9D`). The code is one-time use and expires in 15 minutes.

The installer:
1. Downloads `mra-linux-x64` (or `mra-linux-x64-legacy` on glibc older than 2.32) and verifies its release signature (`.sig`, needs `openssl`)
2. Installs the binary to `/opt/mezzorecovery-agent/mra`
3. Creates a `/usr/local/bin/mra` symlink so `mra` is available in `$PATH`
4. Writes config to `/etc/mezzorecovery-agent/agent.json`
5. Runs enrollment (`mra enroll CODE`)
6. Installs and starts `mra.service` via systemd

## File layout

| Path | Purpose |
|------|---------|
| `/opt/mezzorecovery-agent/mra` | Agent binary |
| `/usr/local/bin/mra` | Symlink — puts `mra` in `$PATH` |
| `/etc/mezzorecovery-agent/agent.json` | Config (API base URL) |
| `/var/lib/mezzorecovery-agent/agent.credential` | Agent credentials (mode 600) |
| `/var/lib/mezzorecovery-agent/machine.id` | Durable machine identity (mode 600) |
| `/run/mezzorecovery-agent.lock` | Process lock — prevents duplicate instances |
| `/etc/systemd/system/mra.service` | systemd unit |


## Commands

```bash
# Enroll this machine (run once, requires root)
sudo mra enroll CODE

# Start the agent manually (normally run by systemd)
sudo mra run

# Check enrollment status
mra status

# Print the agent version
mra version

# Update to the latest binary (requires root)
sudo mra update

# Update without restarting the service
sudo mra update --no-restart
```

## Service management

```bash
# Check status
systemctl status mra

# Follow logs
journalctl -u mra -f

# Restart
sudo systemctl restart mra

# Stop
sudo systemctl stop mra
```

## Updating

To update the agent binary in place without re-enrolling:

```bash
sudo mra update
```

This downloads the latest `mra-linux-x64` from `https://mezzorecovery.com/agent/`, verifies its release signature against the public key compiled into the running `mra`, replaces the binary, refreshes the symlink, and restarts the service. Config, credentials, and machine identity are preserved. A failed signature check installs nothing (exit 4); a build without a key refuses to update (exit 5).

## Repository layout

```
src/MezzoRecovery.Agent/        Agent executable (.NET 10, Native AOT, assembly name mra)
  AgentCli.cs, Program.cs       Command line
  Commands/                     enroll, run, status, version, update, restart
  Runtime/                      AgentConnectionLoop (hub connection, reconnect, heartbeat), AgentCommandHandlers (hub commands), AgentReconnectResume (re-registration, upload resume), cache status reporter, SCSI rescanner, ProcessLock
  Api/                          HTTP clients: enroll, token, pending uploads, upload sessions
  Devices/                      Discovery, status poller, device state store, report publisher, media loader
  TapeOperations/               Run runner, file reporter, hasher, upload scheduler, multipart uploader (session, part signer, part uploader, progress), checkpoints, media control, preflight
  Contracts/                    Agent-local JSON types and AgentJsonContext (protocol types are in MezzoRecovery.Contracts)
  Configuration/                Config loader and option classes
  Identity/                     Machine id, credentials, fingerprint
  Logging/, Extensions/         Console formatter, DI registration
tests/MezzoRecovery.Agent.Tests/
deploy/install.sh               Bootstrap installer
deploy/sign-release.sh          Signs the release in the deploy job
deploy/release-signing.pub.pem  Release signing public key (also compiled into mra)
```

## Build and test

```bash
dotnet test -p:UseProjectReference=true     # builds against sibling Tape, TapeDrive and Contracts source
dotnet publish src/MezzoRecovery.Agent -c Release -r linux-x64 --self-contained true   # Linux only (Native AOT)
```

Without `-p:UseProjectReference=true` the build uses the pinned `MezzoRecovery.Tape`, `MezzoRecovery.TapeDrive` and `MezzoRecovery.Contracts` packages, which can lag the source.
## Public artifacts

Built by GitHub Actions and deployed to `https://mezzorecovery.com/agent/`:

| File | Description |
|------|-------------|
| `install` | Bootstrap installer script |
| `mra-linux-x64` | Native AOT binary (x86_64) |
| `mra-linux-x64-legacy` | Native AOT binary for glibc 2.31 |
| `*.sig` | Release signature of each file (ECDSA P-256, SHA-256, DER) |
| `*.sha256` | SHA-256 checksum, kept for agents older than signing |
| `version.json` | Current version metadata |

The deploy job signs every file with the `RELEASE_SIGNING_KEY` secret and checks each signature against `deploy/release-signing.pub.pem` before upload. Key setup: `docs/DOWNLOAD-HOST-SECRETS.md` in MezzoRecovery.Solution.

## Security notes

- The agent never accepts inbound connections — all communication is outbound to the API.
- Enrollment codes are one-time use, hashed in the database, and expire after 15 minutes.
- Agent credentials and machine identity are stored with mode `600`.
- The process lock at `/run/mezzorecovery-agent.lock` prevents duplicate instances.

## Workspace

GrayMoon clones this repository into the MezzoRecovery.Solution workspace root. Links to `../docs/` resolve there, not on GitHub.
