# SimpleSync — AGENTS.md

## Project Overview

SimpleSync is a cross-platform peer-to-peer file synchronization application. It creates **meshes** of devices that sync the contents of a shared folder using a host/client TCP model.

- **Any replica can host.** Host and client describe the current TCP session, not permanent ownership. One participant listens and coordinates that session; the others connect to it. The original host need not be online.
- **Every replica** selects its own local folder. A new folder can create a mesh or join one via LAN discovery or IP:Port. A saved folder can host the same mesh or join a different coordinator for it.
- Once connected, any participant can trigger a full mesh sync.
- **Auto-sync** is a shared session switch, initially off and never persisted. Any participant can request an explicit on/off value; the current coordinator serializes changes, broadcasts the value, and sends it to newly joined peers.
- **Mesh filters** are shared and persisted, unlike Auto-sync. Respecting `.gitignore` and ignoring hidden entries default to on. Including Git repository data (`.git`) defaults to off, also for older saved meshes.
- Sync uses **newer-file-wins** for live files. Each participant persists the same successful UTC checkpoint and manifest. When checkpoints differ, reconciliation uses the latest available history, regardless of which device is hosting.

**Target platforms:** Windows, macOS, Linux  
**Tech stack:** C# + Avalonia UI

## Core Concepts

### Mesh
A logical mesh has a stable mesh ID; its replica on each machine is tied to a local folder and has its own replica ID.
- Starting a saved folder as host preserves its identity, name, and sync history. Hosting is an explicit action, not an automatic election.
- The last role/endpoint is a convenience for reopening, not the mesh identity. A saved folder can join any host presenting its mesh ID; reject a different mesh before changing the association.
- Persist mesh metadata on every participant, outside the shared folder.

### Discovery
- **Local network:** UDP broadcast announcements so devices on the same LAN can find active hosts. TCP has no broadcast mode; sessions and transfers use TCP.
- **Internet:** Manual connection using `IP:Port`. NAT port forwarding is handled by the provided `NATUtils` library.

### Sync Semantics
- Files are compared by last-write timestamp. The newer version overwrites the older one.
- **Deletion resolution:**  
  Keep the last successful full-sync time, its live file manifest, and previously synchronized path names (including deleted ones). An empty first-time folder is not evidence of deletion. An older replica's unchanged copy does not resurrect a recorded deletion. A file edited while offline after that replica's own checkpoint can still win, even if other replicas completed a sync in the meantime.

## Architecture

```
┌─────────────────────────────────────────────────────────┐
│                     Avalonia UI                         │
│  (Main Window, Mesh List, Sync Status, Settings)       │
└────────────────────┬────────────────────────────────────┘
                     │
┌────────────────────▼────────────────────────────────────┐
│                  Application Core                       │
│  - MeshManager (start/stop meshes, persistence)         │
│  - SyncEngine (file comparison + transfer)              │
│  - DiscoveryService (UDP announcements)                 │
│  - ConnectionManager (host listener + client connects)  │
└──────────┬──────────────────────┬───────────────────────┘
           │                      │
┌──────────▼──────────┐  ┌────────▼──────────┐
│   NATUtils          │  │   File System     │
│ (UPnP / port map)   │  │ (watch + transfer)│
└─────────────────────┘  └───────────────────┘
```

### Key Components

| Component              | Responsibility |
|------------------------|--------------|
| `MeshManager`          | Create, load, save, and activate meshes. Associates folder paths with host endpoints. |
| `DiscoveryService`     | UDP broadcast on local network for automatic host discovery. |
| `ConnectionManager`    | Host TCP listener + client outbound connections. Handles NAT-mapped ports. |
| `LocalSyncServer`      | Session-local HTTP command service using Kestrel. Bind only to `127.0.0.1:45832` while the host or client has at least one connected peer. An empty `POST /sync` awaits the existing manual sync path. Never announce or NAT-map this listener. |
| `SyncEngine` / `MeshSession` | Plan from all replica inventories and checkpoints; coordinate transfers, verification, and checkpoint persistence on every participant. |
| `AutoSyncWatcher` | While Auto-sync is on, watch the local mesh recursively using OS file notifications. Coalesce bursts into hints for the coordinator, which runs the same serialized full sync as the manual button. No idle polling. |
| `NATUtils`             | Provided library for opening router ports (UPnP or equivalent). |
| `MeshSettings`         | Persisted per-mesh data: last sync UTC, known peers, NAT enabled flag, etc. |

## Networking Details

Establish TLS 1.2/1.3 with an AES-GCM cipher suite before sending any TCP mesh packets, including the greeting. Use the same encrypted stream for headers and file bodies. Fail closed, without plaintext fallback. The host generates a temporary session certificate; this provides transport encryption, not device identity or access control. UDP LAN announcements remain public.

Host and client must verify the exact SimpleSync application release (major.minor.patch) inside the encrypted handshake, before negotiating filters, saving a folder association, or admitting the peer. Reject missing or different versions, regardless of features or how the endpoint was discovered.

### Local Discovery
- Periodic IPv4 UDP broadcast containing a version, TCP listen port and friendly name. Use the sender address to construct the endpoint; check the mesh ID during the TCP handshake.
- Peers that receive the announcement can optionally auto-connect or present the mesh for joining.

### Host Mode
1. Select a new or existing mesh folder. Only a new mesh gets a new ID.
2. Bind a TCP listener on the chosen port.
3. If NAT is enabled in Settings, call `NATUtils` to map the actual listener port.
4. Display `IP:Port` (external if NAT succeeded, local otherwise) as read-only text for manual sharing.

