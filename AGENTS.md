# SimpleSync — AGENTS.md

## Project Overview

SimpleSync is a cross-platform peer-to-peer file synchronization application. It creates **meshes** of devices that sync the contents of a shared folder using a host/client TCP model.

- **Host** selects a local folder that becomes the mesh root.
- **Clients** connect to that host (locally via discovery or over the internet via IP:Port).
- Once connected, any participant can trigger a full mesh sync.
- Sync uses **newer-file-wins** based on file timestamps, with a last-sync timestamp used to correctly resolve deletions that occurred while peers were offline.

**Target platforms:** Windows, macOS, Linux  
**Tech stack:** C# + Avalonia UI

## Core Concepts

### Mesh
A mesh is tied to a specific folder path on each machine.
- The host owns the mesh and listens for connections.
- Clients remember the host endpoint associated with that local folder so they can rejoin later.
- Mesh metadata (last sync time, known peers, settings) is persisted per mesh.

### Discovery
- **Local network:** TCP broadcast discovery so devices on the same LAN can find each other automatically.
- **Internet:** Manual connection using `IP:Port`. NAT port forwarding is handled by the provided `NATUtils` library.

### Sync Semantics
- Files are compared by last-write timestamp. The newer version overwrites the older one.
- **Deletion resolution:**  
  Mesh settings store the timestamp of the last successful full sync.  
  If a file is missing on one peer but present (and newer than the last sync time) on another peer, the file is restored rather than deleted.  
  This prevents accidental permanent deletion when a peer was offline.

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
│  - DiscoveryService (TCP broadcast)                     │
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
| `DiscoveryService`     | TCP broadcast on local network for automatic peer discovery. |
| `ConnectionManager`    | Host TCP listener + client outbound connections. Handles NAT-mapped ports. |
| `SyncEngine`           | Compare file lists, decide transfers/deletes, perform file transfer, update last-sync timestamp. |
| `NATUtils`             | Provided library for opening router ports (UPnP or equivalent). |
| `MeshSettings`         | Persisted per-mesh data: last sync UTC, known peers, NAT enabled flag, etc. |

## Networking Details

### Local Discovery
- Periodic TCP broadcast (or directed broadcast) containing a lightweight announcement packet (mesh ID or host endpoint + friendly name).
- Peers that receive the announcement can optionally auto-connect or present the mesh for joining.

### Host Mode
1. User selects a folder.
2. If NAT is enabled in Settings, call `NATUtils` to map an external port.
3. Start TCP listener on the chosen port.
4. Display `IP:Port` (external if NAT succeeded, local otherwise) as read-only text for manual sharing.

### Client Mode
- Connect to a discovered or manually entered `IP:Port`.
- On successful connection, associate the local folder with that host endpoint so the mesh can be reopened later.

### Internet Peers
- NAT traversal is best-effort via the provided `NATUtils`.
- Direct IP:Port is the primary remote connection method.
- No relay server is required (pure P2P).

## Sync Algorithm (High Level)

1. Collect full file inventories from all connected peers (relative path + size + last-write UTC).
2. Build a unified view using the **newest timestamp** as the winner for each path.
3. Apply deletion logic:
   - If a file is absent on a peer but its timestamp on another peer is **newer than the mesh’s last-sync time**, restore it.
   - If the file was deleted after the last sync (or never existed on the winning side), delete it.
4. Transfer only the files that differ.
5. On successful completion of a full mesh sync, update the mesh’s `LastSyncTimeUtc` and persist it.

## Persistence

Meshes are stored by their local folder path. Typical stored data per mesh:

- Folder path (key)
- Host endpoint (IP:Port) or null if this machine is the host
- Last sync UTC timestamp
- Friendly name / mesh ID
- NAT enabled preference
- List of previously seen peers (optional)

Location of settings files is platform-appropriate (e.g. `%AppData%/SimpleSync` on Windows, `~/.config/SimpleSync` on Linux, `~/Library/Application Support/SimpleSync` on macOS).

## Settings

- **Enable NAT** toggle → calls into `NATUtils` when a mesh is started as host.
- **IP:Port** read-only field (copyable) shown when hosting.
- Other common settings (listen port, discovery enabled, etc.) can live here.

## UI Structure (Avalonia)

Recommended high-level views:

- **Main Window**
  - Mesh list / current mesh status
  - “Start Mesh” (folder picker) / “Join Mesh” actions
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
- Optional file-system watcher for near-real-time sync (currently described as manual Sync button).
- Authentication / encryption of the TCP channel is not specified in the initial design — flag if adding remote internet peers is a priority.

## Agent Guidance

When modifying or extending SimpleSync:

1. Preserve the mesh-as-folder model and the last-sync timestamp deletion logic.
2. Keep local discovery and NAT-assisted internet connection as first-class paths.
3. Prefer changes that keep the host/client model simple and the sync algorithm predictable.
4. Any new networking code should integrate with the existing `ConnectionManager` / `DiscoveryService` rather than bypassing them.
5. UI changes should stay within Avalonia patterns already established in the project.

---

*This file is the living source of truth for agents working on SimpleSync. Update it when core architecture or sync semantics change.*