### Client Mode
- Connect to a discovered or manually entered `IP:Port`.
- On successful connection, remember the mesh ID and last host endpoint. Merely connecting does not advance the local checkpoint; the folder has not caught up yet.

### Internet Peers
- NAT traversal is best-effort via the provided `NATUtils`.
- Direct IP:Port is the primary remote connection method.
- No relay server is required (pure P2P).

## Sync Algorithm (High Level)

1. Snapshot the session participants. Collect their current inventories (relative path, size, last-write UTC) **and their persisted checkpoints**, including the coordinator's. A peer joining mid-round participates in the next round.
   Before planning, ask every participant whether any candidate (including historical paths and files present only elsewhere) is excluded by its local rule/attribute snapshot. Exclude the union mesh-wide from transfers, deletion evidence, and manifest verification. Remember when previously tracked paths became untracked so an offline replica cannot reapply obsolete deletion history after re-inclusion.
2. For each previously known path, use the most recent checkpoint that knows it as the reference for recorded deletions/restorations. Use each peer's own baseline to distinguish a new offline edit/deletion from an unchanged stale replica. Never use a coordinator's clock or missing file alone as proof of deletion.
3. Resolve live versions by newest last-write UTC. For a newly missing previously shared file, propagate the deletion unless another copy is newer than the relevant baseline. New, previously unseen paths are merged even when their timestamps are old.
4. Transfer only differing files, then verify every participating folder against the resulting manifest before publishing a checkpoint. Do not mark an offline peer current or advance time merely because it reconnected.
5. After verification, persist the same new `LastSyncTimeUtc`, manifest and path history on each participant. Its time must exceed every input checkpoint, including one provided by a client whose clock was ahead. If checkpoint delivery is interrupted, replicas with older checkpoints reconcile again at the next full sync; a multi-device disk write is not atomic.

## Persistence

Meshes are stored by their local folder path. Typical stored data per mesh:

- Folder path (key)
- Last session's host endpoint (IP:Port), or null if this replica last hosted
- Last successful full-sync UTC timestamp, live file manifest, and known path history
- Friendly name, shared mesh ID, and local replica ID
- NAT enabled preference
- Shared `.gitignore`, hidden-entry, and `.git` repository-data preferences with their own revision; a newer settings revision can come from any replica and does not advance the file checkpoint.
- List of previously seen peers (optional)

Location of settings files is platform-appropriate (e.g. `%AppData%/SimpleSync` on Windows, `~/.config/SimpleSync` on Linux, `~/Library/Application Support/SimpleSync` on macOS).

## Settings

- **Enable NAT** toggle → calls into `NATUtils` when a mesh is started as host.
- **Auto-sync** checkbox in the active session → catch up on enable/join, then sync on change. Disabling drops queued work and lets an in-flight round finish. Keep events during a round unless successful verification covers them; a watcher overflow needs reconciliation.
- **Mesh filters** → independent checkboxes. Apply requested changes between rounds, persist on every connected replica, and catch up if Auto-sync is on. Rules files still affect the scope when they are themselves hidden.
- **Sync Git repository data (.git)** → override ordinary filters for portable Git repository data and project controls such as `.gitignore`, `.gitattributes`, and `.gitmodules` in otherwise reachable directories. Do not blanket-include `.git*` or walk ignored ancestors. Use the same policy for scans, remote-only paths, and watcher hints. Leave Git locks, staging/config/hooks, worktree administration, and unknown internal files local; never follow gitfiles. Require support on all participants before enabling. With the option off, preserve ordinary filter behavior.
- **IP:Port** read-only field (copyable) shown when hosting.
- Other common settings (listen port, discovery enabled, etc.) can live here.

## UI Structure (Avalonia)

Recommended high-level views:

- **Main Window**
  - Mesh list / current mesh status
 - Host/join folder actions; reopen the last role or host/join a saved folder under the same mesh ID
  - Connected peers list
  - **Sync** button (enabled when ≥1 peer is connected)
  - Status / progress area
- **Settings Window / Page**
  - NAT enable checkbox
  - IP:Port display (readonly + copy)
  - Discovery / port options

## Coding Conventions

- Target .NET 8+ (or the version currently used by the project).
- Prefer async/await for all network and file I/O.
- Keep networking, sync logic, and UI cleanly separated (view models + services).
- Use structured logging for connection and sync events.
- Handle partial transfers and connection drops gracefully (resume or retry logic is desirable).
- File paths must be normalized (relative to mesh root) and validated to prevent directory traversal.
- Timestamps should be compared in UTC.

## Provided Dependencies

- **NATUtils** — Already supplied. Use it exclusively for router port mapping. Do not reimplement UPnP or NAT-PMP unless the existing library is insufficient.

## Open Design Notes / Future Considerations

- Conflict policy is currently pure timestamp-based. Consider later adding manual conflict resolution UI if needed.
- Large file transfers should be chunked with progress reporting.
- Peer authentication and mesh access control are separate from transport encryption; use a trusted network or VPN until pairing or another identity mechanism is implemented.

## Agent Guidance

When modifying or extending SimpleSync:

1. Preserve the mesh-as-folder model, role-independent identity and replicated checkpoint history.
2. Keep local discovery and NAT-assisted internet connection as first-class paths.
3. Keep one coordinator per TCP session, but never require the original creator to be present or treat a host's checkpoint as inherently newer than a client's.
4. Any new networking code should integrate with the existing `ConnectionManager` / `DiscoveryService` rather than bypassing them.
5. UI changes should stay within Avalonia patterns already established in the project.

---

*This file is the living source of truth for agents working on SimpleSync. Update it when core architecture or sync semantics change.*
